using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Vocabula.Api.Authorization;
using Vocabula.Core.AI;
using Vocabula.Core.Domain;
using Vocabula.Core.Languages;
using Vocabula.Core.Models;
using Vocabula.Infrastructure.Persistence;
using Domain = Vocabula.Core.Domain;

namespace Vocabula.Api.Controllers;

[ApiController]
[Route("api/stories")]
[Authorize]
public sealed class StoriesController : ControllerBase
{
    // The load balancer drops requests idle for 60 s, so generation gets a
    // hard budget below that: on expiry the API answers 503 (retryable)
    // instead of letting the ALB kill the request with a bare 504.
    private const double DefaultGenerationBudgetSeconds = 50;

    private readonly IStoryGenerator _generator;
    private readonly IComicImageRenderer _comicImageRenderer;
    private readonly VocabulaDbContext _dbContext;
    private readonly ICurrentAppUser _currentAppUser;
    private readonly IWhitelistStore _whitelist;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StoriesController> _logger;

    public StoriesController(
        IStoryGenerator generator,
        IComicImageRenderer comicImageRenderer,
        VocabulaDbContext dbContext,
        ICurrentAppUser currentAppUser,
        IWhitelistStore whitelist,
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<StoriesController> logger)
    {
        _generator = generator;
        _comicImageRenderer = comicImageRenderer;
        _dbContext = dbContext;
        _currentAppUser = currentAppUser;
        _whitelist = whitelist;
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Stored-knowledge readiness for the active language profile: whether
    /// "create from my vocabulary" is unlocked, and the counts the client
    /// shows in its upsell popup. Read-only; the generate endpoint
    /// re-checks the same threshold server-side.
    /// </summary>
    [HttpGet("chapter-eligibility")]
    public async Task<ActionResult<ChapterEligibilityResponse>> ChapterEligibilityAsync(
        CancellationToken cancellationToken)
    {
        var userId = await _currentAppUser.GetUserIdAsync();
        var user = await _dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.LearningLanguage == null)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Learning language not chosen",
                Detail = "Choose the language you are learning in the app's settings first."
            });
        }

        var learningProfile = await _dbContext.LearningProfiles
            .FirstOrDefaultAsync(lp => lp.UserId == userId && lp.LanguageCode == user.LearningLanguage, cancellationToken);
        if (learningProfile == null)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Learning profile not found",
                Detail = $"No learning profile found for the active language '{user.LearningLanguage}'. Add learning material first."
            });
        }

        var vocabularyCount = await _dbContext.VocabularyItems
            .CountAsync(v => v.LearningProfileId == learningProfile.Id, cancellationToken);
        var grammarCount = await _dbContext.GrammarPoints
            .CountAsync(g => g.LearningProfileId == learningProfile.Id, cancellationToken);

        return Ok(new ChapterEligibilityResponse(
            vocabularyCount,
            grammarCount,
            ChapterFromVocabularyPolicy.MinVocabularyItems,
            ChapterFromVocabularyPolicy.MinGrammarPoints,
            ChapterFromVocabularyPolicy.IsEligible(vocabularyCount, grammarCount)));
    }

    [HttpPost("generate")]
    public async Task<ActionResult<GenerateChapterResponse>> GenerateAsync(
        [FromBody] NotebookKnowledge knowledge,
        [FromQuery] string? source,
        CancellationToken cancellationToken)
    {
        if (knowledge == null)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Missing request body",
                Detail = "Please provide NotebookKnowledge in the request body."
            });
        }

        // "notebook" (default) generates from the freshly extracted pages;
        // "vocabulary" generates from the profile's stored knowledge only.
        // A query parameter keeps older app builds (which post the bare
        // knowledge body) working unchanged.
        var chapterSource = string.IsNullOrWhiteSpace(source)
            ? ChapterFromVocabularyPolicy.SourceNotebook
            : source.Trim().ToLowerInvariant();
        if (chapterSource is not (ChapterFromVocabularyPolicy.SourceNotebook or ChapterFromVocabularyPolicy.SourceVocabulary))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Unknown chapter source",
                Detail = $"'source' must be '{ChapterFromVocabularyPolicy.SourceNotebook}' or '{ChapterFromVocabularyPolicy.SourceVocabulary}'."
            });
        }

        // Hard budget for the whole request (all Mistral attempts and
        // rewrites included), kept under the ALB's 60 s idle timeout.
        var budgetSeconds = _configuration.GetValue<double?>("StoryGeneration:BudgetSeconds")
                            ?? DefaultGenerationBudgetSeconds;
        using var budgetCts = new CancellationTokenSource(TimeSpan.FromSeconds(budgetSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budgetCts.Token);
        cancellationToken = linkedCts.Token;

        try
        {
            var userId = await _currentAppUser.GetUserIdAsync();

            // The account's chosen learning language drives the profile;
            // the chapters, story and knowledge all live under it.
            var user = await _dbContext.AppUsers
                .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
            if (user?.LearningLanguage == null)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Learning language not chosen",
                    Detail = "Choose the language you are learning in the app's settings first."
                });
            }

            // Find learning profile for the active language
            var learningProfile = await _dbContext.LearningProfiles
                .FirstOrDefaultAsync(lp => lp.UserId == userId && lp.LanguageCode == user.LearningLanguage, cancellationToken);

            if (learningProfile == null)
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Learning profile not found",
                    Detail = $"No learning profile found for the active language '{user.LearningLanguage}'. Add learning material first."
                });
            }

            // Daily guard: checked before any generation cost is incurred.
            // Shared with the extraction endpoint via StoryQuota, so the
            // limit is also reported before pictures are transcribed.
            var (chaptersToday, resetsAtUtc) = await StoryQuota.GetChaptersTodayAsync(
                _dbContext, userId, cancellationToken);

            // Whitelist is only consulted when the quota is actually hit, so
            // the normal path is a single comparison (the set itself is cached).
            if (StoryQuota.IsExceeded(chaptersToday)
                && !await _whitelist.IsWhitelistedAsync(userId, cancellationToken))
            {
                var nowUtc = DateTimeOffset.UtcNow;
                Response.Headers["Retry-After"] = Convert.ToInt32((resetsAtUtc - nowUtc).TotalSeconds).ToString();

                return StatusCode(429, new ProblemDetails
                {
                    Title = "Daily story limit reached",
                    Detail = $"You can write up to {StoryQuota.MaxChaptersPerDay} chapters per day. The next chapter unlocks at {resetsAtUtc:HH:mm} UTC.",
                    Status = 429
                });
            }

            // "vocabulary" source: the chapter is written from the vocabulary
            // and grammar already stored on this profile, not from freshly
            // extracted pages. The threshold is enforced server-side so the
            // quality guard cannot be bypassed by calling the API directly;
            // a rejected request creates no chapter and bills no quota.
            if (chapterSource == ChapterFromVocabularyPolicy.SourceVocabulary)
            {
                var storedVocabularyCount = await _dbContext.VocabularyItems
                    .CountAsync(v => v.LearningProfileId == learningProfile.Id, cancellationToken);
                var storedGrammarCount = await _dbContext.GrammarPoints
                    .CountAsync(g => g.LearningProfileId == learningProfile.Id, cancellationToken);
                if (!ChapterFromVocabularyPolicy.IsEligible(storedVocabularyCount, storedGrammarCount))
                {
                    return UnprocessableEntity(new ProblemDetails
                    {
                        Title = "Not enough stored vocabulary",
                        Detail = $"Creating a chapter from stored vocabulary needs at least " +
                                 $"{ChapterFromVocabularyPolicy.MinVocabularyItems} vocabulary items and " +
                                 $"{ChapterFromVocabularyPolicy.MinGrammarPoints} grammar rules; this profile has " +
                                 $"{storedVocabularyCount} and {storedGrammarCount}. Add learning material first.",
                        Status = StatusCodes.Status422UnprocessableEntity,
                        Extensions =
                        {
                            ["vocabularyCount"] = storedVocabularyCount,
                            ["grammarCount"] = storedGrammarCount,
                            ["minVocabulary"] = ChapterFromVocabularyPolicy.MinVocabularyItems,
                            ["minGrammar"] = ChapterFromVocabularyPolicy.MinGrammarPoints
                        }
                    });
                }

                // Whatever the client sends, this source generates from
                // stored knowledge only: the extracted payload is emptied
                // server-side. The generator already receives the stored
                // vocabulary and grammar separately (acquired sections).
                knowledge = knowledge with
                {
                    SourceSummary = "",
                    Vocabulary = [],
                    GrammarPoints = [],
                    UncertainItems = [],
                    TenseInventory = null
                };
            }

            // Find or create story, and pass its summary so the new chapter
            // continues where the previous one left off.
            var storyEntity = await _dbContext.Stories
                .FirstOrDefaultAsync(s => s.LearningProfileId == learningProfile.Id, cancellationToken);

            // Words introduced by earlier chapters are already learned:
            // whitelist them too, so the model cannot re-introduce them in a
            // later chapter (the recap alone only covers the last chapter).
            List<string> previousChapterWords = [];
            if (storyEntity != null)
            {
                var storyChapterIds = await _dbContext.StoryChapters
                    .Where(sc => sc.StoryId == storyEntity.Id)
                    .Select(sc => sc.Id)
                    .ToListAsync(cancellationToken);
                previousChapterWords = await _dbContext.ChapterNewWords
                    .Where(w => storyChapterIds.Contains(w.ChapterId))
                    .Select(w => w.Word)
                    .ToListAsync(cancellationToken);
            }

            // Everything the learner has acquired so far, so the story stays
            // close to their actual level (not just the latest extraction).
            // Ordered "never used in any chapter" first, then least recently
            // used, capped: the prompt payload is windowed to this list (see
            // StoryGenerator), so the words the learner still needs to see
            // lead the list and a large vocabulary no longer bloats requests.
            var usedWords = new HashSet<string>(previousChapterWords, StringComparer.Ordinal);
            var acquiredVocabulary = await _dbContext.VocabularyItems
                .Where(v => v.LearningProfileId == learningProfile.Id)
                .Select(v => new { v.Term, v.LastUsedAt, v.FirstSeenAt })
                .ToListAsync(cancellationToken);
            var acquiredTerms = acquiredVocabulary
                .OrderBy(v => StoryWordChecker.Tokenize(v.Term).Any(usedWords.Contains) ? 1 : 0)
                .ThenBy(v => v.LastUsedAt ?? v.FirstSeenAt)
                .Take(150)
                .Select(v => v.Term)
                .ToList();
            var acquiredGrammar = await _dbContext.GrammarPoints
                .Where(g => g.LearningProfileId == learningProfile.Id)
                .Select(g => g.Name)
                .ToListAsync(cancellationToken);
            var allAcquiredVocabulary = acquiredTerms.Concat(previousChapterWords).ToList();

            var generateStopwatch = Stopwatch.StartNew();
            // Chapter number is needed BEFORE generation: the genre beat
            // sheet for this chapter is injected into the prompt.
            var storyIdForChapterCount = storyEntity?.Id;
            var maxChapterSoFar = await _dbContext.StoryChapters
                .Where(sc => sc.StoryId == storyIdForChapterCount)
                .Select(sc => sc.ChapterNumber)
                .ToListAsync(cancellationToken);
            int nextChapterNumber = (maxChapterSoFar.Count == 0 ? 0 : maxChapterSoFar.Max()) + 1;
            // Previous chapter's text feeds the loop detector; the story
            // state is trimmed so plotSoFar cannot grow without bound.
            var previousChapterContent = await _dbContext.StoryChapters
                .Where(sc => sc.StoryId == storyIdForChapterCount)
                .OrderByDescending(sc => sc.ChapterNumber)
                .Select(sc => sc.Content)
                .FirstOrDefaultAsync(cancellationToken);
            var trimmedStoryState = StoryStateTrimmer.TrimPlotSoFar(storyEntity?.StoryState);
            // The account's language wins over whatever the client sends:
            // chapters are always written in the language the user is
            // learning, with definitions in their UI language. Format and
            // genre come from the active learning profile (per language).
            var knowledgeForModel = knowledge with { TargetLanguage = LearningLanguages.EnglishNameOf(user.LearningLanguage) ?? knowledge.TargetLanguage };
            var definitionLanguage = LearningLanguages.EnglishNameOf(user.Language) ?? "English";
            var genre = Domain.StoryGenres.Normalize(learningProfile.PreferredGenre);
            var format = Domain.StoryFormats.Normalize(learningProfile.PreferredFormat);

            GeneratedStory? story = null;
            ComicStrip? comic = null;
            string title;
            string content;
            string? comicJson = null;
            string summary;
            IReadOnlyList<NewWordDefinition> newWords;
            IReadOnlyList<string> computedNewWords;
            IReadOnlyList<WordGloss> wordGlosses;
            StoryState storyState;

            if (format == "comic")
            {
                comic = await _generator.GenerateComicAsync(
                    knowledgeForModel,
                    user.LearningLanguage,
                    storyEntity?.CurrentSummary,
                    allAcquiredVocabulary,
                    acquiredGrammar,
                    definitionLanguage,
                    trimmedStoryState,
                    genre,
                    nextChapterNumber,
                    previousChapterContent,
                    cancellationToken);
                title = comic.Title;
                // The chapter content is the dialogue transcript, so the
                // word-highlighting logic works unchanged; the panel layout
                // lives in the comic JSON.
                content = string.Join("\n", comic.Panels.SelectMany(panel => panel.Lines.Select(line => line.Text)));
                comicJson = JsonSerializer.Serialize(comic, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                summary = comic.Summary;
                newWords = comic.NewWords;
                computedNewWords = comic.PotentiallyNewLanguage;
                wordGlosses = comic.WordGlosses;
                storyState = comic.StoryState;
            }
            else
            {
                story = await _generator.GenerateAsync(
                    knowledgeForModel,
                    user.LearningLanguage,
                    storyEntity?.CurrentSummary,
                    allAcquiredVocabulary,
                    acquiredGrammar,
                    definitionLanguage,
                    trimmedStoryState,
                    genre,
                    nextChapterNumber,
                    previousChapterContent,
                    cancellationToken);
                title = story.Title;
                content = story.Story;
                summary = story.Summary;
                newWords = story.NewWords;
                computedNewWords = story.PotentiallyNewLanguage;
                wordGlosses = story.WordGlosses;
                storyState = story.StoryState;
            }

            if (storyEntity == null)
            {
                storyEntity = new Domain.Story
                {
                    Id = Guid.NewGuid(),
                    LearningProfileId = learningProfile.Id,
                    Title = title,
                    CurrentSummary = null
                };
                _dbContext.Stories.Add(storyEntity);
            }

            generateStopwatch.Stop();
            _logger.LogInformation(
                "Story generation (chapter {ChapterNumber}) took {ElapsedMs} ms",
                nextChapterNumber, generateStopwatch.ElapsedMilliseconds);

            // The model recaps the chapter in the summary field so the next
            // generation continues from a real recap; the truncation is only
            // a fallback if the model ever returns an empty summary.
            summary = !string.IsNullOrWhiteSpace(summary)
                ? summary
                : content.Length > 200 ? content[..200] + "..." : content;

            // Create chapter (the generated title is this chapter's own title;
            // the story-level title stays the one chosen for chapter 1)
            var chapter = new Domain.StoryChapter
            {
                Id = Guid.NewGuid(),
                StoryId = storyEntity.Id,
                ChapterNumber = nextChapterNumber,
                Title = GeneratedTextSanitizer.Sanitize(title),
                Content = GeneratedTextSanitizer.Sanitize(content),
                Comic = comicJson,
                ResultingSummary = GeneratedTextSanitizer.Sanitize(summary),
                CreatedAt = DateTimeOffset.UtcNow
            };
            _dbContext.StoryChapters.Add(chapter);

            // The words this chapter introduced (blue underline), for the
            // dotted-underline feature on the reading page. Every word the
            // code verified as new is underlined - using the model's
            // definition when it claimed the word, a placeholder otherwise:
            // an unclaimed new word must never render as plain text (it
            // would look known without ever being taught).
            var definitionByWord = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var claim in newWords)
            {
                // A null/whitespace definition counts as undeclared (the
                // word keeps the placeholder dash); passing it to TryAdd
                // would throw ArgumentNullException and 500 the request.
                if (!string.IsNullOrWhiteSpace(claim.Definition))
                {
                    definitionByWord.TryAdd(claim.Word, claim.Definition);
                }
            }

            var position = 0;
            foreach (var word in computedNewWords)
            {
                _dbContext.ChapterNewWords.Add(new Domain.ChapterNewWord
                {
                    Id = Guid.NewGuid(),
                    ChapterId = chapter.Id,
                    Word = GeneratedTextSanitizer.Sanitize(word),
                    // The definition comes from the model's claims: sanitize
                    // before persistence (a control character such as 0x00
                    // makes Postgres reject the whole save).
                    Definition = definitionByWord.TryGetValue(word, out var definition)
                        ? GeneratedTextSanitizer.Sanitize(definition)
                        : "—",
                    Kind = NewWordKinds.Ai,
                    Position = position++
                });
            }

            // Words the LEARNER'S NOTEBOOK taught earlier, appearing in the
            // story for the first time: reinforcement, green underline, with
            // the notebook's own translation. Only words never seen in any
            // earlier chapter count as first appearance.
            var earlierChapterContents = await _dbContext.StoryChapters
                .Where(previous => previous.StoryId == storyEntity.Id)
                .Select(previous => previous.Content)
                .ToListAsync(cancellationToken);
            var seenWords = new HashSet<string>(
                earlierChapterContents.SelectMany(StoryWordChecker.Tokenize),
                StringComparer.Ordinal);

            var notebookItems = await _dbContext.VocabularyItems
                .Where(item => item.LearningProfileId == learningProfile.Id)
                .Select(item => new { item.Term, item.Translation })
                .ToListAsync(cancellationToken);

            // Membership: every word of every notebook term, translation or
            // not ("bor" and "solna" are notebook words via "Jag bor i Solna").
            var notebookWords = new HashSet<string>(StringComparer.Ordinal);
            // Word -> translation. Standalone entries win over phrases
            // ("bra" -> its own entry, not the "Inte så bra" meaning).
            var translationByWord = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in notebookItems)
            {
                var words = StoryWordChecker.Tokenize(item.Term).ToList();
                if (words.Count == 1 && item.Translation != null)
                {
                    translationByWord[item.Term] = item.Translation;
                }
                notebookWords.UnionWith(words);
            }
            foreach (var item in notebookItems)
            {
                if (item.Translation == null) continue;
                foreach (var word in StoryWordChecker.Tokenize(item.Term))
                {
                    translationByWord.TryAdd(word, item.Translation);
                }
            }

            // Word-level glosses from the model beat phrase translations
            // ("bor" -> "live" rather than "I live in Solna").
            var glossByWord = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var gloss in wordGlosses)
            {
                glossByWord.TryAdd(gloss.Word.ToLowerInvariant(), gloss.Gloss);
            }

            var underlinedWords = new HashSet<string>(computedNewWords, StringComparer.Ordinal);
            foreach (var word in StoryWordChecker.Tokenize(content).Distinct())
            {
                // Nothing to show without a definition.
                var definition = glossByWord.TryGetValue(word, out var gloss)
                    ? gloss
                    : translationByWord.TryGetValue(word, out var translation)
                        ? translation
                        : null;

                if (!notebookWords.Contains(word) ||
                    definition == null ||
                    seenWords.Contains(word) ||
                    StoryWordChecker.IsFunctionWord(word, user.LearningLanguage) ||
                    underlinedWords.Contains(word))
                {
                    continue;
                }

                _dbContext.ChapterNewWords.Add(new Domain.ChapterNewWord
                {
                    Id = Guid.NewGuid(),
                    ChapterId = chapter.Id,
                    Word = GeneratedTextSanitizer.Sanitize(word),
                    // The definition may come from the model's word glosses:
                    // sanitize before persistence (see the ai loop above).
                    Definition = GeneratedTextSanitizer.Sanitize(definition),
                    Kind = NewWordKinds.Extracted,
                    Position = position++
                });
            }

            // A chapter with no highlighted words means the learner gets no
            // tappable vocabulary from it: worth a warning even though the
            // chapter itself is valid (all its words were known/function words).
            if (position == 0)
            {
                _logger.LogWarning(
                    "Chapter {ChapterNumber} for user {UserId} has no highlighted words",
                    nextChapterNumber, userId);
            }

            // Words extracted from the pages just uploaded belong to this
            // chapter's review section, whether or not the story used them
            // (the app always extracts right before generating). Only items
            // extracted since the previous chapter are assigned: words from
            // older batches belong to those chapters and must not be
            // backfilled into the new one.
            var lastChapterAt = await _dbContext.StoryChapters
                .Where(sc => sc.StoryId == storyEntity.Id)
                .Select(sc => (DateTimeOffset?)sc.CreatedAt)
                .MaxAsync(cancellationToken) ?? DateTimeOffset.MinValue;
            var unassignedItems = await _dbContext.VocabularyItems
                .Where(item => item.LearningProfileId == learningProfile.Id
                               && item.ChapterId == null
                               && item.FirstSeenAt >= lastChapterAt)
                .ToListAsync(cancellationToken);
            foreach (var item in unassignedItems)
            {
                item.ChapterId = chapter.Id;
            }

            // Update story current summary and continuity state: the next
            // chapter is generated from both, keeping characters, setting
            // and plot consistent across chapters. The summary is model
            // text: sanitize it like the chapter fields (the serialized
            // story state is JSON-escaped and safe).
            storyEntity.CurrentSummary = GeneratedTextSanitizer.Sanitize(summary);
            storyEntity.StoryState = JsonSerializer.Serialize(
                storyState,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));

            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex)
            {
                // Only the concurrent-generation race is a quota matter: two
                // generations can both pass the quota check, and the unique
                // (story_id, chapter_number) index makes the loser fail here.
                // Any other save error (encoding, connection, ...) is a real
                // failure and must not masquerade as a quota error.
                if (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    return StatusCode(429, new ProblemDetails
                    {
                        Title = "Daily story limit reached",
                        Detail = $"You can write up to {StoryQuota.MaxChaptersPerDay} chapters per day.",
                        Status = 429
                    });
                }

                _logger.LogError(ex, "Failed to save generated chapter {ChapterNumber} for user {UserId}", nextChapterNumber, userId);
                return StatusCode(500, new ProblemDetails
                {
                    Title = "Could not save the chapter",
                    Detail = "The chapter was generated but could not be saved. Please try again.",
                    Status = 500
                });
            }

            // The chapter number lets the client redirect straight to the
            // new chapter instead of re-fetching the whole list.
            return Ok(new GenerateChapterResponse(nextChapterNumber, story, comic));
        }
        catch (HttpRequestException ex) when (ex.StatusCode != null && IsTransientError(ex.StatusCode.Value))
        {
            return StatusCode(503, new ProblemDetails
            {
                Title = "Service unavailable",
                Detail = ex.Message,
                Status = 503
            });
        }
        catch (HttpRequestException ex)
        {
            var statusCode = (int)(ex.StatusCode ?? HttpStatusCode.InternalServerError);
            return StatusCode(statusCode, new ProblemDetails
            {
                Title = "Mistral API error",
                Detail = ex.Message,
                Status = statusCode
            });
        }
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
        {
            _logger.LogWarning("Chapter generation exceeded the {Budget}s budget", budgetSeconds);
            return StatusCode(503, new ProblemDetails
            {
                Title = "Generation timed out",
                Detail = "The chapter took too long to generate this time. Please try again.",
                Status = 503
            });
        }
        catch (JsonException)
        {
            // A malformed or truncated model answer (e.g. cut off by the
            // output cap): retryable, not a server bug.
            return StatusCode(503, new ProblemDetails
            {
                Title = "Malformed AI response",
                Detail = "Mistral returned a malformed response. Please try again.",
                Status = 503
            });
        }
    }

    /// <summary>
    /// All chapters of the current user's story, in reading order.
    /// </summary>
    [HttpGet("chapters")]
    public async Task<ActionResult<StoryChaptersResponse>> GetChaptersAsync(CancellationToken cancellationToken)
    {
        var userId = await _currentAppUser.GetUserIdAsync();

        // The account's active learning language selects which story is
        // shown: switching languages switches to that language's chapters.
        var user = await _dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.LearningLanguage == null)
        {
            return Ok(new StoryChaptersResponse([]));
        }

        var chapters = await (
            from story in _dbContext.Stories
            join profile in _dbContext.LearningProfiles on story.LearningProfileId equals profile.Id
            join chapter in _dbContext.StoryChapters on story.Id equals chapter.StoryId
            where profile.UserId == userId && profile.LanguageCode == user.LearningLanguage
            orderby chapter.ChapterNumber
            select new
            {
                // Projected explicitly: ComicImage (base64, ~0.5 MB per comic
                // chapter) must never be materialized by a chapter-list call.
                Chapter = new
                {
                    chapter.Id,
                    chapter.ChapterNumber,
                    chapter.Title,
                    chapter.Content,
                    chapter.Comic,
                    chapter.ComicImageStatus,
                    chapter.CreatedAt
                },
                StoryTitle = story.Title
            }
        ).ToListAsync(cancellationToken);

        var chapterIds = chapters.Select(c => c.Chapter.Id).ToList();
        var newWords = await _dbContext.ChapterNewWords
            .Where(word => chapterIds.Contains(word.ChapterId))
            .OrderBy(word => word.Position)
            .Select(word => new { word.ChapterId, word.Word, word.Definition, word.Kind })
            .ToListAsync(cancellationToken);

        var wordsByChapter = newWords
            .GroupBy(word => word.ChapterId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<NewWordDefinition>)group
                    .Select(word => new NewWordDefinition(word.Word, word.Definition, word.Kind))
                    .ToList());

        var response = chapters
            .Select(c => new StoryChapterResponse(
                c.Chapter.ChapterNumber,
                c.StoryTitle,
                c.Chapter.Title ?? c.StoryTitle,
                c.Chapter.Content,
                c.Chapter.Comic,
                c.Chapter.ComicImageStatus,
                wordsByChapter.TryGetValue(c.Chapter.Id, out var newWords) ? newWords : [],
                c.Chapter.CreatedAt))
            .ToList();

        return Ok(new StoryChaptersResponse(response));
    }

    /// <summary>
    /// The drawn comic-strip panels of a chapter: 200 with a JSON array of
    /// PNG data URLs in reading order once drawn, 202 while it is being
    /// drawn (or not started yet), 404 when the chapter does not exist or
    /// is not a comic.
    /// </summary>
    [HttpGet("chapters/{chapterNumber:int}/comic-image")]
    public async Task<IActionResult> GetComicImageAsync(int chapterNumber, CancellationToken cancellationToken)
    {
        var chapter = await GetOwnedComicChapterAsync(chapterNumber, cancellationToken);
        if (chapter == null)
        {
            return NotFound(new ProblemDetails
            {
                Title = "No comic chapter",
                Detail = $"Chapter {chapterNumber} does not exist or is not a comic."
            });
        }

        if (chapter.ComicImage != null)
        {
            var panels = JsonSerializer.Deserialize<List<string>>(chapter.ComicImage) ?? [];
            return Ok(new
            {
                panels = panels.Select(panel =>
                {
                    // Mistral serves JPEG or PNG depending on the run: sniff the magic bytes.
                    var bytes = Convert.FromBase64String(panel);
                    var mime = bytes.Length > 1 && bytes[0] == 0x89 ? "image/png" : "image/jpeg";
                    return $"data:{mime};base64,{panel}";
                }).ToList()
            });
        }

        return StatusCode(202, new { status = chapter.ComicImageStatus ?? "not-started" });
    }

    /// <summary>
    /// Starts rendering the chapter's comic-strip image in the background
    /// (idempotent: a chapter already pending or ready is not re-rendered).
    /// Image generation takes far longer than the load balancer's idle
    /// timeout allows, so it never runs inside the request itself; the
    /// client polls GET until it answers 200.
    /// </summary>
    [HttpPost("chapters/{chapterNumber:int}/comic-image")]
    public async Task<IActionResult> StartComicImageAsync(int chapterNumber, CancellationToken cancellationToken)
    {
        var chapter = await GetOwnedComicChapterAsync(chapterNumber, cancellationToken);
        if (chapter == null)
        {
            return NotFound(new ProblemDetails
            {
                Title = "No comic chapter",
                Detail = $"Chapter {chapterNumber} does not exist or is not a comic."
            });
        }

        if (chapter.ComicImage != null)
        {
            return StatusCode(202, new { status = Domain.ComicImageStatuses.Ready });
        }

        if (chapter.ComicImageStatus != Domain.ComicImageStatuses.Pending)
        {
            chapter.ComicImageStatus = Domain.ComicImageStatuses.Pending;
            await _dbContext.SaveChangesAsync(cancellationToken);
            StartBackgroundRender(chapter.Id);
        }

        return StatusCode(202, new { status = Domain.ComicImageStatuses.Pending });
    }

    /// <summary>Loads one of the current user's chapters, but only when it is
    /// a comic chapter (null otherwise, which the endpoints answer 404).</summary>
    private async Task<Domain.StoryChapter?> GetOwnedComicChapterAsync(int chapterNumber, CancellationToken cancellationToken)
    {
        var userId = await _currentAppUser.GetUserIdAsync();

        var user = await _dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.LearningLanguage == null)
        {
            return null;
        }

        return await (
            from story in _dbContext.Stories
            join profile in _dbContext.LearningProfiles on story.LearningProfileId equals profile.Id
            join chapter in _dbContext.StoryChapters on story.Id equals chapter.StoryId
            where profile.UserId == userId
                  && profile.LanguageCode == user.LearningLanguage
                  && chapter.ChapterNumber == chapterNumber
                  && chapter.Comic != null
            select chapter
        ).FirstOrDefaultAsync(cancellationToken);
    }

    private void StartBackgroundRender(Guid chapterId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();

                var chapter = await db.StoryChapters
                    .FirstOrDefaultAsync(c => c.Id == chapterId);
                if (chapter?.Comic == null)
                {
                    return;
                }

                var comic = JsonSerializer.Deserialize<ComicStrip>(
                    chapter.Comic, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (comic == null)
                {
                    throw new InvalidOperationException("Stored comic JSON could not be parsed.");
                }

                var storyInfo = await (
                    from story in db.Stories
                    join profile in db.LearningProfiles on story.LearningProfileId equals profile.Id
                    where story.Id == chapter.StoryId
                    select new { profile.LanguageCode, profile.PreferredGenre }
                ).FirstOrDefaultAsync();

                var panels = await _comicImageRenderer.RenderPanelsAsync(
                    comic,
                    LearningLanguages.EnglishNameOf(storyInfo?.LanguageCode) ?? "the learned language",
                    storyInfo?.PreferredGenre);

                chapter.ComicImage = JsonSerializer.Serialize(
                    panels.Select(Convert.ToBase64String).ToList(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
                chapter.ComicImageStatus = Domain.ComicImageStatuses.Ready;
                await db.SaveChangesAsync();
                _logger.LogInformation(
                    "Comic strip rendered for chapter {ChapterId} ({Panels} panels, {Bytes} bytes)",
                    chapterId, panels.Count, panels.Sum(p => p.Length));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Comic strip rendering failed for chapter {ChapterId}", chapterId);
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
                    var chapter = await db.StoryChapters.FirstOrDefaultAsync(c => c.Id == chapterId);
                    if (chapter != null)
                    {
                        chapter.ComicImageStatus = Domain.ComicImageStatuses.Failed;
                        await db.SaveChangesAsync();
                    }
                }
                catch (Exception saveEx)
                {
                    _logger.LogError(saveEx, "Could not mark comic image of chapter {ChapterId} as failed", chapterId);
                }
            }
        });
    }

    private static bool IsTransientError(HttpStatusCode? statusCode)
    {
        if (statusCode == null) return false;
        return statusCode switch
        {
            HttpStatusCode.TooManyRequests => true,
            HttpStatusCode.InternalServerError => true,
            HttpStatusCode.BadGateway => true,
            HttpStatusCode.ServiceUnavailable => true,
            HttpStatusCode.GatewayTimeout => true,
            _ => false
        };
    }
}

public sealed record GenerateChapterResponse(int ChapterNumber, GeneratedStory? Story, ComicStrip? Comic);

public sealed record ChapterEligibilityResponse(
    int VocabularyCount,
    int GrammarCount,
    int MinVocabulary,
    int MinGrammar,
    bool Eligible);

public sealed record StoryChapterResponse(
    int ChapterNumber,
    string StoryTitle,
    string Title,
    string Content,
    string? Comic,
    string? ComicImageStatus,
    IReadOnlyList<NewWordDefinition> NewWords,
    DateTimeOffset CreatedAt);

public sealed record StoryChaptersResponse(IReadOnlyList<StoryChapterResponse> Chapters);

