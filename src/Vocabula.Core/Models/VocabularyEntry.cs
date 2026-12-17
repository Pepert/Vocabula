namespace Vocabula.Core.Models;

public sealed record VocabularyEntry(
    string Term,
    string BaseForm,
    string Meaning,
    string PartOfSpeech,
    string Evidence,
    /// <summary>"word" for a single content word, "pattern" for a
    /// sentence/phrase to imitate. Null = unclassified (older extractions).</summary>
    string? EntryKind = null,
    /// <summary>Noun gender for gendered languages (fr/es/it): "m", "f".</summary>
    string? Gender = null,
    /// <summary>Tense/mood of a verb form (e.g. "passé composé, 1sg").</summary>
    string? Tense = null);
