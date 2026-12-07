namespace Vocabula.Core.Domain;

public sealed class VocabularyItem
{
    public Guid Id { get; set; }
    public Guid LearningProfileId { get; set; }
    /// <summary>The chapter whose upload batch extracted this word, assigned
    /// when that batch's chapter is generated (null until then). Drives the
    /// per-chapter sections of the vocabulary review page.</summary>
    public Guid? ChapterId { get; set; }
    public string Term { get; set; } = null!;
    public string NormalizedTerm { get; set; } = null!;
    public string? Translation { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public int TimesUsed { get; set; }

    private LearningProfile _learningProfile = null!;
    public LearningProfile LearningProfile
    {
        get => _learningProfile;
        set => _learningProfile = value;
    }
}
