using System.Text;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Builds the single prompt that turns a whole chapter into ONE tall webtoon
/// page image. Shared by every <see cref="IComicImageRenderer"/> so an A/B
/// between providers compares the exact same prompt.
/// The image model ignores a JSON panel script and fills panels with genre
/// clichés, so panels are rendered as plain numbered prose lines plus a hard
/// rule. The JSON schema stays in DefaultPrompts for text/comic script
/// generation only.
/// </summary>
internal static class ComicPagePrompt
{
    public static string Build(ComicStrip comic, string targetLanguage, string? genre)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Draw a {GenreStyle(genre)} webtoon page in {targetLanguage} with EXACTLY {comic.Panels.Count} panels, stacked vertically in order.");
        sb.AppendLine();
        sb.AppendLine($"Characters: {comic.StoryState.Characters}. Setting: {comic.StoryState.Setting}.");
        if (!string.IsNullOrWhiteSpace(comic.StoryState.Appearance))
        {
            sb.AppendLine($"Appearance: {comic.StoryState.Appearance}.");
        }
        if (!string.IsNullOrWhiteSpace(comic.StoryState.Clothes))
        {
            sb.AppendLine($"Clothes: {comic.StoryState.Clothes}.");
        }
        sb.AppendLine();
        for (var i = 0; i < comic.Panels.Count; i++)
        {
            var panel = comic.Panels[i];
            sb.Append($"Panel {i + 1}: {panel.Scene}.");
            foreach (var line in panel.Lines)
            {
                sb.Append($" {line.Speaker}: \"{line.Text}\".");
            }
            sb.AppendLine();
        }
        sb.AppendLine();
        sb.Append($"Draw ONLY these {comic.Panels.Count} panels in order. ");
        sb.Append($"Letter EXACTLY the quoted lines word for word in {targetLanguage}. ");
        sb.Append("Each quoted line is spoken ONLY by its named speaker, with the speech bubble attached to that character - no other character in the panel speaks. ");
        sb.Append("Every person named in a panel's scene must appear in that panel, drawn exactly once. ");
        sb.Append("Characters, Appearance and Clothes are EXACT: never change hairstyle, hair length or color, facial features, or outfit. ");
        sb.Append("Draw every character IDENTICALLY in every panel: same hair, same face, same outfit, same build - a character's appearance never changes from panel to panel, and every panel shows only the characters named in that panel's scene. ");
        sb.Append("Reading order: in EVERY panel, place the speakers left to right in the SAME order as their quoted lines (the first line's speaker leftmost), and attach each speech bubble to its own speaker - a reply never sits left of the line it answers, so the dialogue is always read in the written order. ");
        sb.Append("Environment universe: every panel's background belongs to the SAME world as the Setting above (a castle means stone corridors and castle rooms, never modern buildings); a door in one panel may lead to another room of that SAME world. ");
        sb.Append("Do not add scenes, panels, or dialogue.");
        return sb.ToString();
    }

    // One classic, internally-consistent style per genre, pinned hard:
    // without it the model drifts (rounder faces, changing hair) page to
    // page. Comedy leans chibi on purpose - it is the gag style.
    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "shonen adventure manga: dynamic action poses, vibrant colors, bold black ink outlines, heroic proportions, detailed backgrounds, same style in every panel",
        "horror"    => "seinen horror manga: sharp angular faces, heavy dramatic shadows, desaturated dark palette, detailed ink crosshatching, same style in every panel",
        "romance"   => "shoujo manga: large expressive sparkling eyes, soft screentone shading, delicate clean linework, warm pastel colors, same style in every panel",
        _           => "classic gag comedy manga: bright cheerful colors, big expressive faces, slightly exaggerated chibi-leaning proportions, bold black ink outlines, same style in every panel"
    };
}
