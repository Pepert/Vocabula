namespace Vocabula.Core.Domain;

/// <summary>
/// Chapter formats the user can pick per learning language: a text story
/// or a comic strip (panel script rendered by the app). Stored on the
/// learning profile; null means the default (story).
/// </summary>
public static class StoryFormats
{
    public const string Default = "story";

    public static readonly string[] All = ["story", "comic"];

    public static bool IsValid(string? format) => format != null && All.Contains(format);

    /** The format to generate with: the stored one, or the default. */
    public static string Normalize(string? format) => IsValid(format) ? format! : Default;
}
