using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

/// <summary>Pins the quality rules that keep comics coherent panel-to-panel:
/// identical character appearance, plot follow-up, no shrug endings,
/// correct diacritics, and no cross-language extraction leaks.</summary>
public sealed class ComicQualityPromptTests
{
    [Fact]
    public void ComicConstraints_RequireFollowUpAndPlotMovingEnding()
    {
        var constraints = DefaultPrompts.Get(PromptKeys.ComicConstraints);

        Assert.Contains("ENDING AND FOLLOW-UP", constraints);
        Assert.Contains("never on a shrug", constraints);
        // General rule, not a specific phrase ban.
        Assert.DoesNotContain("mystère", constraints);
        Assert.DoesNotContain("mystery", constraints);
    }

    [Fact]
    public void StoryConstraints_RequireFullDiacritics()
    {
        Assert.Contains("SPELLING", DefaultPrompts.Get(PromptKeys.StoryConstraints));
        Assert.Contains("never drop an accent", DefaultPrompts.Get(PromptKeys.StoryConstraints));
        Assert.Contains("never drop an accent", DefaultPrompts.Get(PromptKeys.ComicConstraints));
    }

    [Fact]
    public void BeatDefaults_FollowUpOnPreviousCliffhanger()
    {
        foreach (var genre in new[] { "adventure", "comedy", "horror", "romance" })
        {
            var sheet = DefaultPrompts.Get(PromptKeys.Beats(genre));
            var defaultLine = sheet.Split('\n').Single(l => l.TrimStart().StartsWith("default:", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("FOLLOW UP", defaultLine);
            Assert.Contains("never repeat the previous closing line", defaultLine);
        }
    }

    [Fact]
    public void ConsistencyCheck_FlagsUnfollowedActionsShrugEndingsAndMissingDiacritics()
    {
        var check = DefaultPrompts.Get(PromptKeys.ConsistencyCheck);

        Assert.Contains("never followed up", check);
        Assert.Contains("shrugs or repeats a cliché", check);
        Assert.Contains("missing diacritics", check);
    }

    [Fact]
    public void ExtractPrompt_ForbidsMixingLanguages()
    {
        Assert.Contains("never mix languages", DefaultPrompts.Get(PromptKeys.ExtractUser));
    }
}
