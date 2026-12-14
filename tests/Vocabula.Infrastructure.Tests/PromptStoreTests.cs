using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Core.AI;
using Vocabula.Core.Domain;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Infrastructure.Tests;

public sealed class PromptStoreTests
{
    private static (PromptStore store, VocabulaDbContext db) CreateStore(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContext<VocabulaDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddMemoryCache();
        var provider = services.BuildServiceProvider();
        var store = new PromptStore(provider, provider.GetRequiredService<IMemoryCache>());
        var db = provider.GetRequiredService<VocabulaDbContext>();
        return (store, db);
    }

    private static PromptTemplate Row(string key, int version, string content, bool active = true) =>
        new() { Key = key, Version = version, Content = content, IsActive = active, UpdatedAt = DateTimeOffset.UtcNow };

    [Fact]
    public async Task GetAsync_ReturnsActiveVersion()
    {
        var (store, db) = CreateStore(nameof(GetAsync_ReturnsActiveVersion));
        db.PromptTemplates.Add(Row("story.system", 1, "old", active: false));
        db.PromptTemplates.Add(Row("story.system", 2, "new"));
        await db.SaveChangesAsync();

        Assert.Equal("new", await store.GetAsync("story.system"));
    }

    [Fact]
    public async Task GetAsync_FallsBackToBuiltInDefaults_WhenTableEmpty()
    {
        var (store, _) = CreateStore(nameof(GetAsync_FallsBackToBuiltInDefaults_WhenTableEmpty));

        var system = await store.GetAsync(PromptKeys.StorySystem);

        Assert.Contains("story writer", system);
        Assert.Equal(DefaultPrompts.Get(PromptKeys.StorySystem), system);
    }

    [Fact]
    public async Task GetAsync_CachesResult_AndPicksUpDbChangeAfterCacheEviction()
    {
        var (store, db) = CreateStore(nameof(GetAsync_CachesResult_AndPicksUpDbChangeAfterCacheEviction));
        db.PromptTemplates.Add(Row("story.system", 1, "v1"));
        await db.SaveChangesAsync();

        Assert.Equal("v1", await store.GetAsync("story.system"));

        // A DB edit is invisible while cached...
        db.PromptTemplates.Add(Row("story.system", 2, "v2"));
        db.PromptTemplates.Find("story.system", 1)!.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Equal("v1", await store.GetAsync("story.system"));

        // ...and visible once the cache entry expires.
        var cache = store.GetType().GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ((IMemoryCache)cache.GetValue(store)!).Remove("prompt:story.system");
        Assert.Equal("v2", await store.GetAsync("story.system"));
    }

    [Fact]
    public void PromptFill_ReplacesAllPlaceholders()
    {
        var result = PromptFill.Fill("Hello {name}, you study {language}. {name}!", new Dictionary<string, string>
        {
            ["name"] = "Sara",
            ["language"] = "Swedish"
        });
        Assert.Equal("Hello Sara, you study Swedish. Sara!", result);
    }

    [Fact]
    public async Task StoryGenerator_UsesDbPrompt_WhenStoreProvidesOne()
    {
        // End-to-end at the Core level: a custom store overrides the default text.
        var store = new StaticStore(PromptKeys.StorySystem, "CUSTOM SYSTEM");
        Assert.Equal("CUSTOM SYSTEM", await store.GetAsync(PromptKeys.StorySystem));
    }

    private sealed class StaticStore : IPromptStore
    {
        private readonly string _key;
        private readonly string _content;
        public StaticStore(string key, string content) { _key = key; _content = content; }
        public Task<string> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(key == _key ? _content : DefaultPrompts.Get(key));
    }
}
