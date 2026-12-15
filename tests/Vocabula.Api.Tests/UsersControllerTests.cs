using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Vocabula.Core.Domain;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Api.Tests;

/// <summary>
/// Account-level preferences: the language stored on the user's record,
/// served by /api/users/me and updated through its PATCH version.
/// </summary>
public sealed class UsersControllerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task GetMe_ReturnsLanguageFromTheUserRecord()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();
        factory.SeedUser(language: "fr");

        var response = await client.GetAsync("/api/users/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var me = await response.Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("fr", me.Language);
    }

    [Fact]
    public async Task GetMe_WithoutLanguagePreference_ReturnsNull()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);

        Assert.NotNull(me);
        Assert.Null(me.Language);
    }

    [Fact]
    public async Task UpdateMe_PatchLanguage_PersistsAndServesIt()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var updated = await client.PatchAsJsonAsync(
            "/api/users/me",
            new UpdateRequestStub(Language: "fr"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        // Rounds-tripped through the database, not just echoed: fetch again.
        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("fr", me.Language);
    }

    [Fact]
    public async Task UpdateMe_WithUnsupportedLanguage_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var rejected = await client.PatchAsJsonAsync(
            "/api/users/me",
            new UpdateRequestStub(Language: "sv"));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Null(me.Language); // unchanged
    }

    private sealed record MeStub(Guid UserId, string? Language, string? LearningLanguage, string? PreferredGenre, string? PreferredFormat);

    private sealed record UpdateRequestStub(string? Language);

    private sealed record UpdateLearningLanguageRequestStub(string LearningLanguage);

    private sealed record UpdatePreferredGenreRequestStub(string? PreferredGenre);

    private sealed record UpdatePreferredFormatRequestStub(string? PreferredFormat);

    private static async Task<HttpClient> ClientWithActiveProfileAsync(AuthenticatedWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        // Choosing the learning language creates the profile that carries
        // the per-language preferences.
        var response = await client.PatchAsJsonAsync(
            "/api/users/me/learning-language",
            new UpdateLearningLanguageRequestStub("sv"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    [Fact]
    public async Task UpdateLearningLanguage_PersistsAndServesIt()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var updated = await client.PatchAsJsonAsync(
            "/api/users/me/learning-language",
            new UpdateLearningLanguageRequestStub("es"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        // Rounds-tripped through the database, not just echoed: fetch again.
        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("es", me.LearningLanguage);
        Assert.Null(me.Language); // the UI language is a separate concern
    }

    [Fact]
    public async Task UpdatePreferredGenre_PersistsAndServesIt()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory);

        var updated = await client.PatchAsJsonAsync(
            "/api/users/me/genre",
            new UpdatePreferredGenreRequestStub("horror"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        // Rounds-tripped through the database, not just echoed: fetch again.
        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("horror", me.PreferredGenre);
    }

    [Fact]
    public async Task UpdatePreferredGenre_Null_ResetsToDefault()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory);

        await client.PatchAsJsonAsync("/api/users/me/genre", new UpdatePreferredGenreRequestStub("romance"));
        var reset = await client.PatchAsJsonAsync("/api/users/me/genre", new UpdatePreferredGenreRequestStub(null));
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Null(me.PreferredGenre); // null = default (comedy) at generation time
    }

    [Fact]
    public async Task UpdatePreferredGenre_WithUnsupportedGenre_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory);

        var rejected = await client.PatchAsJsonAsync(
            "/api/users/me/genre",
            new UpdatePreferredGenreRequestStub("western"));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Null(me.PreferredGenre); // unchanged
    }

    [Fact]
    public async Task UpdatePreferredFormat_PersistsOnTheActiveProfile_AndServesIt()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory);

        var updated = await client.PatchAsJsonAsync(
            "/api/users/me/format",
            new UpdatePreferredFormatRequestStub("comic"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("comic", me.PreferredFormat);
        Assert.Null(me.PreferredGenre); // genre untouched: separate preference
    }

    [Fact]
    public async Task UpdatePreferredFormat_WithUnsupportedFormat_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory);

        var rejected = await client.PatchAsJsonAsync(
            "/api/users/me/format",
            new UpdatePreferredFormatRequestStub("manga"));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Preferences_AreScopedToTheActiveLearningLanguage()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        factory.SeedUser();
        using var client = await ClientWithActiveProfileAsync(factory); // sv

        await client.PatchAsJsonAsync("/api/users/me/genre", new UpdatePreferredGenreRequestStub("horror"));
        await client.PatchAsJsonAsync("/api/users/me/format", new UpdatePreferredFormatRequestStub("comic"));

        // Switch the active language: its profile has its own (default) prefs.
        await client.PatchAsJsonAsync("/api/users/me/learning-language", new UpdateLearningLanguageRequestStub("es"));
        var es = await (await client.GetAsync("/api/users/me")).Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(es);
        Assert.Equal("es", es.LearningLanguage);
        Assert.Null(es.PreferredGenre);
        Assert.Null(es.PreferredFormat);

        // Switching back to sv shows sv's prefs again.
        await client.PatchAsJsonAsync("/api/users/me/learning-language", new UpdateLearningLanguageRequestStub("sv"));
        var sv = await (await client.GetAsync("/api/users/me")).Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(sv);
        Assert.Equal("horror", sv.PreferredGenre);
        Assert.Equal("comic", sv.PreferredFormat);
    }

    [Fact]
    public async Task UpdateLearningLanguage_Italian_IsAccepted()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var updated = await client.PatchAsJsonAsync(
            "/api/users/me/learning-language",
            new UpdateLearningLanguageRequestStub("it"));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Equal("it", me.LearningLanguage);
    }

    [Fact]
    public async Task UpdateLearningLanguage_WithUnsupportedCode_Returns400()
    {
        using var factory = new AuthenticatedWebApplicationFactory();
        using var client = factory.CreateClient();

        var rejected = await client.PatchAsJsonAsync(
            "/api/users/me/learning-language",
            new UpdateLearningLanguageRequestStub("de"));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        var me = await (await client.GetAsync("/api/users/me"))
            .Content.ReadFromJsonAsync<MeStub>(JsonOptions);
        Assert.NotNull(me);
        Assert.Null(me.LearningLanguage); // unchanged
    }
}
