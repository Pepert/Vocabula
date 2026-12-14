using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Core.Domain;
using Vocabula.Infrastructure.Persistence;

namespace Vocabula.Infrastructure.Tests;

public sealed class WhitelistStoreTests
{
    private static (WhitelistStore store, VocabulaDbContext db) CreateStore(string dbName)
    {
        var services = new ServiceCollection();
        services.AddDbContext<VocabulaDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddMemoryCache();
        var provider = services.BuildServiceProvider();
        var store = new WhitelistStore(provider, provider.GetRequiredService<IMemoryCache>());
        return (store, provider.GetRequiredService<VocabulaDbContext>());
    }

    [Fact]
    public async Task IsWhitelistedAsync_MatchesCaseInsensitively()
    {
        var (store, db) = CreateStore(nameof(IsWhitelistedAsync_MatchesCaseInsensitively));
        db.WhitelistedEmails.Add(new WhitelistedEmail { Email = "tester@example.com", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.True(await store.IsWhitelistedAsync("TESTER@example.com"));
        Assert.False(await store.IsWhitelistedAsync("other@example.com"));
        Assert.False(await store.IsWhitelistedAsync(null));
        Assert.False(await store.IsWhitelistedAsync("  "));
    }

    [Fact]
    public async Task IsWhitelistedAsync_EmptyTable_ReturnsFalse()
    {
        var (store, _) = CreateStore(nameof(IsWhitelistedAsync_EmptyTable_ReturnsFalse));
        Assert.False(await store.IsWhitelistedAsync("anyone@example.com"));
    }

    [Fact]
    public async Task IsWhitelistedAsync_PicksUpNewRowAfterCacheExpiry()
    {
        var (store, db) = CreateStore(nameof(IsWhitelistedAsync_PicksUpNewRowAfterCacheExpiry));
        Assert.False(await store.IsWhitelistedAsync("late@example.com"));

        db.WhitelistedEmails.Add(new WhitelistedEmail { Email = "late@example.com", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        // still cached
        Assert.False(await store.IsWhitelistedAsync("late@example.com"));

        // simulate TTL expiry
        var cache = (IMemoryCache)store.GetType()
            .GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(store)!;
        cache.Remove("whitelist:emails");
        Assert.True(await store.IsWhitelistedAsync("late@example.com"));
    }
}
