using System.Text.Json;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Builds the single structured prompt that turns a whole chapter into ONE
/// tall webtoon page image. Shared by every <see cref="IComicImageRenderer"/>
/// so an A/B between providers compares the exact same prompt.
/// </summary>
internal static class ComicPagePrompt
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Build(ComicStrip comic, string targetLanguage, string? genre)
    {
        // The whole chapter goes into one prompt, structured like the manual
        // console test: layout/style/language/characters/panels. The dialogue
        // is lettered into the bubbles by the model, exactly as written.
        return JsonSerializer.Serialize(new
        {
            layout = "webtoon",
            style = GenreStyle(genre),
            language = targetLanguage,
            characters = $"{comic.StoryState.Characters}. Setting: {comic.StoryState.Setting}.",
            panels = comic.Panels.Select(panel => new
            {
                scene = panel.Scene,
                dialogue = panel.Lines.Select(line => new { speaker = line.Speaker, text = line.Text }).ToList()
            }).ToList()
        }, JsonOptions);
    }

    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure manga: dynamic action poses, vibrant colors, bold black ink outlines",
        "horror"    => "horror manga: dark moody palette, dramatic shadows, bold black ink outlines",
        "romance"   => "romance manga: soft warm pastel palette, tender mood, clean ink lines",
        _           => "comedy manga: bright cheerful colors, exaggerated expressions, bold black ink outlines"
    };
}
