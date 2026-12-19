using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Vocabula.Core.AI;
using Vocabula.Core.Models;
using Vocabula.Api.Authorization;
using Vocabula.Api.Users;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Api.Tests;

/// <summary>
/// Factory that runs the real API with:
/// - the TestAuthHandler scheme so every request is authenticated
/// - an in-memory EF Core database instead of PostgreSQL
/// - fake AI services instead of Mistral calls
/// </summary>
public sealed class AuthenticatedWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>
    /// When true, any reach of the (fake) extractor throws - used by tests
    /// that must prove code is NOT reached.
    /// </summary>
    public bool EnsureExtractorThrows { get; set; }

    /// <summary>Overrides StoryGeneration:BudgetSeconds (e.g. 1 s in tests).</summary>
    public double? GenerationBudgetSeconds { get; set; }

    /// <summary>When set, the fake story generator waits this long (to test the budget).</summary>
    public TimeSpan? StoryDelay { get; set; }

    /// <summary>
    /// Inserts the account row matching the test principal, optionally with
    /// a UI language and/or learning language preference. Call after
    /// CreateClient, so the in-memory database exists.
    /// </summary>
    public void SeedUser(string? language = null, string? learningLanguage = null)
    {
        var user = new Vocabula.Core.Domain.AppUser
        {
            Id = Guid.NewGuid(),
            IdentityProvider = "https://cognito-idp.test.amazonaws.com/test",
            ExternalSubject = "11111111-1111-1111-1111-111111111111",
            Language = language,
            LearningLanguage = learningLanguage,
            CreatedAt = DateTimeOffset.UtcNow
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        db.AppUsers.Add(user);
        db.SaveChanges();
    }

    public NotebookKnowledge ExtractorKnowledge { get; set; } = new(
        "Swedish",
        "a notebook page",
        [new VocabularyEntry("hej", "hej", "hello", "interjection", "seen")],
        [new GrammarPoint("present tense", "basic present", [])],
        []);

    public GeneratedStory StoryResult { get; set; } = new(
        "Hej",
        "Hej! sade hon och log.",
        ["hej"],
        ["present tense"],
        ["sade"],
        "Hon säger hej.",
        [new NewWordDefinition("sade", "said")],
        [new WordGloss("hej", "hello (word-level gloss)")],
        new StoryState("Anna", "Stockholm", "Chapter 1."));

    /// <summary>
    /// When true, the fake Cognito deleter throws - used by tests proving
    /// that a failed identity deletion leaves all data intact.
    /// </summary>
    public bool EnsureCognitoDeleterThrows { get; set; }

    /// <summary>Subjects passed to the fake Cognito deleter, in call order.</summary>
    public IReadOnlyList<string> DeletedSubjects => _cognitoDeleter.DeletedSubjects;

    private readonly FakeCognitoUserDeleter _cognitoDeleter = new();
    private readonly FakeExtractor _extractor;

    public AuthenticatedWebApplicationFactory()
    {
        _extractor = new FakeExtractor(() => ExtractorKnowledge, () => EnsureExtractorThrows);
    }

    /// <summary>Peak number of concurrent ExtractAsync calls observed.</summary>
    public int MaxConcurrentExtractionsObserved => _extractor.MaxConcurrent;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Cognito:Authority"] = "https://cognito-idp.test.amazonaws.com/test",
                ["Authentication:Cognito:AppClientId"] = "test-client-id",
                ["Authentication:Cognito:UserPoolId"] = "eu-west-3_testpool",
                ["MISTRAL_API_KEY"] = "test-key",
                ["ConnectionStrings:VocabulaDb"] = "Host=localhost;Database=test",
                ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
                ["StoryGeneration:BudgetSeconds"] = (GenerationBudgetSeconds ?? 50).ToString(System.Globalization.CultureInfo.InvariantCulture)
            });

            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:VocabulaDb"] = "placeholder"
            });
        });

        builder.ConfigureServices(services =>
        {
            // Swap PostgreSQL for a fresh in-memory database per factory. EF Core
            // registers the Npgsql options both as DbContextOptions and as an
            // IDbContextOptionsConfiguration; both must go, or the context ends
            // up configured for two providers at once.
            services.RemoveAll(typeof(DbContextOptions<VocabulaDbContext>));
            services.RemoveAll(typeof(IDbContextOptionsConfiguration<VocabulaDbContext>));
            var databaseName = $"vocabula-test-{Guid.NewGuid()}";
            services.AddDbContext<VocabulaDbContext>(options => options.UseInMemoryDatabase(databaseName));

            // Make every request authenticate with a fixed principal.
            services
                .AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<TestAuthHandlerOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

            // Fake AI services.
            services.Replace(ServiceDescriptor.Singleton<INotebookKnowledgeExtractor>(_extractor));
            services.Replace(ServiceDescriptor.Singleton<IStoryGenerator>(
                new FakeStoryGenerator(() => StoryResult, state => ReceivedStoryStates.Add(state), genre => ReceivedGenres.Add(genre), () => ComicResult, StoryDelay, knowledge => ReceivedKnowledges.Add(knowledge))));
            services.Replace(ServiceDescriptor.Singleton<IComicImageRenderer>(new FakeComicImageRenderer()));

            _cognitoDeleter.ThrowOnDelete = () => EnsureCognitoDeleterThrows;
            services.Replace(ServiceDescriptor.Singleton<ICognitoUserDeleter>(_cognitoDeleter));

            // The real CurrentAppUser upserts via relational SQL (ON CONFLICT
            // ... RETURNING), which the InMemory provider cannot execute; the
            // upsert itself is covered by CurrentAppUserUpsertTests on SQLite.
            services.Replace(ServiceDescriptor.Scoped<ICurrentAppUser>(sp =>
                new TestCurrentAppUser(
                    sp.GetRequiredService<IHttpContextAccessor>(),
                    sp.GetRequiredService<VocabulaDbContext>())));
        });

        return base.CreateHost(builder);
    }

    /// <summary>Find-or-create user resolution that works on the InMemory provider.</summary>
    private sealed class TestCurrentAppUser(IHttpContextAccessor accessor, VocabulaDbContext db) : ICurrentAppUser
    {
        public async Task<Guid> GetUserIdAsync()
        {
            var iss = accessor.HttpContext!.User.FindFirstValue("iss")!;
            var sub = accessor.HttpContext!.User.FindFirstValue("sub")!;
            var existing = await db.AppUsers
                .FirstOrDefaultAsync(u => u.IdentityProvider == iss && u.ExternalSubject == sub);
            if (existing != null)
            {
                return existing.Id;
            }
            var user = new Vocabula.Core.Domain.AppUser
            {
                Id = Guid.NewGuid(),
                IdentityProvider = iss,
                ExternalSubject = sub,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.AppUsers.Add(user);
            await db.SaveChangesAsync();
            return user.Id;
        }
    }

    private sealed class FakeExtractor(Func<NotebookKnowledge> knowledge, Func<bool> throwIfReached) : INotebookKnowledgeExtractor
    {
        private int _current;
        public int MaxConcurrent { get; private set; }

        public async Task<NotebookKnowledge> ExtractAsync(
            Stream image,
            string mediaType,
            string? expectedLanguageName = null,
            string? definitionLanguageName = null,
            CancellationToken cancellationToken = default)
        {
            if (throwIfReached())
            {
                throw new InvalidOperationException("The extractor was reached, but the test required it not to be.");
            }

            // Track overlap and hold the call briefly so parallel extractions
            // actually overlap (used by the concurrency-cap regression test).
            var now = Interlocked.Increment(ref _current);
            MaxConcurrent = Math.Max(MaxConcurrent, now);
            try
            {
                await Task.Delay(100, cancellationToken);
                image.ReadByte(); // consume something like the real client would
                return knowledge();
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    /// <summary>Every previousStoryState the fake generator was called with.</summary>
    public List<string?> ReceivedStoryStates { get; } = [];

    /// <summary>Every genre the fake generator was called with.</summary>
    public List<string?> ReceivedGenres { get; } = [];

    /// <summary>Every NotebookKnowledge the fake generator was called with.</summary>
    public List<NotebookKnowledge> ReceivedKnowledges { get; } = [];

    /// <summary>Comic returned by the fake generator when the format is comic.</summary>
    public ComicStrip ComicResult { get; set; } = new(
        "Hej",
        [
            new ComicPanel("🏠 Köket", [new ComicLine("Sara", "Hej! sade hon.")]),
            new ComicPanel("☕ Caféet", [new ComicLine("Jenny", "Hej!")]),
        ],
        ["sade"],
        "Sara säger hej.",
        [new NewWordDefinition("sade", "said")],
        [new WordGloss("hej", "hello (word-level gloss)")],
        new StoryState("Sara, Jenny", "Stockholm", "Chapter 1."));

    private sealed class FakeStoryGenerator(
        Func<GeneratedStory> story,
        Action<string?> recordState,
        Action<string?> recordGenre,
        Func<ComicStrip> comic,
        TimeSpan? delay = null,
        Action<NotebookKnowledge>? recordKnowledge = null) : IStoryGenerator
    {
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
            recordState(previousStoryState);
            recordGenre(genre);
            recordKnowledge?.Invoke(knowledge);
            if (delay is { } d)
            {
                await Task.Delay(d, cancellationToken);
            }
            return story();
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
            recordState(previousStoryState);
            recordGenre(genre);
            recordKnowledge?.Invoke(knowledge);
            if (delay is { } d)
            {
                await Task.Delay(d, cancellationToken);
            }
            return comic();
        }
    }

    /// <summary>Fake comic-strip renderer: returns fixed 1x1 PNG panels.</summary>
    private sealed class FakeComicImageRenderer : IComicImageRenderer
    {
        public Task<IReadOnlyList<byte[]>> RenderPanelsAsync(
            ComicStrip comic,
            string targetLanguage,
            string? genre,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<byte[]>>([ComicPngBytes, ComicPngBytes]);
    }

    /// <summary>1x1 white PNG the fake renderer "draws"; tests assert the served bytes equal this.</summary>
    public static readonly byte[] ComicPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>
    /// Records every subject it is asked to delete, and can be made to
    /// throw to simulate a failed Cognito call.
    /// </summary>
    private sealed class FakeCognitoUserDeleter : ICognitoUserDeleter
    {
        public Func<bool> ThrowOnDelete { get; set; } = () => false;
        public List<string> DeletedSubjects { get; } = [];

        public Task<bool> DeleteAsync(string subject, CancellationToken cancellationToken)
        {
            if (ThrowOnDelete())
            {
                throw new InvalidOperationException("Simulated Cognito failure.");
            }

            DeletedSubjects.Add(subject);
            return Task.FromResult(true);
        }
    }

    public static StringContent KnowledgeJson(NotebookKnowledge knowledge) =>
        new(
            JsonSerializer.Serialize(knowledge, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Encoding.UTF8,
            "application/json");

    public static MultipartFormDataContent NotebookForm(int imageCount, string fileName = "page.jpg")
    {
        var form = new MultipartFormDataContent();
        for (var i = 0; i < imageCount; i++)
        {
            var content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            form.Add(content, "Images", fileName);
        }

        return form;
    }
}
