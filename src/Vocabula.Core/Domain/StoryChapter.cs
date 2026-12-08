namespace Vocabula.Core.Domain;

public sealed class StoryChapter
{
    public Guid Id { get; set; }
    public Guid StoryId { get; set; }
    public int ChapterNumber { get; set; }
    public string? Title { get; set; }
    public string Content { get; set; } = null!;
    /// <summary>Serialized <see cref="Models.ComicStrip"/> for comic chapters
    /// (null for story chapters). Content holds the dialogue transcript.</summary>
    public string? Comic { get; set; }
    /// <summary>Rendered comic-strip panels for comic chapters, generated
    /// on demand as a JSON array of base64-encoded PNGs in reading order
    /// (null until <see cref="ComicImageStatus"/> is ready).</summary>
    public string? ComicImage { get; set; }
    /// <summary>Comic image rendering state: pending / ready / failed
    /// (null for story chapters or when rendering was never requested).</summary>
    public string? ComicImageStatus { get; set; }
    public string? ResultingSummary { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    private Story _story = null!;
    public Story Story
    {
        get => _story;
        set => _story = value;
    }

    private readonly List<ChapterNewWord> _newWords = [];
    public IReadOnlyCollection<ChapterNewWord> NewWords => _newWords;
}
