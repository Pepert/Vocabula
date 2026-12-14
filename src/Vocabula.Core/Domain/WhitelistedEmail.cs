namespace Vocabula.Core.Domain;

/// <summary>
/// An email exempt from the daily chapter quota (testers, your own account).
/// Standalone table, managed directly in the DB - no relations.
/// </summary>
public sealed class WhitelistedEmail
{
    public string Email { get; set; } = null!;
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
