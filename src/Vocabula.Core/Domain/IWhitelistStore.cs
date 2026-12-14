namespace Vocabula.Core.Domain;

/// <summary>
/// Tells whether a user id is exempt from the daily chapter quota. The DB-backed
/// implementation caches the set for 10 minutes, so a SQL insert goes live
/// without a redeploy.
/// </summary>
public interface IWhitelistStore
{
    Task<bool> IsWhitelistedAsync(Guid userId, CancellationToken cancellationToken = default);
}
