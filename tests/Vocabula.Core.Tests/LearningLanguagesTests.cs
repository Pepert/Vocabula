using Vocabula.Core.Languages;

namespace Vocabula.Core.Tests;

public sealed class LearningLanguagesTests
{
    [Fact]
    public void All_ContainsTheSupportedCodes()
    {
        var codes = LearningLanguages.All.Select(language => language.Code).ToList();

        Assert.Equal(["en", "fr", "es", "sv", "it"], codes);
    }

    [Fact]
    public void EnglishNameOf_ResolvesKnownCodesAndRejectsUnknown()
    {
        Assert.Equal("Italian", LearningLanguages.EnglishNameOf("it"));
        Assert.Equal("Swedish", LearningLanguages.EnglishNameOf("sv"));
        Assert.Null(LearningLanguages.EnglishNameOf("de"));
        Assert.Null(LearningLanguages.EnglishNameOf(null));
        Assert.Null(LearningLanguages.EnglishNameOf(""));
    }
}
