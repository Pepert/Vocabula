using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Core.Domain;

namespace Vocabula.Infrastructure.Persistence;

/// <summary>
/// DB-backed whitelist of quota-exempt user ids. The whole set is cached in
/// memory with a sliding 10-minute expiration, so adding/removing a tester
/// via SQL goes live within 10 minutes without a redeploy.
/// </summary>
public sealed class WhitelistStore : IWhitelistStore
{
    private const string CacheKey = "whitelist:user-ids";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly IServiceProvider _services;
    private readonly IMemoryCache _cache;

    public WhitelistStore(IServiceProvider services, IMemoryCache cache)
    {
        _services = services;
        _cache = cache;
    }

    public async Task<bool> IsWhitelistedAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var set = await GetSetAsync(cancellationToken);
        return set.Contains(userId);
    }

    private async Task<HashSet<Guid>> GetSetAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CacheKey, out HashSet<Guid>? cached) && cached != null)
        {
            return cached;
        }

        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var ids = await db.WhitelistedUsers
            .AsNoTracking()
            .Select(u => u.UserId)
            .ToListAsync(cancellationToken);

        var set = new HashSet<Guid>(ids);
        _cache.Set(CacheKey, set, new MemoryCacheEntryOptions { SlidingExpiration = CacheTtl });
        return set;
    }
}
