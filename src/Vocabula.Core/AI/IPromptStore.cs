namespace Vocabula.Core.AI;

/// <summary>
/// Serves prompt templates by key. Implementations cache (the DB-backed one
/// refreshes every 10 minutes) and fall back to the built-in defaults when a
/// key has no active row, so a missing/empty table never breaks generation.
/// </summary>
public interface IPromptStore
{
    Task<string> GetAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>Replaces {placeholder} slots in a template with request data.</summary>
public static class PromptFill
{
    public static string Fill(string template, IReadOnlyDictionary<string, string> values)
    {
        var result = template;
        foreach (var (name, value) in values)
        {
            result = result.Replace("{" + name + "}", value);
        }
        return result;
    }
}
