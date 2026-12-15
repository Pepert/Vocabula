using Vocabula.Core.AI;

namespace Vocabula.Core.Tests;

public sealed class GeneratedTextSanitizerTests
{
    [Fact]
    public void Sanitize_StripsControlCharsButKeepsNewlinesTabsAndAccents()
    {
        // The model once returned å (U+00E5) masked down to 0x05; the
        // control byte must not reach the DB, real accents must survive.
        Assert.Equal("Varifrn stersund!", GeneratedTextSanitizer.Sanitize("Varifr\x05n \x05stersund!"));
        Assert.Equal("rad\na\rb\t", GeneratedTextSanitizer.Sanitize("rad\na\rb\t\x05"));
        Assert.Equal("å ä ö", GeneratedTextSanitizer.Sanitize("å ä ö"));
        Assert.Equal("", GeneratedTextSanitizer.Sanitize(null));
        Assert.Equal("", GeneratedTextSanitizer.Sanitize(""));
    }
}
