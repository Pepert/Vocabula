using Vocabula.Core.AI;

namespace Vocabula.Core.Tests;

public sealed class StoryStateTrimmerTests
{
    [Fact]
    public void TrimPlotSoFar_LongPlot_KeepsLastThreeSentences()
    {
        var json = """{"characters":"Ana","setting":"Madrid","plotSoFar":"One. Two. Three. Four. Five.","clothes":"x","appearance":"y"}""";
        var trimmed = StoryStateTrimmer.TrimPlotSoFar(json);
        Assert.Contains("Three. Four. Five.", trimmed);
        Assert.DoesNotContain("One.", trimmed);
        Assert.Contains("Ana", trimmed); // other fields untouched
    }

    [Fact]
    public void TrimPlotSoFar_ShortPlotOrInvalidJson_ReturnsOriginal()
    {
        var shortJson = """{"plotSoFar":"Only one event."}""";
        Assert.Equal(shortJson, StoryStateTrimmer.TrimPlotSoFar(shortJson));
        Assert.Null(StoryStateTrimmer.TrimPlotSoFar(null));
        Assert.Equal("not json", StoryStateTrimmer.TrimPlotSoFar("not json"));
    }
}
