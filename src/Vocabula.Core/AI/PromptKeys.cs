namespace Vocabula.Core.AI;

/// <summary>
/// Well-known keys in the prompt_templates table. Code always reads prompts
/// through these keys via <see cref="IPromptStore"/>; the prose lives in the
/// DB (versioned, one active row per key) with {placeholder} slots that
/// <see cref="PromptFill"/> fills with request data.
/// </summary>
public static class PromptKeys
{
    public const string StorySystem = "story.system";
    public const string StoryConstraints = "story.constraints";
    public const string StoryUser = "story.user";
    public const string StorySchema = "story.schema";
    public const string StoryMalformedFeedback = "story.malformedFeedback";
    public const string StoryRewriteFeedback = "story.rewriteFeedback";

    public const string ComicConstraints = "comic.constraints";
    public const string ComicUser = "comic.user";
    public const string ComicSchema = "comic.schema";

    public const string ExtractUser = "extract.user";
    public const string ExtractSchema = "extract.schema";
}
