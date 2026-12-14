namespace Vocabula.Core.Domain;

/// <summary>
/// Tells whether an email is exempt from the daily chapter quota. The DB-backed
/// implementation caches the list for 10 minutes, so a SQL insert goes live
/// without a redeploy.
/// </summary>
public interface IWhitelistStore
{
    Task<bool> IsWhitelistedAsync(string? email, CancellationToken cancellationToken = default);
}
