using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public interface IComicImageRenderer
{
    /// <summary>
    /// Draws a comic chapter's panels as real images using Mistral's
    /// image_generation tool (agents + conversations API), one image per
    /// panel, returned in reading order as PNG bytes.
    /// </summary>
    Task<IReadOnlyList<byte[]>> RenderPanelsAsync(
        ComicStrip comic,
        string targetLanguage,
        string? genre,
        CancellationToken cancellationToken = default);
}
