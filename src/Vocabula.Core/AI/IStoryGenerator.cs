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
        CancellationToken cancellationToken = default);
}
