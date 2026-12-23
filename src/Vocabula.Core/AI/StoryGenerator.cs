using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Domain;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public sealed class StoryGenerator : IStoryGenerator
{
    private const double Temperature = 0.4;

    // A system role anchors instruction-following better than a single
    // user message: the model must obey the constraints below and answer
    // with the JSON schema, nothing else.
    // The new-word limit is enforced in code; the model gets this many
    // chances to rewrite before the latest attempt is returned as-is.
    private const int MaxRewrites = 2;

    // Output caps: without them mistral-large can run away and push the
    // request past the load balancer's idle timeout. Set high enough that
    // a legitimate answer is never truncated (a story is <= ~250 words;
    // wordGlosses and the comic panels add a few hundred tokens) - a
    // truncated answer is additionally recovered by the malformed-JSON
    // retry below.
    private const int StoryMaxTokens = 4096;
    private const int ComicMaxTokens = 6144;

    // Minimum number of distinct notebook content words a chapter should
    // actually use (capped by what the learner knows). Coherence always
    // wins: the rewrite feedback says so explicitly, and the consistency
    // gate is the backstop against word-stuffing.
    private const int MinVocabUsage = 5;

    // Prompt-payload limits: the knowledge block is re-sent on every
    // rewrite, so it carries only term/baseForm/partOfSpeech (meanings live
    // in the DB for display) in compact JSON, and the acquired list is
    // windowed to the most recently used terms (the controller orders by
    // recency). The code-enforced cap does not need the full list.
    private const int MaxAcquiredTermsInPrompt = 120;
    private const int MaxAcquiredSectionChars = 2400;

    private static readonly JsonSerializerOptions SlimJsonOptions = new(JsonSerializerDefaults.Web);

    // After this many seconds of rewriting, the latest draft is accepted
    // as-is instead of paying for another full LLM pass: the request budget
    // bounds latency, this bounds spend inside it.
    private const double DefaultMaxRewriteElapsedSeconds = 35;

    private readonly IMistralClient _mistralClient;
    private readonly string _storyModel;
    private readonly string? _consistencyModel;
    private readonly IPromptStore _prompts;
    private readonly double _maxRewriteElapsedSeconds;
    private readonly ILogger<StoryGenerator> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public StoryGenerator(IMistralClient mistralClient, string storyModel, IPromptStore? prompts = null, string? consistencyModel = null, double maxRewriteElapsedSeconds = DefaultMaxRewriteElapsedSeconds, ILogger<StoryGenerator>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(mistralClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(storyModel);
        _consistencyModel = consistencyModel;

        _mistralClient = mistralClient;
        _storyModel = storyModel;
        _prompts = prompts ?? DefaultPromptStore.Instance;
        _maxRewriteElapsedSeconds = maxRewriteElapsedSeconds;
        _logger = logger ?? NullLogger<StoryGenerator>.Instance;
    }

    // Observability: one line per generation attempt, so rewrite pressure is
    // measurable in prod logs - which check fired, how often, how long each
    // attempt took, and whether a chapter was accepted via the fallback
    // (rewrites exhausted / time budget spent) while checks were still failing.
    private void LogAttempt(int? chapterNumber, int attempt, string outcome, IReadOnlyList<string> reasons, Stopwatch stopwatch)
        => _logger.LogInformation(
            "Chapter {ChapterNumber} attempt {Attempt}: {Outcome} after {ElapsedMs} ms (reasons: {Reasons})",
            chapterNumber?.ToString() ?? "?", attempt, outcome, (int)stopwatch.Elapsed.TotalMilliseconds,
            reasons.Count == 0 ? "none" : string.Join(",", reasons));

    public async Task<GeneratedStory> GenerateAsync(
        NotebookKnowledge knowledge,
        string targetLanguageCode,
        string? previousStorySummary = null,
        IReadOnlyList<string>? acquiredVocabulary = null,
        IReadOnlyList<string>? acquiredGrammar = null,
        string? definitionLanguageName = null,
        string? previousStoryState = null,
        string? genre = null,
        int? chapterNumber = null,
        string? previousChapterContent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguageCode);

        // Definitions follow the account's UI language ("French" for a
        // French phone), defaulting to English; the story itself is
        // written in the learned language regardless.
        var definitionLanguage = string.IsNullOrWhiteSpace(definitionLanguageName)
            ? "English"
            : definitionLanguageName;

        var knowledgeJson = SerializeSlimKnowledge(knowledge);
        // The recap of the previous chapter whitelists its words (character
        // names included): they were already presented to the learner, so
        // they neither count against the cap nor deserve underlines.
        var allowedTerms = CollectAllowedTerms(knowledge, acquiredVocabulary, acquiredGrammar, previousStorySummary);

        var messages = new List<object>
        {
            new { role = "system", content = await _prompts.GetAsync(PromptKeys.StorySystem, cancellationToken) },
            new { role = "user", content = await BuildUserPromptAsync(knowledge, knowledgeJson, previousStorySummary, acquiredVocabulary, acquiredGrammar, definitionLanguage, previousStoryState, genre, chapterNumber, cancellationToken) }
        };

        var storySchema = await _prompts.GetAsync(PromptKeys.StorySchema, cancellationToken);
        var malformedFeedback = await _prompts.GetAsync(PromptKeys.StoryMalformedFeedback, cancellationToken);

        var rewrites = 0;
        var stopwatch = Stopwatch.StartNew();
        GeneratedStory story;
        while (true)
        {
            var request = new
            {
                model = _storyModel,
                // Snapshot: later retries must not mutate earlier payloads.
                messages = messages.ToList(),
                temperature = Temperature,
                max_tokens = StoryMaxTokens,
                response_format = StructuredOutput("generated_story", storySchema)
            };

            try
            {
                story = await _mistralClient.SendAsync<GeneratedStory>(request, JsonOptions, "v1/chat/completions", cancellationToken);
            }
            catch (JsonException) when (rewrites < MaxRewrites)
            {
                // Malformed/truncated answer (e.g. cut by the output cap):
                // ask once more for the complete JSON instead of failing.
                LogAttempt(chapterNumber, rewrites + 1, "rewrite", ["malformed-json"], stopwatch);
                rewrites++;
                messages.Add(new { role = "user", content = malformedFeedback });
                continue;
            }

            // An empty story is a malformed answer too: FindNewWords would
            // throw ArgumentException and surface as a 500. Retry, and fail
            // as a retryable 503 if the rewrites are exhausted.
            if (string.IsNullOrWhiteSpace(story.Story))
            {
                if (rewrites < MaxRewrites)
                {
                    LogAttempt(chapterNumber, rewrites + 1, "rewrite", ["empty-story"], stopwatch);
                    rewrites++;
                    messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(story, JsonOptions) });
                    messages.Add(new { role = "user", content = malformedFeedback });
                    continue;
                }

                throw new JsonException("Model returned an empty story.");
            }

            // LLMs cannot reliably count their own words, so the cap is
            // verified programmatically instead of trusted.
            var newWords = StoryWordChecker.FindNewWords(story.Story, allowedTerms, targetLanguageCode);
            var loopDetected = StoryLoopDetector.IsLoop(previousChapterContent, story.Story);
            var usage = VocabUsage(story.Story, knowledge, acquiredVocabulary, targetLanguageCode);
            var usageOk = usage.Used >= usage.Required;
            // A new word the model used but did not declare would reach the
            // reader as a blue underline with the placeholder dash instead
            // of a translation: every computed new word must be claimed.
            var undeclared = UndeclaredNewWords(newWords, story.NewWords);
            var claimsOk = undeclared.Count == 0;

            // Once the rewrite time budget is spent, accept the latest draft
            // instead of paying for another full pass.
            var outOfTime = rewrites > 0 && stopwatch.Elapsed.TotalSeconds >= _maxRewriteElapsedSeconds;
            var forcedAccept = rewrites >= MaxRewrites || outOfTime;
            var reasons = new List<string>();
            if (newWords.Count > StoryWordChecker.MaxNewWordsPerChapter) reasons.Add($"over-cap({newWords.Count}>{StoryWordChecker.MaxNewWordsPerChapter})");
            if (!usageOk) reasons.Add($"vocab-usage({usage.Used}/{usage.Required})");
            if (!claimsOk) reasons.Add($"undeclared({undeclared.Count})");
            if (loopDetected) reasons.Add("loop");
            if (((newWords.Count <= StoryWordChecker.MaxNewWordsPerChapter && usageOk && claimsOk) || forcedAccept)
                && (!loopDetected || forcedAccept))
            {
                // Optional small-model quality gate (contradictions, unnatural
                // grammar): only while rewrites remain, so the flow stays bounded.
                if (_consistencyModel != null && rewrites < MaxRewrites)
                {
                    var report = await CheckConsistencyAsync(story, knowledge.TargetLanguage, previousStoryState, cancellationToken);
                    if (!report.Ok)
                    {
                        LogAttempt(chapterNumber, rewrites + 1, "rewrite", [$"consistency({report.Issues.Count} issues)"], stopwatch);
                        rewrites++;
                        messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(story, JsonOptions) });
                        messages.Add(new { role = "user", content = await BuildRewriteFeedbackAsync(newWords, null, cancellationToken)
                            + " Fix these quality issues: " + string.Join("; ", report.Issues) });
                        continue;
                    }
                }

                // The displayed words are the model's newWords claims,
                // intersected with the code's computed new-words set: a
                // claim only survives if the word is really in the story
                // AND outside the learner's known vocabulary (every word
                // of a known phrase, the recap, the notebook batch).
                var computed = new HashSet<string>(newWords, StringComparer.Ordinal);

                var verified = story.NewWords
                    .Where(entry => computed.Contains(entry.Word.ToLowerInvariant()))
                    .Select(entry => entry with { Kind = NewWordKinds.Ai })
                    .ToList();

                LogAttempt(chapterNumber, rewrites + 1,
                    forcedAccept && reasons.Count > 0 ? "accepted-fallback" : "accepted", reasons, stopwatch);
                return story with
                {
                    PotentiallyNewLanguage = newWords,
                    NewWords = verified
                };
            }

            LogAttempt(chapterNumber, rewrites + 1, "rewrite", reasons, stopwatch);
            rewrites++;
            messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(story, JsonOptions) });
            messages.Add(new { role = "user", content = await BuildRewriteFeedbackAsync(newWords, null, cancellationToken, loopDetected, UsageFeedback(usage, usageOk))
                + (UndeclaredFeedback(undeclared) ?? "") });
        }
    }

    public async Task<ComicStrip> GenerateComicAsync(
        NotebookKnowledge knowledge,
        string targetLanguageCode,
        string? previousStorySummary = null,
        IReadOnlyList<string>? acquiredVocabulary = null,
        IReadOnlyList<string>? acquiredGrammar = null,
        string? definitionLanguageName = null,
        string? previousStoryState = null,
        string? genre = null,
        int? chapterNumber = null,
        string? previousChapterContent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguageCode);

        var definitionLanguage = string.IsNullOrWhiteSpace(definitionLanguageName)
            ? "English"
            : definitionLanguageName;

        var knowledgeJson = SerializeSlimKnowledge(knowledge);
        var allowedTerms = CollectAllowedTerms(knowledge, acquiredVocabulary, acquiredGrammar, previousStorySummary);

        var messages = new List<object>
        {
            new { role = "system", content = await _prompts.GetAsync(PromptKeys.StorySystem, cancellationToken) },
            new { role = "user", content = await BuildComicPromptAsync(knowledge, knowledgeJson, previousStorySummary, acquiredVocabulary, acquiredGrammar, definitionLanguage, previousStoryState, genre, chapterNumber, cancellationToken) }
        };

        var comicSchema = await _prompts.GetAsync(PromptKeys.ComicSchema, cancellationToken);
        var malformedFeedback = await _prompts.GetAsync(PromptKeys.StoryMalformedFeedback, cancellationToken);

        var rewrites = 0;
        var stopwatch = Stopwatch.StartNew();
        ComicStrip comic;
        while (true)
        {
            var request = new
            {
                model = _storyModel,
                messages = messages.ToList(),
                temperature = Temperature,
                max_tokens = ComicMaxTokens,
                response_format = StructuredOutput("comic_strip", comicSchema)
            };

            try
            {
                comic = await _mistralClient.SendAsync<ComicStrip>(request, JsonOptions, "v1/chat/completions", cancellationToken);
            }
            catch (JsonException) when (rewrites < MaxRewrites)
            {
                LogAttempt(chapterNumber, rewrites + 1, "rewrite", ["malformed-json"], stopwatch);
                rewrites++;
                messages.Add(new { role = "user", content = malformedFeedback });
                continue;
            }

            // The cap is verified on the dialogue transcript, exactly like
            // the story text: LLMs cannot reliably count their own words.
            var transcript = string.Join("\n", comic.Panels.SelectMany(panel => panel.Lines.Select(line => line.Text)));
            if (string.IsNullOrWhiteSpace(transcript))
            {
                if (rewrites < MaxRewrites)
                {
                    LogAttempt(chapterNumber, rewrites + 1, "rewrite", ["empty-transcript"], stopwatch);
                    rewrites++;
                    messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(comic, JsonOptions) });
                    messages.Add(new { role = "user", content = malformedFeedback });
                    continue;
                }

                throw new JsonException("Model returned an empty comic transcript.");
            }

            var newWords = StoryWordChecker.FindNewWords(transcript, allowedTerms, targetLanguageCode);
            var speakerFeedback = SpeakerBalanceFeedback(comic);
            var loopDetected = StoryLoopDetector.IsLoop(previousChapterContent, transcript);

            var usage = VocabUsage(transcript, knowledge, acquiredVocabulary, targetLanguageCode);
            var usageOk = usage.Used >= usage.Required;
            // Same claim-completeness rule as the story path: an undeclared
            // new word would render as a blue underline with a placeholder
            // dash instead of a translation.
            var undeclared = UndeclaredNewWords(newWords, comic.NewWords);
            var claimsOk = undeclared.Count == 0;
            var outOfTime = rewrites > 0 && stopwatch.Elapsed.TotalSeconds >= _maxRewriteElapsedSeconds;
            var forcedAccept = rewrites >= MaxRewrites || outOfTime;
            var reasons = new List<string>();
            if (newWords.Count > StoryWordChecker.MaxNewWordsPerChapter) reasons.Add($"over-cap({newWords.Count}>{StoryWordChecker.MaxNewWordsPerChapter})");
            if (speakerFeedback != null) reasons.Add("speaker-balance");
            if (!usageOk) reasons.Add($"vocab-usage({usage.Used}/{usage.Required})");
            if (!claimsOk) reasons.Add($"undeclared({undeclared.Count})");
            if (loopDetected) reasons.Add("loop");
            if (((newWords.Count <= StoryWordChecker.MaxNewWordsPerChapter && speakerFeedback == null && usageOk && claimsOk) || forcedAccept)
                && (!loopDetected || forcedAccept))
            {
                if (_consistencyModel != null && rewrites < MaxRewrites)
                {
                    var report = await CheckConsistencyAsync(comic, knowledge.TargetLanguage, previousStoryState, cancellationToken);
                    if (!report.Ok)
                    {
                        LogAttempt(chapterNumber, rewrites + 1, "rewrite", [$"consistency({report.Issues.Count} issues)"], stopwatch);
                        rewrites++;
                        messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(comic, JsonOptions) });
                        messages.Add(new { role = "user", content = await BuildRewriteFeedbackAsync(newWords, speakerFeedback, cancellationToken)
                            + " Fix these quality issues: " + string.Join("; ", report.Issues) });
                        continue;
                    }
                }

                var computed = new HashSet<string>(newWords, StringComparer.Ordinal);
                var verified = comic.NewWords
                    .Where(entry => computed.Contains(entry.Word.ToLowerInvariant()))
                    .Select(entry => entry with { Kind = NewWordKinds.Ai })
                    .ToList();

                LogAttempt(chapterNumber, rewrites + 1,
                    forcedAccept && reasons.Count > 0 ? "accepted-fallback" : "accepted", reasons, stopwatch);
                return comic with
                {
                    PotentiallyNewLanguage = newWords,
                    NewWords = verified
                };
            }

            LogAttempt(chapterNumber, rewrites + 1, "rewrite", reasons, stopwatch);
            rewrites++;
            messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(comic, JsonOptions) });
            messages.Add(new { role = "user", content = await BuildRewriteFeedbackAsync(newWords, speakerFeedback, cancellationToken, loopDetected, UsageFeedback(usage, usageOk))
                + (UndeclaredFeedback(undeclared) ?? "") });
        }
    }

    // One character saying (almost) every line is a classic comic-script
    // failure: checked in code because the model cannot count its own lines.
    private static string? SpeakerBalanceFeedback(ComicStrip comic)
    {
        var lines = comic.Panels.SelectMany(panel => panel.Lines).ToList();
        if (lines.Count < 4)
        {
            return null;
        }

        var bySpeaker = lines
            .GroupBy(line => line.Speaker.Trim())
            .OrderByDescending(group => group.Count())
            .ToList();

        if (bySpeaker.Count < 2)
        {
            return "Only one character speaks in the whole strip.";
        }

        var top = bySpeaker[0];
        return top.Count() * 2 > lines.Count
            ? $"Character '{top.Key}' speaks {top.Count()} of {lines.Count} lines. "
              + "Rebalance: every line must be the logical reply of the right character, "
              + "and no character may speak more than half of all lines."
            : null;
    }

    private async Task<string> BuildComicPromptAsync(
        NotebookKnowledge knowledge,
        string knowledgeJson,
        string? previousStorySummary,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string definitionLanguage,
        string? previousStoryState,
        string? genre,
        int? chapterNumber,
        CancellationToken cancellationToken)
    {
        var continuationInstruction = string.IsNullOrWhiteSpace(previousStorySummary)
            ? "Write the first chapter of a simple beginner COMIC STRIP in "
            : "Continue the following story with its next chapter, as a comic strip, at the same simple beginner level, in ";

        var constraintsTemplate = await _prompts.GetAsync(PromptKeys.ComicConstraints, cancellationToken);
        var constraints = PromptFill.Fill(constraintsTemplate, new Dictionary<string, string>
        {
            ["targetLanguage"] = knowledge.TargetLanguage,
            ["definitionLanguage"] = definitionLanguage,
            ["genre"] = StoryGenres.Normalize(genre),
            ["maxNewWords"] = StoryWordChecker.MaxNewWordsPerChapter.ToString()
        });

        var userTemplate = await _prompts.GetAsync(PromptKeys.ComicUser, cancellationToken);
        return PromptFill.Fill(userTemplate, new Dictionary<string, string>
        {
            ["continuation"] = continuationInstruction,
            ["targetLanguage"] = knowledge.TargetLanguage,
            ["constraints"] = constraints,
            ["previousSummarySection"] = string.IsNullOrWhiteSpace(previousStorySummary)
                ? ""
                : "Story so far (last chapter summary):\n" + previousStorySummary + "\n\n",
            ["storyStateSection"] = string.IsNullOrWhiteSpace(previousStoryState)
                ? ""
                : "Story state so far (JSON):\n" + previousStoryState + "\n\n",
            ["beatSection"] = await BuildBeatSectionAsync(chapterNumber, genre, cancellationToken),
            ["acquiredSection"] = BuildAcquiredSection(acquiredVocabulary, acquiredGrammar),
            ["knowledgeJson"] = knowledgeJson
        });
    }

    private async Task<string> BuildUserPromptAsync(
        NotebookKnowledge knowledge,
        string knowledgeJson,
        string? previousStorySummary,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string definitionLanguage,
        string? previousStoryState,
        string? genre,
        int? chapterNumber,
        CancellationToken cancellationToken)
    {
        var continuationInstruction = string.IsNullOrWhiteSpace(previousStorySummary)
            ? "Write the first chapter of a simple beginner story in "
            : "Continue the following story with its next chapter, at the same simple beginner level, in ";

        var constraintsTemplate = await _prompts.GetAsync(PromptKeys.StoryConstraints, cancellationToken);
        var constraints = PromptFill.Fill(constraintsTemplate, new Dictionary<string, string>
        {
            ["targetLanguage"] = knowledge.TargetLanguage,
            ["definitionLanguage"] = definitionLanguage,
            ["genre"] = StoryGenres.Normalize(genre),
            ["maxNewWords"] = StoryWordChecker.MaxNewWordsPerChapter.ToString()
        });

        var userTemplate = await _prompts.GetAsync(PromptKeys.StoryUser, cancellationToken);
        return PromptFill.Fill(userTemplate, new Dictionary<string, string>
        {
            ["continuation"] = continuationInstruction,
            ["targetLanguage"] = knowledge.TargetLanguage,
            ["constraints"] = constraints,
            ["previousSummarySection"] = string.IsNullOrWhiteSpace(previousStorySummary)
                ? ""
                : "Story so far (last chapter summary):\n" + previousStorySummary + "\n\n",
            ["storyStateSection"] = string.IsNullOrWhiteSpace(previousStoryState)
                ? ""
                : "Story state so far (JSON):\n" + previousStoryState + "\n\n",
            ["beatSection"] = await BuildBeatSectionAsync(chapterNumber, genre, cancellationToken),
            ["acquiredSection"] = BuildAcquiredSection(acquiredVocabulary, acquiredGrammar),
            ["knowledgeJson"] = knowledgeJson
        });
    }

    /// <summary>Selects the genre beat for the chapter being written and
    /// formats it as a prompt section. Empty when no chapter number or no
    /// beat sheet exists, so older callers behave exactly as before.</summary>
    private async Task<string> BuildBeatSectionAsync(int? chapterNumber, string? genre, CancellationToken cancellationToken)
    {
        if (chapterNumber is not { } number)
        {
            return "";
        }

        var sheet = await _prompts.GetAsync(PromptKeys.Beats(StoryGenres.Normalize(genre)), cancellationToken);
        var beat = SelectBeat(sheet, number);
        return beat == null
            ? ""
            : $"STORY BEAT for chapter {number}: {beat}\nThe story state always wins: bend this beat to fit what has already happened, never contradict it.\n\n";
    }

    /// <summary>Beat sheets are lines of "N: beat" plus a "default:" line for
    /// chapters beyond the sheet; the exact chapter number wins over default.</summary>
    private static string? SelectBeat(string sheet, int chapterNumber)
    {
        string? fallback = null;
        foreach (var rawLine in sheet.Split('\n'))
        {
            var line = rawLine.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var text = line[(colon + 1)..].Trim();
            if (key.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                fallback ??= text;
            }
            else if (int.TryParse(key, out var n) && n == chapterNumber)
            {
                return text;
            }
        }

        return fallback;
    }

    /// <summary>Compact prompt payload: only what the generator needs.
    /// Meanings/evidence are display data and stay in the DB.</summary>
    private static string SerializeSlimKnowledge(NotebookKnowledge knowledge)
    {
        var slim = new
        {
            knowledge.TargetLanguage,
            knowledge.SourceSummary,
            vocabulary = knowledge.Vocabulary.Select(v => new { v.Term, v.BaseForm, v.PartOfSpeech }),
            grammarPoints = knowledge.GrammarPoints.Select(g => new { g.Name, g.Explanation, g.Examples }),
            knowledge.TenseInventory
        };
        return JsonSerializer.Serialize(slim, SlimJsonOptions);
    }

    private static string BuildAcquiredSection(IReadOnlyList<string>? acquiredVocabulary, IReadOnlyList<string>? acquiredGrammar)
    {
        if (acquiredVocabulary is not { Count: > 0 } && acquiredGrammar is not { Count: > 0 })
        {
            return "";
        }

        // Windowed: the controller passes terms most recently used first;
        // cap count and length so rewrites do not re-bill a huge list.
        var joined = string.Join(", ", (acquiredVocabulary ?? []).Take(MaxAcquiredTermsInPrompt));
        if (joined.Length > MaxAcquiredSectionChars)
        {
            joined = joined[..MaxAcquiredSectionChars];
        }

        return "Vocabulary and grammar the learner has already acquired (reuse these first):\n" +
               joined +
               (acquiredGrammar is { Count: > 0 } ? "\nGrammar: " + string.Join(", ", acquiredGrammar) : "") +
               "\n\n";
    }

    /// <summary>How many distinct notebook content words the chapter text
    /// actually uses, the required minimum (capped by what exists), and a
    /// few unused terms to suggest. Function words never count.</summary>
    private static (int Used, int Required, IReadOnlyList<string> Missing) VocabUsage(
        string text, NotebookKnowledge knowledge, IReadOnlyList<string>? acquiredVocabulary, string languageCode)
    {
        var contentWords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in acquiredVocabulary ?? [])
        {
            if (!StoryWordChecker.IsPatternTerm(term))
            {
                foreach (var word in StoryWordChecker.Tokenize(term))
                {
                    contentWords.Add(word);
                }
            }
        }

        foreach (var entry in knowledge.Vocabulary)
        {
            if (!StoryWordChecker.IsPatternTerm(entry.Term))
            {
                foreach (var word in StoryWordChecker.Tokenize(entry.Term))
                {
                    contentWords.Add(word);
                }
            }

            contentWords.Add(entry.BaseForm.ToLowerInvariant());
        }

        foreach (var word in contentWords.ToList())
        {
            if (StoryWordChecker.IsFunctionWord(word, languageCode))
            {
                contentWords.Remove(word);
            }
        }

        var required = Math.Min(MinVocabUsage, contentWords.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in StoryWordChecker.Tokenize(text))
        {
            if (contentWords.Contains(word))
            {
                used.Add(word);
            }
        }

        return (used.Count, required, contentWords.Except(used).Take(10).ToList());
    }

    private static string? UsageFeedback((int Used, int Required, IReadOnlyList<string> Missing) usage, bool usageOk) =>
        usageOk
            ? null
            : $" VOCABULARY USE: this chapter uses only {usage.Used} of the supplied vocabulary words (minimum {usage.Required}). "
              + "Weave more of these supplied words into the plot NATURALLY - coherence and natural speech come FIRST, "
              + "never force a word that breaks the story or sounds unnatural: " + string.Join(", ", usage.Missing) + ".";

    /// <summary>Computed new words the model used in the text but did not
    /// declare in newWords with a definition. Undeclared words would reach
    /// the reader as a blue underline with the placeholder dash instead of
    /// a translation, so the rewrite loop names them explicitly.</summary>
    private static List<string> UndeclaredNewWords(
        IReadOnlyList<string> computedNewWords,
        IReadOnlyList<NewWordDefinition> claims)
    {
        var claimed = new HashSet<string>(
            claims
                .Where(c => !string.IsNullOrWhiteSpace(c.Definition))
                .Select(c => c.Word.ToLowerInvariant()),
            StringComparer.Ordinal);
        return computedNewWords.Where(word => !claimed.Contains(word)).ToList();
    }

    /// <summary>Rewrite feedback naming the undeclared new words (appended
    /// in code, same pattern as the vocabulary-usage feedback).</summary>
    private static string? UndeclaredFeedback(IReadOnlyList<string> undeclared) =>
        undeclared.Count == 0
            ? null
            : $" UNDECLARED WORDS: you used these new words but did not declare them in newWords with a definition: {string.Join(", ", undeclared)}."
              + " Declare EVERY new word you use in newWords, each with its definition.";

    private async Task<string> BuildRewriteFeedbackAsync(
        IReadOnlyList<string> newWords, string? speakerFeedback, CancellationToken cancellationToken, bool loopDetected = false, string? usageFeedback = null)
    {
        var template = await _prompts.GetAsync(PromptKeys.StoryRewriteFeedback, cancellationToken);
        var feedback = PromptFill.Fill(template, new Dictionary<string, string>
        {
            ["maxNewWords"] = StoryWordChecker.MaxNewWordsPerChapter.ToString(),
            ["newWords"] = string.Join(", ", newWords)
        });
        var message = (speakerFeedback == null ? feedback : feedback + " " + speakerFeedback)
            + (usageFeedback ?? "")
            + " Keep the story beat of this chapter (see the beat section in the request above).";
        if (loopDetected)
        {
            message += " This chapter repeats the previous chapter (same scenes or conflict). RESOLVE the previous chapter's cliffhanger early in this chapter and move the story to something new - do not restate the previous conflict or ending.";
        }
        return message;
    }

    private static IEnumerable<string> CollectAllowedTerms(
        NotebookKnowledge knowledge,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string? previousStorySummary)
    {
        foreach (var term in acquiredVocabulary ?? [])
        {
            // Same pattern rule as notebook entries above: long phrases do
            // not whitelist their words.
            if (!StoryWordChecker.IsPatternTerm(term))
            {
                yield return term;
            }
        }

        foreach (var grammar in acquiredGrammar ?? [])
        {
            yield return grammar;
        }

        // Words the recap mentions were presented in earlier chapters
        // (character names especially): FindNewWords tokenizes each
        // allowed term, so a whole sentence whitelists its words.
        if (!string.IsNullOrWhiteSpace(previousStorySummary))
        {
            yield return previousStorySummary;
        }

        foreach (var entry in knowledge.Vocabulary)
        {
            // Sentence patterns (long notebook phrases) may be imitated but
            // never whitelist their words; the base form is always known.
            if (!StoryWordChecker.IsPatternTerm(entry.Term))
            {
                yield return entry.Term;
            }

            yield return entry.BaseForm;
        }

        foreach (var point in knowledge.GrammarPoints)
        {
            yield return point.Name;
            foreach (var example in point.Examples)
            {
                yield return example;
            }
        }
    }

    private const string ConsistencySchema = """
{
  "type": "object",
  "additionalProperties": false,
  "required": ["ok", "issues"],
  "properties": {
    "ok": { "type": "boolean" },
    "issues": { "type": "array", "items": { "type": "string" } }
  }
}
""";

    private async Task<ConsistencyReport> CheckConsistencyAsync(
        object chapter, string targetLanguage, string? previousStoryState, CancellationToken cancellationToken)
    {
        var template = await _prompts.GetAsync(PromptKeys.ConsistencyCheck, cancellationToken);
        var prompt = PromptFill.Fill(template, new Dictionary<string, string>
        {
            ["targetLanguage"] = targetLanguage,
            ["chapterJson"] = JsonSerializer.Serialize(chapter, JsonOptions),
            ["storyState"] = string.IsNullOrWhiteSpace(previousStoryState) ? "{}" : previousStoryState
        });

        var request = new
        {
            model = _consistencyModel,
            messages = new[] { new { role = "user", content = prompt } },
            temperature = 0.0,
            max_tokens = 512,
            response_format = StructuredOutput("consistency_report", ConsistencySchema)
        };
        return await _mistralClient.SendAsync<ConsistencyReport>(request, JsonOptions, "v1/chat/completions", cancellationToken);
    }

    private static object StructuredOutput(string name, string schema)
    {
        return new
        {
            type = "json_schema",
            json_schema = new
            {
                name,
                strict = true,
                schema = JsonSerializer.Deserialize<JsonElement>(schema)
            }
        };
    }
}
