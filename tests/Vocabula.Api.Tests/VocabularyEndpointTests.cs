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
        Assert.Empty(body.Notebook);
        Assert.Empty(body.Introduced);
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
        Assert.Contains(body.Notebook, entry => entry.Term == "hej" && entry.Translation == "hello");
        Assert.Contains(body.Introduced, entry => entry.Term == "sade" && entry.Translation == "said");
    }
}
