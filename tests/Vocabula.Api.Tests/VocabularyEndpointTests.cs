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
        // pages that fed this chapter: it must be listed, green/extracted,
        // with the notebook's own translation.
        Assert.Contains(chapter.Words, w => w.Word == "tack" && w.Kind == "extracted" && w.Definition == "thank you");
        Assert.Contains(chapter.Words, w => w.Word == "sade" && w.Kind == "ai");
        // "hej" appears both as a used notebook word and as an extracted
        // item: listed once only.
        Assert.Single(chapter.Words, w => w.Word == "hej");
    }
}
