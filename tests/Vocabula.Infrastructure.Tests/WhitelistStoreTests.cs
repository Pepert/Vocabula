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
    public async Task IsWhitelistedAsync_MatchesByUserId()
    {
        var (store, db) = CreateStore(nameof(IsWhitelistedAsync_MatchesByUserId));
        db.WhitelistedUsers.Add(new WhitelistedUser { UserId = Guid.Parse("11111111-1111-1111-1111-111111111111"), CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.True(await store.IsWhitelistedAsync(Guid.Parse("11111111-1111-1111-1111-111111111111")));
        Assert.False(await store.IsWhitelistedAsync(Guid.NewGuid()));
        Assert.False(await store.IsWhitelistedAsync(Guid.Empty));
        Assert.False(await store.IsWhitelistedAsync(Guid.Empty));
    }

    [Fact]
    public async Task IsWhitelistedAsync_EmptyTable_ReturnsFalse()
    {
        var (store, _) = CreateStore(nameof(IsWhitelistedAsync_EmptyTable_ReturnsFalse));
        Assert.False(await store.IsWhitelistedAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task IsWhitelistedAsync_PicksUpNewRowAfterCacheExpiry()
    {
        var (store, db) = CreateStore(nameof(IsWhitelistedAsync_PicksUpNewRowAfterCacheExpiry));
        Assert.False(await store.IsWhitelistedAsync(Guid.Parse("22222222-2222-2222-2222-222222222222")));

        db.WhitelistedUsers.Add(new WhitelistedUser { UserId = Guid.Parse("22222222-2222-2222-2222-222222222222"), CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        // still cached
        Assert.False(await store.IsWhitelistedAsync(Guid.Parse("22222222-2222-2222-2222-222222222222")));

        // simulate TTL expiry
        var cache = (IMemoryCache)store.GetType()
            .GetField("_cache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(store)!;
        cache.Remove("whitelist:user-ids");
        Assert.True(await store.IsWhitelistedAsync(Guid.Parse("22222222-2222-2222-2222-222222222222")));
    }
}
