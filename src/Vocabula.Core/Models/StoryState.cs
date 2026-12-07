namespace Vocabula.Core.Models;

/// <summary>
/// Continuity memory for an ongoing story: who the characters are, where
/// it takes place, and what has happened so far. The generator returns the
/// updated state with every chapter and the app persists it, so the next
/// chapter reuses the same characters and setting instead of inventing
/// new ones (a dog never turns into a bartender).
/// </summary>
public sealed record StoryState(string Characters, string Setting, string PlotSoFar);
