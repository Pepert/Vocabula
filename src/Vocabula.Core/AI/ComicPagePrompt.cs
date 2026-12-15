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
        sb.Append("Do not add scenes, panels, or dialogue.");
        return sb.ToString();
    }

    // The style line pins the look hard: without an explicit proportion
    // rule the model drifts to chibi/round faces after a few pages.
    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure manga: dynamic action poses, vibrant colors, bold black ink outlines, consistent adult manga proportions (never chibi or deformed), same style in every panel",
        "horror"    => "horror manga: dark moody palette, dramatic shadows, bold black ink outlines, consistent adult manga proportions (never chibi or deformed), same style in every panel",
        "romance"   => "romance manga: soft warm pastel palette, tender mood, clean ink lines, consistent adult manga proportions (never chibi or deformed), same style in every panel",
        _           => "comedy manga: bright cheerful colors, expressive but adult manga proportions (never chibi or deformed), bold black ink outlines, same style in every panel"
    };
}
