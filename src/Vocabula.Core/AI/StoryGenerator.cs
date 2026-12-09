using System.Text.Json;
using Vocabula.Core.Domain;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public sealed class StoryGenerator : IStoryGenerator
{
    private const string StorySchema = "{\n" +
        "  \"type\": \"object\",\n" +
        "  \"additionalProperties\": false,\n" +
        "  \"required\": [\"title\", \"story\", \"usedVocabulary\", \"usedGrammarPoints\", \"potentiallyNewLanguage\", \"summary\", \"newWords\", \"wordGlosses\", \"storyState\"],\n" +
        "  \"properties\": {\n" +
        "    \"title\": { \"type\": \"string\" },\n" +
        "    \"story\": { \"type\": \"string\" },\n" +
        "    \"usedVocabulary\": { \"type\": \"array\", \"items\": { \"type\": \"string\" } },\n" +
        "    \"usedGrammarPoints\": { \"type\": \"array\", \"items\": { \"type\": \"string\" } },\n" +
        "    \"potentiallyNewLanguage\": { \"type\": \"array\", \"items\": { \"type\": \"string\" } },\n" +
        "    \"summary\": { \"type\": \"string\" },\n" +
        "    \"newWords\": {\n" +
        "      \"type\": \"array\",\n" +
        "      \"items\": {\n" +
        "        \"type\": \"object\",\n" +
        "        \"additionalProperties\": false,\n" +
        "        \"required\": [\"word\", \"definition\"],\n" +
        "        \"properties\": {\n" +
        "          \"word\": { \"type\": \"string\" },\n" +
        "          \"definition\": { \"type\": \"string\" }\n" +
        "        }\n" +
        "      }\n" +
        "    },\n" +
        "    \"wordGlosses\": {\n" +
        "      \"type\": \"array\",\n" +
        "      \"items\": {\n" +
        "        \"type\": \"object\",\n" +
        "        \"additionalProperties\": false,\n" +
        "        \"required\": [\"word\", \"gloss\"],\n" +
        "        \"properties\": {\n" +
        "          \"word\": { \"type\": \"string\" },\n" +
        "          \"gloss\": { \"type\": \"string\" }\n" +
        "        }\n" +
        "      }\n" +
        "    },\n" +
        "    \"storyState\": {\n" +
        "      \"type\": \"object\",\n" +
        "      \"additionalProperties\": false,\n" +
        "      \"required\": [\"characters\", \"setting\", \"plotSoFar\"],\n" +
        "      \"properties\": {\n" +
        "        \"characters\": { \"type\": \"string\" },\n" +
        "        \"setting\": { \"type\": \"string\" },\n" +
        "        \"plotSoFar\": { \"type\": \"string\" }\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "}";

    private const string ComicSchema = "{\n" +
        "  \"type\": \"object\",\n" +
        "  \"additionalProperties\": false,\n" +
        "  \"required\": [\"title\", \"panels\", \"potentiallyNewLanguage\", \"summary\", \"newWords\", \"wordGlosses\", \"storyState\"],\n" +
        "  \"properties\": {\n" +
        "    \"title\": { \"type\": \"string\" },\n" +
        "    \"panels\": {\n" +
        "      \"type\": \"array\",\n" +
        "      \"minItems\": 4,\n" +
        "      \"maxItems\": 6,\n" +
        "      \"items\": {\n" +
        "        \"type\": \"object\",\n" +
        "        \"additionalProperties\": false,\n" +
        "        \"required\": [\"scene\", \"lines\"],\n" +
        "        \"properties\": {\n" +
        "          \"scene\": { \"type\": \"string\" },\n" +
        "          \"lines\": {\n" +
        "            \"type\": \"array\",\n" +
        "            \"items\": {\n" +
        "              \"type\": \"object\",\n" +
        "              \"additionalProperties\": false,\n" +
        "              \"required\": [\"speaker\", \"text\"],\n" +
        "              \"properties\": {\n" +
        "                \"speaker\": { \"type\": \"string\" },\n" +
        "                \"text\": { \"type\": \"string\" }\n" +
        "              }\n" +
        "            }\n" +
        "          }\n" +
        "        }\n" +
        "      }\n" +
        "    },\n" +
        "    \"potentiallyNewLanguage\": { \"type\": \"array\", \"items\": { \"type\": \"string\" } },\n" +
        "    \"summary\": { \"type\": \"string\" },\n" +
        "    \"newWords\": {\n" +
        "      \"type\": \"array\",\n" +
        "      \"items\": {\n" +
        "        \"type\": \"object\",\n" +
        "        \"additionalProperties\": false,\n" +
        "        \"required\": [\"word\", \"definition\"],\n" +
        "        \"properties\": {\n" +
        "          \"word\": { \"type\": \"string\" },\n" +
        "          \"definition\": { \"type\": \"string\" }\n" +
        "        }\n" +
        "      }\n" +
        "    },\n" +
        "    \"wordGlosses\": {\n" +
        "      \"type\": \"array\",\n" +
        "      \"items\": {\n" +
        "        \"type\": \"object\",\n" +
        "        \"additionalProperties\": false,\n" +
        "        \"required\": [\"word\", \"gloss\"],\n" +
        "        \"properties\": {\n" +
        "          \"word\": { \"type\": \"string\" },\n" +
        "          \"gloss\": { \"type\": \"string\" }\n" +
        "        }\n" +
        "      }\n" +
        "    },\n" +
        "    \"storyState\": {\n" +
        "      \"type\": \"object\",\n" +
        "      \"additionalProperties\": false,\n" +
        "      \"required\": [\"characters\", \"setting\", \"plotSoFar\"],\n" +
        "      \"properties\": {\n" +
        "        \"characters\": { \"type\": \"string\" },\n" +
        "        \"setting\": { \"type\": \"string\" },\n" +
        "        \"plotSoFar\": { \"type\": \"string\" }\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "}";

    private const double Temperature = 0.4;

    // A system role anchors instruction-following better than a single
    // user message: the model must obey the constraints below and answer
    // with the JSON schema, nothing else.
    private const string SystemMessage =
        "You are Vocabula's story writer. You write one chapter at a time of an ongoing "
        + "beginner-level story in the language the learner is studying, using only the "
        + "vocabulary and grammar supplied for that learner. You always answer with the "
        + "supplied JSON schema, exactly and nothing else.";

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

    private readonly IMistralClient _mistralClient;
    private readonly string _storyModel;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public StoryGenerator(IMistralClient mistralClient, string storyModel)
    {
        ArgumentNullException.ThrowIfNull(mistralClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(storyModel);

        _mistralClient = mistralClient;
        _storyModel = storyModel;
    }

    public async Task<GeneratedStory> GenerateAsync(
        NotebookKnowledge knowledge,
        string targetLanguageCode,
        string? previousStorySummary = null,
        IReadOnlyList<string>? acquiredVocabulary = null,
        IReadOnlyList<string>? acquiredGrammar = null,
        string? definitionLanguageName = null,
        string? previousStoryState = null,
        string? genre = null,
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

        var knowledgeJson = JsonSerializer.Serialize(knowledge, JsonOptions);
        // The recap of the previous chapter whitelists its words (character
        // names included): they were already presented to the learner, so
        // they neither count against the cap nor deserve underlines.
        var allowedTerms = CollectAllowedTerms(knowledge, acquiredVocabulary, acquiredGrammar, previousStorySummary);

        var messages = new List<object>
        {
            new { role = "system", content = SystemMessage },
            new { role = "user", content = BuildUserPrompt(knowledge, knowledgeJson, previousStorySummary, acquiredVocabulary, acquiredGrammar, definitionLanguage, previousStoryState, genre) }
        };

        var rewrites = 0;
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
                response_format = StructuredOutput("generated_story", StorySchema)
            };

            try
            {
                story = await _mistralClient.SendAsync<GeneratedStory>(request, JsonOptions, "v1/chat/completions", cancellationToken);
            }
            catch (JsonException) when (rewrites < MaxRewrites)
            {
                // Malformed/truncated answer (e.g. cut by the output cap):
                // ask once more for the complete JSON instead of failing.
                rewrites++;
                messages.Add(new { role = "user", content = MalformedJsonFeedback });
                continue;
            }

            // LLMs cannot reliably count their own words, so the cap is
            // verified programmatically instead of trusted.
            var newWords = StoryWordChecker.FindNewWords(story.Story, allowedTerms, targetLanguageCode);

            if (newWords.Count <= StoryWordChecker.MaxNewWordsPerChapter || rewrites >= MaxRewrites)
            {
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

                return story with
                {
                    PotentiallyNewLanguage = newWords,
                    NewWords = verified
                };
            }

            rewrites++;
            messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(story, JsonOptions) });
            messages.Add(new { role = "user", content = BuildRewriteFeedback(newWords) });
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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguageCode);

        var definitionLanguage = string.IsNullOrWhiteSpace(definitionLanguageName)
            ? "English"
            : definitionLanguageName;

        var knowledgeJson = JsonSerializer.Serialize(knowledge, JsonOptions);
        var allowedTerms = CollectAllowedTerms(knowledge, acquiredVocabulary, acquiredGrammar, previousStorySummary);

        var messages = new List<object>
        {
            new { role = "system", content = SystemMessage },
            new { role = "user", content = BuildComicPrompt(knowledge, knowledgeJson, previousStorySummary, acquiredVocabulary, acquiredGrammar, definitionLanguage, previousStoryState, genre) }
        };

        var rewrites = 0;
        ComicStrip comic;
        while (true)
        {
            var request = new
            {
                model = _storyModel,
                messages = messages.ToList(),
                temperature = Temperature,
                max_tokens = ComicMaxTokens,
                response_format = StructuredOutput("comic_strip", ComicSchema)
            };

            try
            {
                comic = await _mistralClient.SendAsync<ComicStrip>(request, JsonOptions, "v1/chat/completions", cancellationToken);
            }
            catch (JsonException) when (rewrites < MaxRewrites)
            {
                rewrites++;
                messages.Add(new { role = "user", content = MalformedJsonFeedback });
                continue;
            }

            // The cap is verified on the dialogue transcript, exactly like
            // the story text: LLMs cannot reliably count their own words.
            var transcript = string.Join("\n", comic.Panels.SelectMany(panel => panel.Lines.Select(line => line.Text)));
            var newWords = StoryWordChecker.FindNewWords(transcript, allowedTerms, targetLanguageCode);
            var speakerFeedback = SpeakerBalanceFeedback(comic);

            if ((newWords.Count <= StoryWordChecker.MaxNewWordsPerChapter && speakerFeedback == null) || rewrites >= MaxRewrites)
            {
                var computed = new HashSet<string>(newWords, StringComparer.Ordinal);
                var verified = comic.NewWords
                    .Where(entry => computed.Contains(entry.Word.ToLowerInvariant()))
                    .Select(entry => entry with { Kind = NewWordKinds.Ai })
                    .ToList();

                return comic with
                {
                    PotentiallyNewLanguage = newWords,
                    NewWords = verified
                };
            }

            rewrites++;
            messages.Add(new { role = "assistant", content = JsonSerializer.Serialize(comic, JsonOptions) });
            messages.Add(new { role = "user", content = BuildRewriteFeedback(newWords, speakerFeedback) });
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

    private static string BuildComicPrompt(
        NotebookKnowledge knowledge,
        string knowledgeJson,
        string? previousStorySummary,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string definitionLanguage,
        string? previousStoryState,
        string? genre)
    {
        var continuationInstruction = string.IsNullOrWhiteSpace(previousStorySummary)
            ? "Write the first chapter of a simple beginner COMIC STRIP in "
            : "Continue the following story with its next chapter, as a comic strip, at the same simple beginner level, in ";

        var constraints =
            "STRICT CONSTRAINTS: " +
            "1. Write at beginner level with short, simple sentences in the dialogue. " +
            "2. COMIC FORMAT: 4 to 6 panels. Each panel has a scene and lines. " +
            "The scene is ONE short narration sentence in " + knowledge.TargetLanguage + " at beginner level, using ONLY the supplied vocabulary, " +
            "describing what happens in that panel - the app displays it as a caption between the panels, so write real narration, not a label. " +
            "Each line is a speaker (a character name from the story state) and their spoken text. " +
            "Every panel must move the story forward - never pad with repetition. " +
            "Every line must be a logical, in-character reply to what was just said, in CORRECT " + knowledge.TargetLanguage + " grammar " +
            "(for example in Swedish 'Han heter...' answers 'Vad heter du?' from the other person - never 'Jag heter han'). " +
            "Check every line for logic and grammar before answering. " +
            "Alternate speakers naturally: each line is the logical reply of the right character, and no single character may speak more than half of all lines in the strip. " +
            "3. Write the title of THIS chapter in " + knowledge.TargetLanguage + ", maximum 4 words, favouring words from the supplied vocabulary. " +
            "4. Use ONLY the vocabulary and grammar supplied below, plus the basic function words needed to form sentences. " +
            "5. You may use AT MOST 3 words that are not in the supplied lists across ALL panels; " +
            "Count them before answering: if you find more than 3, rewrite with simpler wording instead of answering. " +
            "List every such word in potentiallyNewLanguage - an unknown word that is NOT listed is a critical error. " +
            "6. Do not claim an item was used unless it appears in a line. " +
            "7. Write in the summary field 1 to 3 short sentences in " + knowledge.TargetLanguage + " " +
            "at the learner's level, recapping what happened in this chapter, so the next chapter can continue the story. " +
            "8. Never list proper nouns (people's names, place names) in newWords or potentiallyNewLanguage; " +
            "reuse the same character names as the story state. " +
            "Every word of a supplied multi-word entry counts as known. " +
            "There are no unimportant words: every word of the dialogue that is not in the supplied lists and not a proper noun " +
            "must appear in potentiallyNewLanguage and newWords, with no exception. " +
            "Every entry in newWords is a content word that appears in a line and is not already known, " +
            "with a short " + definitionLanguage + " definition a beginner can understand. " +
            "9. In wordGlosses, give a short word-level " + definitionLanguage + " gloss for EVERY supplied-vocabulary word that appears in the dialogue. " +
            "A supplied word that appears without a gloss is an error - always include it. " +
            "The gloss is for the single word, never the notebook's full phrase translation. " +
            "10. CONTINUITY: continue exactly from the story state below - same characters with the same traits, same setting, " +
            "no contradictions with earlier chapters. If no story state is supplied (first chapter), create it from this chapter. " +
            "Return the UPDATED storyState (characters, setting, plotSoFar including this chapter). " +
            "11. GENRE: write this chapter in the " + StoryGenres.Normalize(genre) + " genre " +
            "(adventure = an exciting quest, horror = suspenseful and a little scary, comedy = light and funny, " +
            "romance = tender and warm). Keep the beginner level and every other constraint.\n\n";

        var acquiredSection =
            acquiredVocabulary is { Count: > 0 } || acquiredGrammar is { Count: > 0 }
                ? "Vocabulary and grammar the learner has already acquired (reuse these first):\n" +
                  string.Join(", ", acquiredVocabulary ?? []) +
                  (acquiredGrammar is { Count: > 0 } ? "\nGrammar: " + string.Join(", ", acquiredGrammar) : "") +
                  "\n\n"
                : "";

        return continuationInstruction + knowledge.TargetLanguage +
               ".\n" + constraints +
               (string.IsNullOrWhiteSpace(previousStorySummary)
                   ? ""
                   : "Story so far (last chapter summary):\n" + previousStorySummary + "\n\n") +
               (string.IsNullOrWhiteSpace(previousStoryState)
                   ? ""
                   : "Story state so far (JSON):\n" + previousStoryState + "\n\n") +
               acquiredSection +
               "Approved notebook knowledge:\n" + knowledgeJson;
    }

    private static string BuildUserPrompt(
        NotebookKnowledge knowledge,
        string knowledgeJson,
        string? previousStorySummary,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string definitionLanguage,
        string? previousStoryState,
        string? genre)
    {
        var continuationInstruction = string.IsNullOrWhiteSpace(previousStorySummary)
            ? "Write the first chapter of a simple beginner story in "
            : "Continue the following story with its next chapter, at the same simple beginner level, in ";

        var constraints =
            "STRICT CONSTRAINTS: " +
            "1. Write at beginner level with short, simple sentences. " +
            "2. LENGTH: write the chapter as 2 to 5 paragraphs separated by a blank line, roughly 120 to 250 words in total. " +
            "Aim for 3 or 4 paragraphs; the more vocabulary is supplied below, the longer the chapter may be, and with very little vocabulary 2 paragraphs are enough. " +
            "Every paragraph must move the story forward — never pad with repetition. " +
            "3. Write the title of THIS chapter in " + knowledge.TargetLanguage + " (never in another language), " +
            "maximum 4 words, favouring words from the supplied vocabulary. " +
            "4. Use ONLY the vocabulary and grammar supplied below, plus the basic function words needed to form sentences. " +
            "5. You may use AT MOST 3 words that are not in the supplied lists. " +
            "Count them before answering: if you find more than 3, rewrite the chapter with simpler wording instead of answering. " +
            "List every such word in potentiallyNewLanguage. " +
            "6. If the chapter contains dialogue, put every spoken line on its own line, " +
            "starting with an em dash followed by a space (example: — Hej, säger Anna.). " +
            "7. Include at most one emoji in the chapter. " +
            "8. Do not claim an item was used unless it appears in the story. " +
            "9. Write in the summary field 1 to 3 short sentences in " + knowledge.TargetLanguage + " " +
            "at the learner's level, recapping what happened in this chapter, so the next chapter can continue the story. " +
            "10. Never list proper nouns (people's names, place names) in newWords or potentiallyNewLanguage — " +
            "they are not vocabulary to learn; reuse the same character names as earlier chapters. " +
            "Every word of a supplied multi-word entry counts as known (knowing 'Vad heter du?' means 'heter' is known). " +
            "There are no unimportant words: every word of the story that is not in the supplied lists and not a proper noun " +
            "must appear in potentiallyNewLanguage and newWords, with no exception — even words that look basic or international. " +
            "Every entry in newWords is a content word that appears in the story and is not already known, " +
            "with a short " + definitionLanguage + " definition a beginner can understand. " +
            "11. In wordGlosses, give a short word-level " + definitionLanguage + " gloss for EVERY supplied-vocabulary word that appears in the story " +
            "(example: bor -> live; Solna -> Solna, an area of Stockholm). " +
            "A supplied word that appears in the story without a gloss is an error — always include it. " +
            "The gloss is for the single word, never the notebook's full phrase translation. " +
            "12. CONTINUITY: continue exactly from the story state below — same characters with the same traits, " +
            "same setting, no contradictions with earlier chapters (a dog never becomes a human, nobody orders " +
            "a drink they cannot have). If no story state is supplied (first chapter), create it from this chapter. " +
            "Return the UPDATED storyState (characters, setting, plotSoFar including this chapter) in the storyState field. " +
            "13. GENRE: write this chapter in the " + StoryGenres.Normalize(genre) + " genre " +
            "(adventure = an exciting quest, horror = suspenseful and a little scary, comedy = light and funny, " +
            "romance = tender and warm). Keep the beginner level and every other constraint.\n\n";

        var acquiredSection =
            acquiredVocabulary is { Count: > 0 } || acquiredGrammar is { Count: > 0 }
                ? "Vocabulary and grammar the learner has already acquired (reuse these first):\n" +
                  string.Join(", ", acquiredVocabulary ?? []) +
                  (acquiredGrammar is { Count: > 0 } ? "\nGrammar: " + string.Join(", ", acquiredGrammar) : "") +
                  "\n\n"
                : "";

        return continuationInstruction + knowledge.TargetLanguage +
               ".\n" + constraints +
               (string.IsNullOrWhiteSpace(previousStorySummary)
                   ? ""
                   : "Story so far (last chapter summary):\n" + previousStorySummary + "\n\n") +
               (string.IsNullOrWhiteSpace(previousStoryState)
                   ? ""
                   : "Story state so far (JSON):\n" + previousStoryState + "\n\n") +
               acquiredSection +
               "Approved notebook knowledge:\n" + knowledgeJson;
    }

    private const string MalformedJsonFeedback =
        "Your previous answer was not valid JSON (it was cut off or malformed). " +
        "Return the COMPLETE JSON object now - every required field filled in, " +
        "nothing before the opening brace and nothing after the closing brace.";

    private static string BuildRewriteFeedback(IReadOnlyList<string> newWords, string? speakerFeedback = null)
    {
        var feedback = "Your chapter uses more than " + StoryWordChecker.MaxNewWordsPerChapter +
               " words that are not in the supplied lists: " + string.Join(", ", newWords) + ". " +
               "Rewrite the chapter with the same constraints and the same JSON output format, " +
               "replacing these words with supplied vocabulary wherever possible. " +
               "Keep the same story and the same summary, and keep the requested length " +
               "(2 to 5 paragraphs) — do not shorten the chapter.";
        return speakerFeedback == null ? feedback : feedback + " " + speakerFeedback;
    }

    private static IEnumerable<string> CollectAllowedTerms(
        NotebookKnowledge knowledge,
        IReadOnlyList<string>? acquiredVocabulary,
        IReadOnlyList<string>? acquiredGrammar,
        string? previousStorySummary)
    {
        foreach (var term in acquiredVocabulary ?? [])
        {
            yield return term;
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
            yield return entry.Term;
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
