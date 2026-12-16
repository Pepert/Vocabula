using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vocabula.Core.AI;

/// <summary>
/// Trims story_state.plotSoFar to the last few sentences before it is fed
/// back into the prompt. An ever-growing plot recap makes the model rehash
/// old events instead of advancing (a loop amplifier); the recent events
/// are what continuity actually needs. On any parse problem the original
/// JSON is returned untouched.
/// </summary>
public static class StoryStateTrimmer
{
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?¿¡])\s+", RegexOptions.Compiled);

    public static string? TrimPlotSoFar(string? storyStateJson, int keepSentences = 3)
    {
        if (string.IsNullOrWhiteSpace(storyStateJson))
        {
            return storyStateJson;
        }

        try
        {
            var node = JsonNode.Parse(storyStateJson) as JsonObject;
            var plot = node?["plotSoFar"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(plot))
            {
                return storyStateJson;
            }

            var sentences = SentenceEnd.Split(plot.Trim());
            if (sentences.Length <= keepSentences)
            {
                return storyStateJson;
            }

            node!["plotSoFar"] = string.Join(" ", sentences[^keepSentences..]);
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return storyStateJson;
        }
    }
}
