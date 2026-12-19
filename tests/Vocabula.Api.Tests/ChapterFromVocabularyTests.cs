using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Api.Controllers;
using Vocabula.Core.Models;
using Vocabula.Infrastructure.Persistence;
using Domain = Vocabula.Core.Domain;

namespace Vocabula.Api.Tests;

/// <summary>
/// Integration tests of the "create from my vocabulary" flow: the
/// eligibility endpoint, the server-side threshold enforcement on
/// generate?source=vocabulary, and the guarantee that this source
/// generates from stored knowledge only (extracted payload emptied
/// server-side). The default notebook source must stay unchanged.
/// </summary>
public sealed class ChapterFromVocabularyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static void SeedProfileWithKnowledge(
        AuthenticatedWebApplicationFactory factory,
        string languageCode,
        int vocabularyCount,
        int grammarCount)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var user = db.AppUsers.Single();
        var profile = new Domain.LearningProfile
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            LanguageCode = languageCode,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.LearningProfiles.Add(profile);
        for (var i = 0; i < vocabularyCount; i++)
        {
            db.VocabularyItems.Add(new Domain.VocabularyItem
            {
                Id = Guid.NewGuid(),
                LearningProfileId = profile.Id,
                Term = $"word{i}",
                NormalizedTerm = $"word{i}",
                Translation = $"meaning{i}",
                FirstSeenAt = DateTimeOffset.UtcNow,
                TimesUsed = 0
            });
        }
        for (var i = 0; i < grammarCount; i++)
        {
            db.GrammarPoints.Add(new Domain.GrammarPoint
            {
                Id = Guid.NewGuid(),
                LearningProfileId = profile.Id,
                Name = $"rule{i}",
                Explanation = $"explanation{i}",
                FirstSeenAt = DateTimeOffset.UtcNow,
                TimesUsed = 0
            });
        }
        db.SaveChanges();
    }

    private static NotebookKnowledge ExtractedKnowledge() => new(
        "Swedish",
        "a notebook page",
        [new VocabularyEntry("hej", "hej", "hello", "interjection", "seen")],
        [new GrammarPoint("present tense", "basic present", [])],
        []);

    [Fact]
    public async Task Eligibility_NoProfile_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");

        using var response = await client.GetAsync("/api/stories/chapter-eligibility");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Eligibility_BelowThreshold_ReturnsCountsAndNotEligible()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 19, grammarCount: 2);

        var eligibility = await (await client.GetAsync("/api/stories/chapter-eligibility"))
            .Content.ReadFromJsonAsync<ChapterEligibilityResponse>(JsonOptions);

        Assert.NotNull(eligibility);
        Assert.Equal(19, eligibility.VocabularyCount);
        Assert.Equal(2, eligibility.GrammarCount);
        Assert.Equal(20, eligibility.MinVocabulary);
        Assert.Equal(3, eligibility.MinGrammar);
        Assert.False(eligibility.Eligible);
    }

    [Fact]
    public async Task Eligibility_AtThreshold_ReturnsEligible()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 20, grammarCount: 3);

        var eligibility = await (await client.GetAsync("/api/stories/chapter-eligibility"))
            .Content.ReadFromJsonAsync<ChapterEligibilityResponse>(JsonOptions);

        Assert.NotNull(eligibility);
        Assert.True(eligibility.Eligible);
    }

    [Fact]
    public async Task Generate_VocabularySource_BelowThreshold_Returns422AndCreatesNoChapter()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 19, grammarCount: 2);

        using var response = await client.PostAsync(
            "/api/stories/generate?source=vocabulary",
            AuthenticatedWebApplicationFactory.KnowledgeJson(ExtractedKnowledge()));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        // The counts travel in the problem details so the client can render
        // its upsell popup from the error alone.
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(19, body.RootElement.GetProperty("vocabularyCount").GetInt32());
        Assert.Equal(2, body.RootElement.GetProperty("grammarCount").GetInt32());
        Assert.Equal(20, body.RootElement.GetProperty("minVocabulary").GetInt32());
        Assert.Equal(3, body.RootElement.GetProperty("minGrammar").GetInt32());

        // No generation happened and no chapter was billed.
        Assert.Empty(factory.ReceivedKnowledges);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        Assert.Equal(0, await db.StoryChapters.CountAsync());
    }

    [Fact]
    public async Task Generate_VocabularySource_Eligible_GeneratesFromStoredKnowledgeOnly()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 20, grammarCount: 3);

        // The client sends a full extracted payload; the server must empty
        // it so the chapter comes from stored knowledge only.
        using var response = await client.PostAsync(
            "/api/stories/generate?source=vocabulary",
            AuthenticatedWebApplicationFactory.KnowledgeJson(ExtractedKnowledge()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var received = Assert.Single(factory.ReceivedKnowledges);
        Assert.Empty(received.Vocabulary);
        Assert.Empty(received.GrammarPoints);
        Assert.Empty(received.UncertainItems);
        Assert.Equal("", received.SourceSummary);
        Assert.Null(received.TenseInventory);

        var generated = await response.Content.ReadFromJsonAsync<GenerateChapterResponse>(JsonOptions);
        Assert.NotNull(generated);
        Assert.Equal(1, generated.ChapterNumber);
    }

    [Fact]
    public async Task Generate_UnknownSource_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 20, grammarCount: 3);

        using var response = await client.PostAsync(
            "/api/stories/generate?source=bogus",
            AuthenticatedWebApplicationFactory.KnowledgeJson(ExtractedKnowledge()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(factory.ReceivedKnowledges);
    }

    [Fact]
    public async Task Generate_DefaultSource_KeepsExtractedKnowledge()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(learningLanguage: "sv");
        SeedProfileWithKnowledge(factory, "sv", vocabularyCount: 20, grammarCount: 3);

        using var response = await client.PostAsync(
            "/api/stories/generate",
            AuthenticatedWebApplicationFactory.KnowledgeJson(ExtractedKnowledge()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(factory.ReceivedKnowledges);
        Assert.Single(received.Vocabulary);
        Assert.Equal("a notebook page", received.SourceSummary);
    }
}
