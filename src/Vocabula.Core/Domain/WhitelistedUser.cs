namespace Vocabula.Core.Domain;

/// <summary>
/// A user (Cognito subject / app_users.external_subject) exempt from the daily
/// chapter quota - testers, your own account. Keyed by the anonymous user id,
/// not by email, so no PII is stored. Standalone table, managed in the DB.
/// </summary>
public sealed class WhitelistedUser
{
    public Guid UserId { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
