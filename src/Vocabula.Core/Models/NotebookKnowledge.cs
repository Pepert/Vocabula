namespace Vocabula.Core.Models;

public sealed record NotebookKnowledge(
    string TargetLanguage,
    string SourceSummary,
    IReadOnlyList<VocabularyEntry> Vocabulary,
    IReadOnlyList<GrammarPoint> GrammarPoints,
    IReadOnlyList<string> UncertainItems,
    /// <summary>Tenses/moods visibly studied on the extracted pages, so
    /// generation can stay within what the learner has seen.</summary>
    IReadOnlyList<string>? TenseInventory = null);
