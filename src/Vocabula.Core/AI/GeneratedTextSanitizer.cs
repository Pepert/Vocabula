namespace Vocabula.Core.AI;

/// <summary>
/// Strips C0 control characters (except newline/tab) from generated text.
/// The story model once returned U+00E5 (å) masked down to 0x05, which was
/// stored verbatim and rendered as an invisible character in the app;
/// a defensive sweep keeps that class of glitch out of the DB.
/// </summary>
public static class GeneratedTextSanitizer
{
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\r' or '\t' || c >= ' ')
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
