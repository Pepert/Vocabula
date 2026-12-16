using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public interface IStoryGenerator
{
    Task<GeneratedStory> GenerateAsync(
        NotebookKnowledge knowledge,
        string targetLanguageCode,
        string? previousStorySummary = null,
        IReadOnlyList<string>? acquiredVocabulary = null,
        IReadOnlyList<string>? acquiredGrammar = null,
        string? definitionLanguageName = null,
        string? previousStoryState = null,
        string? genre = null,
        int? chapterNumber = null,
        string? previousChapterContent = null,
        CancellationToken cancellationToken = default);

    /// <summary>Generates a comic-strip chapter (panel script) with the same
    /// vocabulary constraints, continuity state and genre as a story chapter.</summary>
    Task<ComicStrip> GenerateComicAsync(
        NotebookKnowledge knowledge,
        string targetLanguageCode,
        string? previousStorySummary = null,
        IReadOnlyList<string>? acquiredVocabulary = null,
        IReadOnlyList<string>? acquiredGrammar = null,
        string? definitionLanguageName = null,
        string? previousStoryState = null,
        string? genre = null,
        int? chapterNumber = null,
        string? previousChapterContent = null,
        CancellationToken cancellationToken = default);
}
