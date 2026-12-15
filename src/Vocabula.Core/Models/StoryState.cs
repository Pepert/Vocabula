namespace Vocabula.Core.Models;

/// <summary>
/// Continuity memory for an ongoing story: who the characters are, where
/// it takes place, what they wear, and what has happened so far. The
/// generator returns the updated state with every chapter and the app
/// persists it, so the next chapter reuses the same characters, setting
/// and clothes instead of inventing new ones (a dog never turns into a
/// bartender). <paramref name="Clothes"/> is optional so story states
/// written before the field existed still deserialize.
/// </summary>
public sealed record StoryState(string Characters, string Setting, string PlotSoFar, string? Clothes = null);
