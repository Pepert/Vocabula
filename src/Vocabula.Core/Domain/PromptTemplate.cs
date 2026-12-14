namespace Vocabula.Core.Domain;

/// <summary>
/// A versioned prompt template. Rows are append-only: tuning a prompt inserts
/// a new version and flips is_active, so any earlier version can be restored.
/// Standalone table - no relations to user/story data.
/// </summary>
public sealed class PromptTemplate
{
    public string Key { get; set; } = null!;
    public int Version { get; set; }
    public string Content { get; set; } = null!;
    public bool IsActive { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
