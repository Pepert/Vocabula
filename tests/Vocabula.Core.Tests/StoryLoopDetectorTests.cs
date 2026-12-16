using Vocabula.Core.AI;

namespace Vocabula.Core.Tests;

public sealed class StoryLoopDetectorTests
{
    [Fact]
    public void IsLoop_SameLinesRepeated_ReturnsTrue()
    {
        var previous = "Dame el chorizo, por favor.\nMiau.\n¿Por qué no me lo das?\n¡Cuidado, chica!";
        var current = "Dame el chorizo, por favor.\nMiau.\n¿Por qué no me lo das?\nLa chica es valiente.";
        Assert.True(StoryLoopDetector.IsLoop(previous, current));
    }

    [Fact]
    public void IsLoop_GenuinelyNewChapter_ReturnsFalse()
    {
        var previous = "Dame el chorizo, por favor.\nMiau.\n¿Por qué no me lo das?";
        var current = "Hoy es sábado.\nVamos al parque.\n¿Vienes conmigo?\n¡Qué bien!";
        Assert.False(StoryLoopDetector.IsLoop(previous, current));
    }

    [Fact]
    public void IsLoop_NoPreviousContent_ReturnsFalse()
    {
        Assert.False(StoryLoopDetector.IsLoop(null, "Hej! Hur är läget? Idag är det sol."));
        Assert.False(StoryLoopDetector.IsLoop("", "Hej! Hur är läget? Idag är det sol."));
        Assert.False(StoryLoopDetector.IsLoop("Något helt annat.", ""));
    }
}
