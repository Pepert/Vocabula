using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Vocabula.Api.Controllers;

namespace Vocabula.Api.Tests;

/// <summary>
/// Integration tests for GET /api/knowledge/vocabulary (the review page's
/// data source): notebook vocabulary and story-introduced words of the
/// active learning language, empty when nothing was learned yet.
/// </summary>
public sealed class VocabularyEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task GetVocabulary_NoLearningLanguage_ReturnsEmptyLists()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser();

        using var response = await client.GetAsync("/api/knowledge/vocabulary");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VocabularyReviewResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Empty(body.Chapters);
    }

    [Fact]
    public async Task GetVocabulary_AfterExtractAndGenerate_ReturnsNotebookAndIntroducedWords()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Extract stores the notebook vocabulary ("hej" -> "hello").
        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        using var extractResponse = await client.PostAsync("/api/knowledge/extract", form);
        Assert.Equal(HttpStatusCode.OK, extractResponse.StatusCode);
        var knowledge = await extractResponse.Content.ReadFromJsonAsync<Vocabula.Core.Models.NotebookKnowledge>(JsonOptions);

        // Generate stores the story-introduced word ("sade" -> "said").
        using var generateResponse = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generateResponse.StatusCode);

        using var response = await client.GetAsync("/api/knowledge/vocabulary");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VocabularyReviewResponse>(JsonOptions);
        Assert.NotNull(body);
        var chapter = Assert.Single(body.Chapters);
        Assert.Equal(1, chapter.ChapterNumber);
        // "sade" is story-introduced (ai/blue); "hej" is a notebook word
        // appearing in the chapter for the first time (extracted/green).
        Assert.Contains(chapter.Words, w => w.Word == "sade" && w.Kind == "ai" && w.Definition == "said");
        Assert.Contains(chapter.Words, w => w.Word == "hej" && w.Kind == "extracted");
        // The notebook page only taught "hej", which the story used: no extras.
        Assert.Empty(chapter.ExtraWords);
    }

    [Fact]
    public async Task GetVocabulary_ChapterSection_IncludesExtractedWordsTheStoryNeverUsed()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // The notebook page teaches "hej" AND "tack"; the generated story
        // only uses "hej" and introduces "sade".
        factory.ExtractorKnowledge = new Vocabula.Core.Models.NotebookKnowledge(
            "Swedish",
            "a notebook page",
            [
                new Vocabula.Core.Models.VocabularyEntry("hej", "hej", "hello", "interjection", "seen"),
                new Vocabula.Core.Models.VocabularyEntry("tack", "tack", "thank you", "interjection", "seen"),
            ],
            [new Vocabula.Core.Models.GrammarPoint("present tense", "basic present", [])],
            []);

        using var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1);
        using var extractResponse = await client.PostAsync("/api/knowledge/extract", form);
        Assert.Equal(HttpStatusCode.OK, extractResponse.StatusCode);
        var knowledge = await extractResponse.Content.ReadFromJsonAsync<Vocabula.Core.Models.NotebookKnowledge>(JsonOptions);

        // Before any chapter exists, the review page is empty: extracted
        // words are not shown until the chapter they fed is generated.
        using var earlyResponse = await client.GetAsync("/api/knowledge/vocabulary");
        var earlyBody = await earlyResponse.Content.ReadFromJsonAsync<VocabularyReviewResponse>(JsonOptions);
        Assert.NotNull(earlyBody);
        Assert.Empty(earlyBody.Chapters);

        using var generateResponse = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge!));
        Assert.Equal(HttpStatusCode.OK, generateResponse.StatusCode);

        using var response = await client.GetAsync("/api/knowledge/vocabulary");
        var body = await response.Content.ReadFromJsonAsync<VocabularyReviewResponse>(JsonOptions);
        Assert.NotNull(body);
        var chapter = Assert.Single(body.Chapters);

        // "tack" never appears in the story, but was extracted from the
        // pages that fed this chapter: it goes to the foldable ExtraWords,
        // green/extracted, with the notebook's own translation.
        var extra = Assert.Single(chapter.ExtraWords);
        Assert.Equal("tack", extra.Word);
        Assert.Equal("extracted", extra.Kind);
        Assert.Equal("thank you", extra.Definition);
        Assert.Contains(chapter.Words, w => w.Word == "sade" && w.Kind == "ai");
        // "hej" is a used notebook word: listed once, in Words only.
        Assert.Single(chapter.Words, w => w.Word == "hej");
        Assert.DoesNotContain(chapter.ExtraWords, w => w.Word == "hej");
    }

    [Fact]
    public async Task GetVocabulary_Chapters_SplitWordsByBatch_AndNeverRepeatAcrossChapters()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        // Batch 1 teaches "hej"; chapter 1 uses it and introduces "sade".
        using (var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/knowledge/extract", form)).StatusCode);
        }
        var knowledge1 = factory.ExtractorKnowledge;
        using (var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(knowledge1)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        // Batch 2 teaches "tack". Chapter 2's story reuses "sade" (already
        // introduced in chapter 1): it must not be re-introduced.
        factory.ExtractorKnowledge = new Vocabula.Core.Models.NotebookKnowledge(
            "Swedish",
            "another notebook page",
            [new Vocabula.Core.Models.VocabularyEntry("tack", "tack", "thank you", "interjection", "seen")],
            [],
            []);
        using (var form = AuthenticatedWebApplicationFactory.NotebookForm(imageCount: 1))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/knowledge/extract", form)).StatusCode);
        }
        using (var generate = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(factory.ExtractorKnowledge)))
        {
            Assert.Equal(HttpStatusCode.OK, generate.StatusCode);
        }

        using var response = await client.GetAsync("/api/knowledge/vocabulary");
        var body = await response.Content.ReadFromJsonAsync<VocabularyReviewResponse>(JsonOptions);
        Assert.NotNull(body);
        Assert.Equal(2, body.Chapters.Count);

        var chapter1 = body.Chapters[0];
        var chapter2 = body.Chapters[1];

        // Batch 1's word landed in chapter 1; batch 2's word in chapter 2's
        // foldable extras (the chapter-2 story used no new words).
        Assert.Contains(chapter1.Words, w => w.Word == "hej");
        Assert.Contains(chapter1.Words, w => w.Word == "sade" && w.Kind == "ai");
        Assert.Contains(chapter2.ExtraWords, w => w.Word == "tack" && w.Kind == "extracted" && w.Definition == "thank you");

        // No word repeats across chapters: "sade" (introduced in chapter 1)
        // is not re-introduced in chapter 2, and "hej" stays in chapter 1.
        Assert.DoesNotContain(chapter2.Words, w => w.Word == "sade");
        Assert.DoesNotContain(chapter2.Words, w => w.Word == "hej");
        Assert.DoesNotContain(chapter2.ExtraWords, w => w.Word == "hej");
        var allWords = body.Chapters
            .SelectMany(c => c.Words.Concat(c.ExtraWords))
            .Select(w => w.Word.ToLowerInvariant())
            .ToList();
        Assert.Equal(allWords.Count, allWords.Distinct().Count());
    }
}
