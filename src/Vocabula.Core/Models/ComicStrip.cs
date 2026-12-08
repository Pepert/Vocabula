namespace Vocabula.Core.Models;

/// <summary>
/// A comic-strip chapter: 4-6 panels rendered natively by the app. The
/// dialogue carries the learning content (same constraints as story text);
/// <c>scene</c> is a short setting label that may start with an emoji.
/// </summary>
public sealed record ComicStrip(
    string Title,
    IReadOnlyList<ComicPanel> Panels,
    IReadOnlyList<string> PotentiallyNewLanguage,
    string Summary,
    IReadOnlyList<NewWordDefinition> NewWords,
    IReadOnlyList<WordGloss> WordGlosses,
    StoryState StoryState);

public sealed record ComicPanel(string Scene, IReadOnlyList<ComicLine> Lines);

public sealed record ComicLine(string Speaker, string Text);
