using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Vocabula.Core.AI;
using Vocabula.Core.Domain;

namespace Vocabula.Infrastructure.Persistence;

/// <summary>
/// DB-backed prompt store. The active row per key is cached in memory with a
/// sliding 10-minute expiration, so the request path never queries per call
/// and a SQL edit goes live within 10 minutes without a redeploy. If a key has
/// no active row (table empty / migration not applied yet), the built-in
/// <see cref="DefaultPrompts"/> are served and lazily seeded as version 1 so
/// they become visible and editable in the DB.
/// </summary>
public sealed class PromptStore : IPromptStore
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly IServiceProvider _services;
    private readonly IMemoryCache _cache;

    public PromptStore(IServiceProvider services, IMemoryCache cache)
    {
        _services = services;
        _cache = cache;
    }

    public async Task<string> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var cacheKey = "prompt:" + key;
        if (_cache.TryGetValue(cacheKey, out string? cached) && cached != null)
        {
            return cached;
        }

        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
        var row = await db.PromptTemplates
            .AsNoTracking()
            .Where(p => p.Key == key && p.IsActive)
            .OrderByDescending(p => p.Version)
            .FirstOrDefaultAsync(cancellationToken);

        if (row == null)
        {
            // Fallback to the built-in default and seed it as version 1 so the
            // prompt is visible/editable in the DB from then on.
            var fallback = DefaultPrompts.Get(key);
            _ = TrySeedAsync(key, fallback);
            return Cache(cacheKey, fallback);
        }

        return Cache(cacheKey, row.Content);
    }

    private string Cache(string cacheKey, string content) =>
        _cache.Set(cacheKey, content, new MemoryCacheEntryOptions
        {
            SlidingExpiration = CacheTtl
        });

    private async Task TrySeedAsync(string key, string content)
    {
        try
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<VocabulaDbContext>();
            var exists = await db.PromptTemplates.AnyAsync(p => p.Key == key);
            if (!exists)
            {
                db.PromptTemplates.Add(new PromptTemplate
                {
                    Key = key,
                    Version = 1,
                    Content = content,
                    IsActive = true,
                    Note = "seeded from built-in default",
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
        }
        catch
        {
            // Seeding is best-effort; the in-memory fallback already served the prompt.
        }
    }
}
