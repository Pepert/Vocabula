namespace Vocabula.Core.Domain;

/// <summary>
/// Story genres the user can pick for their generated story. Stored as a
/// user-level preference (<see cref="AppUser.PreferredGenre"/>); null means
/// the default (comedy). Applied to every generated chapter from the moment
/// it is set.
/// </summary>
public static class StoryGenres
{
    public const string Default = "comedy";

    public static readonly string[] All = ["adventure", "horror", "comedy", "romance"];

    public static bool IsValid(string? genre) => genre != null && All.Contains(genre);

    /** The genre to generate with: the stored one, or the default. */
    public static string Normalize(string? genre) => IsValid(genre) ? genre! : Default;
}
