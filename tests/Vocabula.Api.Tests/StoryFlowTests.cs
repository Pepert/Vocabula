using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Core.Models;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Api.Tests;

/// <summary>
/// Integration tests of the authenticated story flow against the real API
/// with an in-memory database: batch extraction, the daily chapter limit,
/// and the chapter history endpoint.
/// </summary>
public sealed class StoryFlowTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Extract_MultipleImages_ReturnsMergedKnowledge()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 3);
        using var response = await client.PostAsync("/api/knowledge/extract", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var knowledge = await response.Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);

        Assert.NotNull(knowledge);
        // Both images extract the same knowledge; the merge deduplicates it.
        Assert.Single(knowledge.Vocabulary);
        Assert.Equal("hej", knowledge.Vocabulary[0].Term);
    }

    [Fact]
    public async Task Extract_MoreThanFiveImages_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 6);
        using var response = await client.PostAsync("/api/knowledge/extract", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Extract_FiveImages_NeverExceedsConcurrencyCap()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // The fake extractor holds each call open 100 ms, so without a cap
        // all 5 images would be in flight at once.
        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 5);
        using var response = await client.PostAsync("/api/knowledge/extract", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(
            factory.MaxConcurrentExtractionsObserved <= 5,
            $"expected at most 5 concurrent extractions, saw {factory.MaxConcurrentExtractionsObserved}");
        Assert.True(
            factory.MaxConcurrentExtractionsObserved >= 2,
            "expected extractions to overlap up to the cap, saw no overlap");
    }

    [Fact]
    public async Task Generate_FourthChapterOnSameDay_Returns429WithRetryAfter()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Create the learning profile by extracting once.
        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        // Three chapters within the same minute: allowed.
        for (var i = 0; i < 3; i++)
        {
            using var generate = await client.PostAsync(
                "/api/stories/generate",
                AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        // The fourth is over the daily limit.
        using var rejected = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));

        Assert.Equal((HttpStatusCode)429, rejected.StatusCode);
        Assert.True(rejected.Headers.Contains("Retry-After"), "the 429 must carry a Retry-After header");

        var problem = await rejected.Content.ReadFromJsonAsync<HttpValidationProblemDetailsStub>(JsonOptions);
        Assert.NotNull(problem);
        Assert.Equal("Daily story limit reached", problem.Title);
    }

    [Fact]
    public async Task Extract_AfterThirdChapterOnSameDay_Returns429BeforeTranscribing()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Three chapters: the day's quota is spent.
        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        for (var i = 0; i < 3; i++)
        {
            using var generate = await client.PostAsync(
                "/api/stories/generate",
                AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        // The next upload is rejected before any transcription runs.
        // The fake extractor throws if reached: too-late enforcement fails the test.
        factory.EnsureExtractorThrows = true;
        using var rejected = await client.PostAsync(
            "/api/knowledge/extract",
            AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1));

        Assert.Equal((HttpStatusCode)429, rejected.StatusCode);
        Assert.True(rejected.Headers.Contains("Retry-After"), "the 429 must carry a Retry-After header");
    }

    [Fact]
    public async Task GetChapters_ReturnsChaptersInReadingOrder()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        var chapterNumbers = new List<int>();
        for (var i = 0; i < 2; i++)
        {
            using var generate = await client.PostAsync(
                "/api/stories/generate",
                AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

            // The generate response carries the new chapter's number so the
            // client can redirect without re-fetching the chapter list.
            var generated = await generate.Content.ReadFromJsonAsync<GenerateStub>(JsonOptions);
            Assert.NotNull(generated);
            chapterNumbers.Add(generated.ChapterNumber);
        }
        Assert.Equal([1, 2], chapterNumbers);

        using var chaptersResponse = await client.GetAsync("/api/stories/chapters");

        Assert.Equal(HttpStatusCode.OK, chaptersResponse.StatusCode);

        var chapters = await chaptersResponse.Content
            .ReadFromJsonAsync<ChaptersStub>(JsonOptions);

        Assert.NotNull(chapters);
        Assert.Equal([1, 2], chapters.Chapters.Select(c => c.ChapterNumber).ToArray());
        Assert.All(chapters.Chapters, chapter =>
        {
            Assert.Equal("Hej", chapter.StoryTitle);
            Assert.Equal("Hej", chapter.Title); // each chapter carries its own title
        });

        // Chapter 1: the story-introduced word (ai) plus the notebook word
        // appearing for the first time (extracted). The green word's
        // definition is the model's word-level gloss, which wins over the
        // notebook's own translation.
        var first = chapters.Chapters[0].NewWords;
        Assert.Equal(
            [("sade", "said", "ai"), ("hej", "hello (word-level gloss)", "extracted")],
            first.Select(word => (word.Word, word.Definition!, word.Kind!)).ToArray());

        // Chapter 2: "hej" was already seen in chapter 1, so only the
        // story-introduced word remains — first appearances only.
        var second = chapters.Chapters[1].NewWords;
        Assert.Equal(
            [("sade", "said", "ai")],
            second.Select(word => (word.Word, word.Definition!, word.Kind!)).ToArray());
    }

    [Fact]
    public async Task Generate_WithComicFormat_StoresComicJsonAndTranscript()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        // Pick the comic format for the active profile.
        using var patch = await client.PatchAsJsonAsync(
            "/api/users/me/format",
            new { preferredFormat = "comic" });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

        var result = await generate.Content.ReadFromJsonAsync<GenerateResultStub>(JsonOptions);
        Assert.NotNull(result);
        Assert.Equal(1, result.ChapterNumber);
        Assert.Null(result.Story);
        Assert.NotNull(result.Comic);
        Assert.Equal(2, result.Comic.Panels.Count);

        // The chapters list carries the comic JSON and the dialogue
        // transcript as content, so the app can render panels anytime.
        using var chaptersResponse = await client.GetAsync("/api/stories/chapters");
        var chapters = await chaptersResponse.Content.ReadFromJsonAsync<ChaptersStub>(JsonOptions);
        Assert.NotNull(chapters);
        var chapter = Assert.Single(chapters.Chapters);
        Assert.NotNull(chapter.Comic);
        Assert.Contains("panels", chapter.Comic);
        Assert.Contains("Hej! sade hon.", chapter.Content);
    }

    [Fact]
    public async Task Generate_WhenGenerationExceedsTheBudget_Returns503NotAHanging504()
    {
        using var factory = new AuthenticatedWebApplicationFactory
        {
            GenerationBudgetSeconds = 1,
            StoryDelay = TimeSpan.FromSeconds(30)
        };
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));

        // The request-level budget (1 s here, 50 s in prod) fires well
        // before the load balancer's 60 s idle timeout: a clean, retryable
        // 503 instead of a 504.
        Assert.Equal((HttpStatusCode)503, generate.StatusCode);
        var problem = await generate.Content.ReadFromJsonAsync<HttpValidationProblemDetailsStub>(JsonOptions);
        Assert.Equal("Generation timed out", problem?.Title);
    }

    [Fact]
    public async Task ComicImage_RendersInBackground_ThenServesPng()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        using var patch = await client.PatchAsJsonAsync(
            "/api/users/me/format",
            new { preferredFormat = "comic" });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

        // Rendering not requested yet: 202, no image.
        using var initial = await client.GetAsync("/api/stories/chapters/1/comic-image");
        Assert.Equal((HttpStatusCode)202, initial.StatusCode);

        // Trigger the background rendering (idempotent).
        using var trigger = await client.PostAsync("/api/stories/chapters/1/comic-image", null);
        Assert.Equal((HttpStatusCode)202, trigger.StatusCode);
        using var retrigger = await client.PostAsync("/api/stories/chapters/1/comic-image", null);
        Assert.Equal((HttpStatusCode)202, retrigger.StatusCode);

        // Poll until the background task stored the panel images.
        List<string>? panels = null;
        for (var i = 0; i < 100 && panels == null; i++)
        {
            using var poll = await client.GetAsync("/api/stories/chapters/1/comic-image");
            if (poll.StatusCode == HttpStatusCode.OK)
            {
                var body = await poll.Content.ReadFromJsonAsync<ComicImageStub>(JsonOptions);
                panels = body?.Panels;
            }
            else
            {
                Assert.Equal((HttpStatusCode)202, poll.StatusCode);
                await Task.Delay(100);
            }
        }

        Assert.NotNull(panels);
        var expectedDataUrl = "data:image/png;base64,"
                              + Convert.ToBase64String(AuthenticatedWebApplicationFactory.ComicPngBytes);
        Assert.All(panels, panel => Assert.Equal(expectedDataUrl, panel));

        // The chapters list reports the ready status.
        using var chaptersResponse = await client.GetAsync("/api/stories/chapters");
        var chapters = await chaptersResponse.Content.ReadFromJsonAsync<ChaptersStub>(JsonOptions);
        Assert.Equal("ready", Assert.Single(chapters!.Chapters).ComicImageStatus);
    }

    [Fact]
    public async Task ComicImage_OnStoryChapter_Returns404()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        // Default format is story: no comic JSON on the chapter.
        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

        using var get = await client.GetAsync("/api/stories/chapters/1/comic-image");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        using var post = await client.PostAsync("/api/stories/chapters/1/comic-image", null);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Fact]
    public async Task Generate_PassesPreferredGenre_ToTheGenerator_DefaultingToComedy()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        // No genre chosen: the generator receives the default (comedy).
        using (var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }
        Assert.Equal(["comedy"], factory.ReceivedGenres);

        // After picking a genre, the next chapter is generated with it.
        using var patch = await client.PatchAsJsonAsync(
            "/api/users/me/genre",
            new { preferredGenre = "adventure" });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        using (var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }
        Assert.Equal(["comedy", "adventure"], factory.ReceivedGenres);
    }

    [Fact]
    public async Task Generate_FeedsBackAndPersistsStoryState()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);

        // Chapter 1: no previous story state exists yet.
        using var first = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // Chapter 2: the state persisted after chapter 1 is fed back in.
        using var second = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        Assert.Equal(2, factory.ReceivedStoryStates.Count);
        Assert.Null(factory.ReceivedStoryStates[0]);
        Assert.NotNull(factory.ReceivedStoryStates[1]);
        Assert.Contains("Anna", factory.ReceivedStoryStates[1]);

        // The returned state is persisted on the story row.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var story = await db.Stories.SingleAsync();
        Assert.NotNull(story.StoryState);
        Assert.Contains("Anna", story.StoryState);
        Assert.Contains("plotSoFar", story.StoryState);
    }

    [Fact]
    public async Task Extract_WithoutLearningLanguage_Returns400BeforeTranscribing()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        // No SeedUser: the auto-created account has chosen no language yet.

        // The fake extractor throws if reached: enforcement must happen before.
        factory.EnsureExtractorThrows = true;
        using var response = await client.PostAsync(
            "/api/knowledge/extract",
            AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetailsStub>(JsonOptions);
        Assert.NotNull(problem);
        Assert.Equal("Learning language not chosen", problem.Title);
    }

    [Fact]
    public async Task Generate_WithoutLearningLanguage_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        // No SeedUser: the auto-created account has chosen no language yet.

        using var response = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(
                new NotebookKnowledge("Swedish", "page", [], [], [])));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SwitchingLanguage_SeparatesStoriesAndSharesTheQuota()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // One Swedish chapter.
        using var swedishForm = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", swedishForm))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        Assert.NotNull(knowledge);
        using (var generate = await client.PostAsync(
            "/api/stories/generate", AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        // Switch to French: a separate story begins at chapter 1.
        using (var switchResponse = await client.PatchAsync(
            "/api/users/me/learning-language",
            new StringContent(
                JsonSerializer.Serialize(new { learningLanguage = "fr" }, JsonOptions),
                Encoding.UTF8,
                "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, switchResponse.StatusCode);
        }

        using var frenchForm = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        knowledge = await (await client.PostAsync("/api/knowledge/extract", frenchForm))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        using (var generate = await client.PostAsync(
            "/api/stories/generate", AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!)))
        {
            var generated = await generate.Content.ReadFromJsonAsync<GenerateStub>(JsonOptions);
            Assert.NotNull(generated);
            Assert.Equal(1, generated.ChapterNumber); // the French story's own chapter 1
        }

        // The chapter list shows only the active language's chapters.
        using var chaptersResponse = await client.GetAsync("/api/stories/chapters");
        var chapters = await chaptersResponse.Content.ReadFromJsonAsync<ChaptersStub>(JsonOptions);
        Assert.NotNull(chapters);
        Assert.Equal([1], chapters.Chapters.Select(c => c.ChapterNumber).ToArray());

        // The quota is shared across languages: with one Swedish and one
        // French chapter spent, only today's third chapter is left.
        using (var generate = await client.PostAsync(
            "/api/stories/generate", AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        using var rejected = await client.PostAsync(
            "/api/stories/generate", AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal((HttpStatusCode)429, rejected.StatusCode);
    }

    private sealed record GenerateStub(int ChapterNumber);

    private sealed record ComicPanelStub(string Scene, List<LineStub> Lines);
    private sealed record LineStub(string Speaker, string Text);
    private sealed record ComicStub(string Title, List<ComicPanelStub> Panels);
    private sealed record GenerateResultStub(int ChapterNumber, object? Story, ComicStub? Comic);

    [Fact]
    public async Task Generate_UnclaimedNewWord_IsStillUnderlinedWithPlaceholder()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // The model used "vänta" but forgot to claim it in newWords: the
        // code-computed set still contains it, so it must be underlined
        // (blue) with a placeholder definition, never plain text.
        factory.StoryResult = factory.StoryResult with
        {
            Story = "Hej! Vänta! sade hon och log.",
            PotentiallyNewLanguage = ["vänta", "sade"]
        };

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var words = await db.ChapterNewWords
            .OrderBy(w => w.Position)
            .Select(w => new { w.Word, w.Definition, w.Kind })
            .ToListAsync();
        Assert.Contains(words, w => w.Word == "vänta" && w.Definition == "—" && w.Kind == "ai");
        Assert.Contains(words, w => w.Word == "sade" && w.Definition == "said" && w.Kind == "ai");
    }

    [Fact]
    public async Task Generate_ModelTextWithControlCharacters_IsSanitizedBeforeSave()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Prod incident 2026-12-21: the model emitted a NUL byte (0x00) in
        // generated text; Postgres rejected the save (22021 invalid byte
        // sequence) and the catch-all mapped it to a misleading 429. Every
        // model-derived string must be sanitized before persistence.
        factory.StoryResult = factory.StoryResult with
        {
            Title = "Hej\0",
            Story = "Hej! sade hon\0 och log.",
            PotentiallyNewLanguage = ["sade"],
            Summary = "Hon säger he\0j.",
            NewWords = [new NewWordDefinition("sade", "sa\0id")],
            WordGlosses = [new WordGloss("hej", "hel\0lo")],
            StoryState = new StoryState("An\0na", "Stockholm", "Chapter 1.")
        };

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        var knowledge = await (await client.PostAsync("/api/knowledge/extract", form))
            .Content.ReadFromJsonAsync<NotebookKnowledge>(JsonOptions);
        using var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));

        Assert.Equal(HttpStatusCode.OK, generate.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var story = await db.Stories.SingleAsync();
        var chapter = await db.StoryChapters.SingleAsync();
        var words = await db.ChapterNewWords.ToListAsync();

        Assert.False(story.CurrentSummary!.Contains('\0'));
        Assert.False(chapter.Title!.Contains('\0'));
        Assert.False(chapter.Content.Contains('\0'));
        Assert.False(chapter.ResultingSummary!.Contains('\0'));
        // The serialized story state JSON-escapes control characters.
        Assert.False(story.StoryState!.Contains('\0'));
        Assert.All(words, w => Assert.False(w.Word.Contains('\0')));
        Assert.All(words, w => Assert.False(w.Definition!.Contains('\0')));
        // The claim definition and the model gloss are cleaned, not dropped.
        Assert.Contains(words, w => w.Word == "sade" && w.Definition == "said" && w.Kind == "ai");
        Assert.Contains(words, w => w.Word == "hej" && w.Definition == "hello" && w.Kind == "extracted");
    }

    [Fact]
    public async Task Extract_ModelTextWithControlCharacters_IsSanitizedBeforeSave()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Same NUL-byte incident class as the generate path: extraction
        // model text is persisted to vocabulary_items / grammar_points.
        factory.ExtractorKnowledge = new NotebookKnowledge(
            "Swedish",
            "a notebook page",
            [new VocabularyEntry("he\0j", "hej", "hel\0lo", "interjection", "seen")],
            [new GrammarPoint("present\0 tense", "basic\0 present", [])],
            []);

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        using var response = await client.PostAsync("/api/knowledge/extract", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var items = await db.VocabularyItems.ToListAsync();
        var grammar = await db.GrammarPoints.ToListAsync();

        Assert.All(items, i =>
        {
            Assert.False(i.Term.Contains('\0'));
            Assert.False(i.NormalizedTerm.Contains('\0'));
            Assert.False(i.Translation!.Contains('\0'));
        });
        Assert.All(grammar, g =>
        {
            Assert.False(g.Name.Contains('\0'));
            Assert.False(g.Explanation.Contains('\0'));
        });
        // Cleaned, not dropped.
        Assert.Contains(items, i => i.Term == "hej" && i.NormalizedTerm == "hej" && i.Translation == "hello");
        Assert.Contains(grammar, g => g.Name == "present tense" && g.Explanation == "basic present");
    }

    private sealed record ChaptersStub(ChapterStub[] Chapters);

    private sealed record ComicImageStub(List<string> Panels);

    private sealed record ChapterStub(
        int ChapterNumber,
        string StoryTitle,
        string Title,
        string Content,
        string? Comic,
        string? ComicImageStatus,
        NewWordStub[] NewWords,
        DateTimeOffset CreatedAt);

    private sealed record NewWordStub(string Word, string? Definition, string? Kind);

    private sealed record HttpValidationProblemDetailsStub(string? Title);
}
