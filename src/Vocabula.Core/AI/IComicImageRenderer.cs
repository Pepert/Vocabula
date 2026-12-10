using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public interface IComicImageRenderer
{
    /// <summary>
    /// Draws a comic chapter's panels as real images, one image per panel,
    /// returned in reading order as image bytes.
    /// </summary>
    Task<IReadOnlyList<byte[]>> RenderPanelsAsync(
        ComicStrip comic,
        string targetLanguage,
        string? genre,
        CancellationToken cancellationToken = default);
}
