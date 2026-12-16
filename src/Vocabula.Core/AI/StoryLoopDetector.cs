using System.Text.RegularExpressions;

namespace Vocabula.Core.AI;

/// <summary>
/// Detects a chapter that repeats the previous one. LLMs happily restate
/// the same conflict or ending chapter after chapter; the reliable signal is
/// verbatim line overlap (same dialogue lines, same scenes), which the model
/// copies far more often than it invents new wording. Checked in code because
/// the model cannot judge its own repetition.
/// </summary>
public static class StoryLoopDetector
{
    /// <summary>Share of the new chapter's lines that already appeared in
    /// the previous chapter. Above this, the chapter counts as a loop.</summary>
    private const double OverlapThreshold = 0.3;

    private static readonly Regex LineSplit = new(@"[\n\r]+|(?<=[.!?¿¡])\s+", RegexOptions.Compiled);
    private static readonly Regex Normalize = new(@"[^\p{L}\p{N} ]+", RegexOptions.Compiled);

    public static bool IsLoop(string? previousContent, string newContent)
    {
        if (string.IsNullOrWhiteSpace(previousContent) || string.IsNullOrWhiteSpace(newContent))
        {
            return false;
        }

        var previous = Lines(previousContent);
        if (previous.Count == 0)
        {
            return false;
        }

        var current = Lines(newContent);
        if (current.Count == 0)
        {
            return false;
        }

        var repeated = current.Count(line => previous.Contains(line));
        return (double)repeated / current.Count >= OverlapThreshold;
    }

    private static HashSet<string> Lines(string content) =>
        LineSplit.Split(content)
            .Select(line => Normalize.Replace(line, " ").Trim().ToLowerInvariant())
            .Where(line => line.Length >= 3)
            .ToHashSet();
}
