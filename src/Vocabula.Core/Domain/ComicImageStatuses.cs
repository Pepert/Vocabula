namespace Vocabula.Core.Domain;

/// <summary>
/// Rendering state of a comic chapter's strip image, stored on the chapter:
/// pending while the image is being drawn, ready once the PNG is stored,
/// failed when rendering gave up (the client may retry).
/// </summary>
public static class ComicImageStatuses
{
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Failed = "failed";
}
