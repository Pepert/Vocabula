using Vocabula.Core.AI;

namespace Vocabula.Core.Tests;

public sealed class StoryWordCheckerTests
{
    [Fact]
    public void FindNewWords_IgnoresCasePunctuationDuplicatesAndFunctionWords()
    {
        var newWords = StoryWordChecker.FindNewWords(
            "— HEJ! hej, jag är TRÖTT... den katten! KATTEN sover.",
            ["hej"],
            "sv");

        // "jag", "är" and "den" are function words; "hej" is allowed and
        // repeated; only the content words outside the list are reported.
        Assert.Equal(["trött", "katten", "sover"], newWords);
    }

    [Fact]
    public void FindNewWords_AllowsEveryWordOfMultiWordTerms()
    {
        var newWords = StoryWordChecker.FindNewWords(
            "Jag är trött idag.",
            ["Jag är trött"],
            "sv");

        Assert.Equal(["idag"], newWords);
    }

    [Fact]
    public void FindNewWords_EmptyStory_Throws()
    {
        Assert.Throws<ArgumentException>(() => StoryWordChecker.FindNewWords("   ", ["hej"], "sv"));
        Assert.Throws<ArgumentNullException>(() => StoryWordChecker.FindNewWords("hej", null!, "sv"));
        Assert.Throws<ArgumentException>(() => StoryWordChecker.FindNewWords("hej", ["hej"], ""));
    }

    [Fact]
    public void FindNewWords_HandlesSwedishCharacters()
    {
        var newWords = StoryWordChecker.FindNewWords(
            "ÅÄÖ! Fikar du? Glad midsommar.",
            ["fika", "glad"],
            "sv");

        Assert.Equal(["åäö", "fikar", "midsommar"], newWords);
    }

    [Fact]
    public void FunctionWordsArePerLanguage()
    {
        // The Swedish articles do not silently excuse the same words in
        // an English or French chapter, and vice versa.
        Assert.True(StoryWordChecker.IsFunctionWord("och", "sv"));
        Assert.False(StoryWordChecker.IsFunctionWord("och", "en"));
        Assert.True(StoryWordChecker.IsFunctionWord("the", "en"));
        Assert.True(StoryWordChecker.IsFunctionWord("est", "fr"));
        Assert.True(StoryWordChecker.IsFunctionWord("pero", "es"));
        Assert.True(StoryWordChecker.IsFunctionWord("è", "it"));
        Assert.False(StoryWordChecker.IsFunctionWord("è", "sv"));

        var englishNewWords = StoryWordChecker.FindNewWords("The cat and the dog.", ["cat"], "en");
        Assert.Equal(["dog"], englishNewWords);

        var italianNewWords = StoryWordChecker.FindNewWords("Il gatto è nero.", ["gatto"], "it");
        Assert.Equal(["nero"], italianNewWords);
    }

    [Fact]
    public void UnknownLanguageHasNoFunctionWords()
    {
        // A language without a curated list reports every unknown word,
        // which errs on the side of the new-word cap.
        var newWords = StoryWordChecker.FindNewWords("ja tytto tenemme", [], "fi");
        Assert.Equal(["ja", "tytto", "tenemme"], newWords);
    }

    [Fact]
    public void FindNewWords_TreatsElidedFormsAsSingleTokens()
    {
        // "J'ai" must not burn the cap on the fragment "j"; "l'homme" is
        // allowed when both the clitic "l" and the noun "homme" are known.
        var newWords = StoryWordChecker.FindNewWords(
            "J'ai mangé. L'homme est gentil.",
            ["homme"],
            "fr");

        Assert.Equal(["gentil"], newWords);
    }

    [Fact]
    public void IsFunctionWord_HandlesElision()
    {
        Assert.True(StoryWordChecker.IsFunctionWord("j'ai", "fr"));
        Assert.True(StoryWordChecker.IsFunctionWord("qu'il", "fr"));
        // "homme" is a content word: the elided form is not a function word.
        Assert.False(StoryWordChecker.IsFunctionWord("l'homme", "fr"));
        Assert.False(StoryWordChecker.IsFunctionWord("dell'amica", "it"));
    }

    [Fact]
    public void IsPatternTerm_FlagsLongNotebookPhrases()
    {
        Assert.False(StoryWordChecker.IsPatternTerm("Vad heter du?"));
        Assert.False(StoryWordChecker.IsPatternTerm("I speak English"));
        Assert.True(StoryWordChecker.IsPatternTerm("I can speak French fluently and a bit of Spanish."));
    }

    [Fact]
    public void FindNewWords_ExpandedInflectionsAreFunctionWords()
    {
        // Common verb forms that used to burn the new-word cap in fr/es/it.
        Assert.Empty(StoryWordChecker.FindNewWords(
            "Il vient et il dit bonjour. Elle écoute et elle voit.",
            [],
            "fr"));
        Assert.Empty(StoryWordChecker.FindNewWords(
            "Ella dice que viene, ve mucho y sabe.",
            [],
            "es"));
        Assert.Empty(StoryWordChecker.FindNewWords(
            "Lui vede e viene. C'è.",
            [],
            "it"));
    }
}
