namespace Vocabula.Core.Models;

/// <summary>
/// A comic-strip chapter: 4-6 panels whose dialogue carries the learning
/// content (same constraints as story text). The strip is drawn as a real
/// image server-side from this script; <c>scene</c> is a one-sentence
/// narration in the learned language, shown as a caption between panels.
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
