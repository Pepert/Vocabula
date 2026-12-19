namespace Vocabula.Api.Authorization;

/// <summary>
/// Quality gate for chapters generated from the vocabulary and grammar
/// already stored on the learner's profile ("create from my vocabulary"),
/// as opposed to chapters written from freshly extracted notebook pages.
/// Below the threshold a chapter would be too thin to stay coherent within
/// the new-word cap, so the API refuses instead of billing a bad generation.
/// The gate is enforced server-side: the client-side button state is only
/// a convenience.
/// </summary>
public static class ChapterFromVocabularyPolicy
{
    /// <summary>Query value selecting the classic flow: generate from the
    /// notebook knowledge extracted from the pages just uploaded.</summary>
    public const string SourceNotebook = "notebook";

    /// <summary>Query value selecting the stored-knowledge flow: generate
    /// from the profile's stored vocabulary and grammar only.</summary>
    public const string SourceVocabulary = "vocabulary";

    public const int MinVocabularyItems = 20;
    public const int MinGrammarPoints = 3;

    public static bool IsEligible(int vocabularyCount, int grammarCount) =>
        vocabularyCount >= MinVocabularyItems && grammarCount >= MinGrammarPoints;
}
