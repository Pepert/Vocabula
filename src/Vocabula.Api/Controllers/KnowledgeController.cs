using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vocabula.Api.Authorization;
using Vocabula.Core.AI;
using Vocabula.Core.Domain;
using Vocabula.Core.Languages;
using Vocabula.Core.Models;
using Vocabula.Infrastructure.Persistence;
using Domain = Vocabula.Core.Domain;

namespace Vocabula.Api.Controllers;

[ApiController]
[Route("api/knowledge")]
[Authorize]
public sealed class KnowledgeController : ControllerBase
{
    private readonly INotebookKnowledgeExtractor _extractor;
    private readonly VocabulaDbContext _dbContext;
    private readonly ICurrentAppUser _currentAppUser;
    private readonly IWhitelistStore _whitelist;
    private readonly ILogger<KnowledgeController> _logger;

    public KnowledgeController(
        INotebookKnowledgeExtractor extractor,
        VocabulaDbContext dbContext,
        ICurrentAppUser currentAppUser,
        IWhitelistStore whitelist,
        ILogger<KnowledgeController> logger)
    {
        _extractor = extractor;
        _dbContext = dbContext;
        _currentAppUser = currentAppUser;
        _whitelist = whitelist;
        _logger = logger;
    }

    private const int MaxImagesPerUpload = 5;

    /// <summary>
    /// The vocabulary review page's data, grouped by chapter of the active
    /// learning language's story. Each chapter section splits its words:
    /// Words = highlighted in the story (ai = story-introduced/blue,
    /// extracted = notebook word/green), ExtraWords = vocabulary extracted
    /// from the pages that fed that chapter but never used in the story.
    /// Empty when no language is chosen or no chapter has words yet.
    /// </summary>
    [HttpGet("vocabulary")]
    public async Task<ActionResult<VocabularyReviewResponse>> GetVocabularyAsync(CancellationToken cancellationToken)
    {
        var userId = await _currentAppUser.GetUserIdAsync();

        var user = await _dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.LearningLanguage == null)
        {
            return Ok(new VocabularyReviewResponse([]));
        }

        var profile = await _dbContext.LearningProfiles
            .FirstOrDefaultAsync(lp => lp.UserId == userId && lp.LanguageCode == user.LearningLanguage, cancellationToken);
        if (profile == null)
        {
            return Ok(new VocabularyReviewResponse([]));
        }

        var chapters = await (
            from chapter in _dbContext.StoryChapters
            join story in _dbContext.Stories on chapter.StoryId equals story.Id
            where story.LearningProfileId == profile.Id
            orderby chapter.ChapterNumber
            select new
            {
                chapter.Id,
                chapter.ChapterNumber,
                Title = chapter.Title ?? story.Title,
                Words = _dbContext.ChapterNewWords
                    .Where(w => w.ChapterId == chapter.Id)
                    .OrderBy(w => w.Position)
                    .Select(w => new VocabularyWordEntry(w.Word, w.Definition, w.Kind))
                    .ToList()
            }
        ).ToListAsync(cancellationToken);

        // Notebook words extracted from the pages assigned to each chapter,
        // merged into that chapter's section (deduped against the story words).
        var assignedItems = await _dbContext.VocabularyItems
            .Where(item => item.ChapterId != null)
            .Select(item => new { ChapterId = item.ChapterId!.Value, item.Term, item.Translation })
            .ToListAsync(cancellationToken);
        var itemsByChapter = assignedItems
            .GroupBy(item => item.ChapterId)
            .ToDictionary(group => group.Key, group => group.ToList());

        // A word appears once on the review page, in its earliest chapter:
        // later chapters must not repeat words introduced earlier. Words
        // highlighted in the story stay in Words; extracted words the story
        // never used go to ExtraWords (the foldable part of the section).
        var seenGlobally = new HashSet<string>(StringComparer.Ordinal);
        var withWords = chapters
            .Select(c =>
            {
                var words = new List<VocabularyWordEntry>();
                foreach (var word in c.Words)
                {
                    if (seenGlobally.Add(word.Word.ToLowerInvariant()))
                    {
                        words.Add(word);
                    }
                }
                var extraWords = new List<VocabularyWordEntry>();
                if (itemsByChapter.TryGetValue(c.Id, out var items))
                {
                    foreach (var item in items.OrderBy(i => i.Term, StringComparer.Ordinal))
                    {
                        if (seenGlobally.Add(item.Term.ToLowerInvariant()))
                        {
                            extraWords.Add(new VocabularyWordEntry(item.Term, item.Translation, NewWordKinds.Extracted));
                        }
                    }
                }
                return new VocabularyChapter(c.ChapterNumber, c.Title, words, extraWords);
            })
            .Where(c => c.Words.Count + c.ExtraWords.Count > 0)
            .ToList();

        return Ok(new VocabularyReviewResponse(withWords));
    }

    // Each image is fully buffered and base64-encoded in memory for the
    // Mistral call (~35 MB transient per 5 MB photo), so extraction runs
    // with bounded concurrency: peak memory stays ~5 images (~175 MB,
    // well inside the 2 GB task) instead of scaling with the upload count
    // (unbounded parallelism OOMed the task). 5 concurrent also matches the
    // per-upload cap, so one batch finishes in a single wave - vision calls
    // take several seconds each and the ALB drops requests idle past 60 s.
    private const int MaxConcurrentExtractions = 5;

    [HttpPost("extract")]
    [RequestSizeLimit(60_000_000)] // 10 MB per image, up to 5 images
    public async Task<ActionResult<NotebookKnowledge>> ExtractAsync(
        [FromForm] ImageUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Images.Count == 0 || request.Images.Any(image => image.Length == 0))
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Missing or empty file",
                Detail = "Please upload at least one non-empty notebook image."
            });
        }

        if (request.Images.Count > MaxImagesPerUpload)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Too many images",
                Detail = $"At most {MaxImagesPerUpload} images can be uploaded at once."
            });
        }

        foreach (var image in request.Images)
        {
            if (!IsSupportedMediaType(image.ContentType))
            {
                return BadRequest(new ProblemDetails
                {
                    Title = "Unsupported media type",
                    Detail = $"Unsupported image type: {image.ContentType}. Use image/jpeg, image/png, or image/webp."
                });
            }
        }

        try
        {
            var userId = await _currentAppUser.GetUserIdAsync();

            // The account's chosen learning language drives the profile.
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

            // Find or create learning profile for the active language
            var learningProfile = await _dbContext.LearningProfiles
                .FirstOrDefaultAsync(lp => lp.UserId == userId && lp.LanguageCode == user.LearningLanguage, cancellationToken);

            if (learningProfile == null)
            {
                learningProfile = new Domain.LearningProfile
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    LanguageCode = user.LearningLanguage,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _dbContext.LearningProfiles.Add(learningProfile);
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            // Daily guard before any transcription cost: adding resources
            // always leads to writing a chapter, so the shared chapter quota
            // applies here too - reported before the pictures are read.
            var (chaptersToday, resetsAtUtc) = await StoryQuota.GetChaptersTodayAsync(
                _dbContext, userId, cancellationToken);
            // Whitelist is only consulted when the quota is actually hit, so
            // the normal path is a single comparison (the set itself is cached).
            if (StoryQuota.IsExceeded(chaptersToday)
                && !await _whitelist.IsWhitelistedAsync(userId, cancellationToken))
            {
                Response.Headers["Retry-After"] = Convert.ToInt32((resetsAtUtc - DateTimeOffset.UtcNow).TotalSeconds).ToString();

                return StatusCode(429, new ProblemDetails
                {
                    Title = "Daily story limit reached",
                    Detail = $"You can write up to {StoryQuota.MaxChaptersPerDay} chapters per day. The next chapter unlocks at {resetsAtUtc:HH:mm} UTC.",
                    Status = 429
                });
            }

            // Extract every page in parallel, then merge into one notebook
            // knowledge object (deduplicated across pages). The expected
            // language anchors extraction to what the account studies, and
            // translations follow the account's UI language.
            var expectedLanguage = LearningLanguages.EnglishNameOf(user.LearningLanguage);
            var definitionLanguage = LearningLanguages.EnglishNameOf(user.Language) ?? "English";
            var extractAll = Stopwatch.StartNew();
            using var concurrency = new SemaphoreSlim(MaxConcurrentExtractions);
            var extractions = await Task.WhenAll(request.Images.Select(async (image, index) =>
            {
                await concurrency.WaitAsync(cancellationToken);
                try
                {
                    var perImage = Stopwatch.StartNew();
                    await using var stream = image.OpenReadStream();
                    var result = await _extractor.ExtractAsync(stream, image.ContentType, expectedLanguage, definitionLanguage, cancellationToken);
                    perImage.Stop();
                    _logger.LogInformation(
                        "Extract image {Index}/{Count} took {ElapsedMs} ms",
                        index + 1, request.Images.Count, perImage.ElapsedMilliseconds);
                    return result;
                }
                finally
                {
                    concurrency.Release();
                }
            }));
            extractAll.Stop();
            _logger.LogInformation(
                "Extract of {Count} images took {ElapsedMs} ms total",
                request.Images.Count, extractAll.ElapsedMilliseconds);
            var knowledge = NotebookKnowledgeMerger.Merge(extractions);

            // One learning source per uploaded page.
            var now = DateTimeOffset.UtcNow;
            foreach (var _ in request.Images)
            {
                _dbContext.LearningSources.Add(new Domain.LearningSource
                {
                    Id = Guid.NewGuid(),
                    LearningProfileId = learningProfile.Id,
                    ProcessingStatus = "processed",
                    CreatedAt = now
                });
            }

            // Skip vocabulary and grammar the profile already has, so repeat
            // or overlapping pages do not duplicate stored knowledge.
            var knownTerms = await _dbContext.VocabularyItems
                .Where(v => v.LearningProfileId == learningProfile.Id)
                .Select(v => v.NormalizedTerm)
                .ToListAsync(cancellationToken);
            var knownTermSet = knownTerms.ToHashSet(StringComparer.Ordinal);
            foreach (var vocab in knowledge.Vocabulary)
            {
                // Model text: sanitize before dedup and persistence (a control
                // character such as 0x00 makes Postgres reject the save), so
                // stored terms match what the word checker tokenizes.
                var term = GeneratedTextSanitizer.Sanitize(vocab.Term);
                var normalized = GeneratedTextSanitizer.Sanitize(vocab.BaseForm).ToLowerInvariant();
                if (knownTermSet.Add(normalized))
                {
                    _dbContext.VocabularyItems.Add(new Domain.VocabularyItem
                    {
                        Id = Guid.NewGuid(),
                        LearningProfileId = learningProfile.Id,
                        Term = term,
                        NormalizedTerm = normalized,
                        Translation = GeneratedTextSanitizer.Sanitize(vocab.Meaning),
                        FirstSeenAt = now,
                        TimesUsed = 0
                    });
                }
            }

            var knownGrammar = await _dbContext.GrammarPoints
                .Where(g => g.LearningProfileId == learningProfile.Id)
                .Select(g => g.Name)
                .ToListAsync(cancellationToken);
            var knownGrammarSet = knownGrammar.ToHashSet(StringComparer.Ordinal);
            foreach (var grammar in knowledge.GrammarPoints)
            {
                // Sanitize before dedup and persistence, same reason as vocabulary.
                var name = GeneratedTextSanitizer.Sanitize(grammar.Name);
                if (knownGrammarSet.Add(name))
                {
                    _dbContext.GrammarPoints.Add(new Domain.GrammarPoint
                    {
                        Id = Guid.NewGuid(),
                        LearningProfileId = learningProfile.Id,
                        Name = name,
                        Explanation = GeneratedTextSanitizer.Sanitize(grammar.Explanation),
                        FirstSeenAt = now,
                        TimesUsed = 0
                    });
                }
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            return Ok(knowledge);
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

    private static bool IsSupportedMediaType(string mediaType)
    {
        return mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase);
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

public sealed record VocabularyWordEntry(string Word, string? Definition, string? Kind);

public sealed record VocabularyChapter(
    int ChapterNumber,
    string Title,
    IReadOnlyList<VocabularyWordEntry> Words,
    IReadOnlyList<VocabularyWordEntry> ExtraWords);

public sealed record VocabularyReviewResponse(IReadOnlyList<VocabularyChapter> Chapters);
