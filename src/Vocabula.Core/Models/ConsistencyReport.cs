namespace Vocabula.Core.Models;

/// <summary>Structured answer of the small-model consistency/quality check.</summary>
public sealed record ConsistencyReport(bool Ok, IReadOnlyList<string> Issues);
