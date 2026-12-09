using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Turns a <see cref="ComicStrip"/> into real comic-panel images. Each panel
/// is drawn by Mistral's image_generation tool, invoked directly on the
/// conversations API (model + tools; agent creation is not enabled on every
/// organization, but the tool works without an agent). Panels are generated
/// concurrently, so a strip costs roughly one panel's latency, not the sum of
/// all panels. The app lays the panels out as a grid, comic-strip style.
/// </summary>
public sealed partial class ComicImageRenderer : IComicImageRenderer
{
    // Image generation is far slower than chat; one attempt per panel plus
    // a single retry on transient errors keeps a stuck panel from hanging
    // the whole strip for minutes.
    private const int MaxAttempts = 2;

    private readonly HttpClient _httpClient;
    // Signed image URLs are public: download them without the API key.
    private readonly HttpClient _publicHttpClient;
    private readonly string _imageModel;
    private readonly ILogger _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public ComicImageRenderer(
        HttpClient httpClient,
        string apiKey,
        string imageModel,
        ILogger<ComicImageRenderer>? logger = null,
        HttpClient? publicHttpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageModel);

        _httpClient = httpClient;
        _publicHttpClient = publicHttpClient ?? new HttpClient();
        _imageModel = imageModel;
        _logger = logger ?? NullLogger<ComicImageRenderer>.Instance;
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<IReadOnlyList<byte[]>> RenderPanelsAsync(
        ComicStrip comic,
        string targetLanguage,
        string? genre,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comic);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        if (comic.Panels.Count == 0)
        {
            throw new ArgumentException("The comic has no panels to draw.", nameof(comic));
        }

        var style = GenreStyle(genre);

        // One reference image first: every panel is drawn with it as an
        // image input, so the art style and the characters stay consistent
        // across the whole strip (panels drawn independently drift).
        var reference = await GenerateReferenceImageAsync(comic.StoryState.Characters, style, cancellationToken);
        var referenceDataUrl = $"data:{SniffMime(reference)};base64,{Convert.ToBase64String(reference)}";

        // Task.WhenAll preserves the input order, so panels come back in
        // reading order.
        return await Task.WhenAll(comic.Panels.Select((panel, index) =>
            GeneratePanelAsync(panel, index, comic.Panels.Count, targetLanguage, style, referenceDataUrl, cancellationToken)));
    }

    private async Task<byte[]> GenerateReferenceImageAsync(
        string? characters,
        string style,
        CancellationToken cancellationToken)
    {
        var prompt =
            "Generate ONE comic art style reference image. "
            + $"Style: {style}; bold black ink outlines, flat clean colors. "
            + "Draw the story's characters ("
            + (string.IsNullOrWhiteSpace(characters) ? "the main characters" : characters)
            + ") full-body in neutral poses on a plain white background. "
            + "NO text, NO speech bubbles, NO panel borders - just the characters. "
            + "Later panels are drawn with this image as reference and must copy its exact art style and these exact characters.";

        var request = new
        {
            model = _imageModel,
            inputs = prompt,
            tools = new[] { new { type = "image_generation" } },
            store = false,
            stream = false
        };

        var body = await SendWithRetryAsync("v1/conversations", request, cancellationToken);
        var image = await DownloadGeneratedImageAsync(body, "style reference", cancellationToken);
        _logger.LogInformation("Comic style reference drawn ({Bytes} bytes)", image.Length);
        return image;
    }

    private async Task<byte[]> GeneratePanelAsync(
        ComicPanel panel,
        int index,
        int total,
        string targetLanguage,
        string style,
        string referenceDataUrl,
        CancellationToken cancellationToken)
    {
        // The image_generation tool runs directly on a conversation with a
        // model and tools - no agent needed (agent creation is not available
        // on every organization). The reference image rides along as an
        // image_url input so every panel matches the same style/characters.
        var request = new
        {
            model = _imageModel,
            inputs = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            text = BuildPanelPrompt(panel, index, total, targetLanguage, style)
                                + " Match the attached reference image's art style and characters EXACTLY."
                        },
                        new { type = "image_url", image_url = new { url = referenceDataUrl } }
                    }
                }
            },
            tools = new[] { new { type = "image_generation" } },
            store = false,
            stream = false
        };

        var body = await SendWithRetryAsync("v1/conversations", request, cancellationToken);
        var imageBytes = await DownloadGeneratedImageAsync(body, $"panel {index + 1}/{total}", cancellationToken);

        _logger.LogInformation(
            "Comic panel {Index}/{Total} drawn ({Bytes} bytes)",
            index + 1, total, imageBytes.Length);
        return imageBytes;
    }

    private async Task<byte[]> DownloadGeneratedImageAsync(string conversationJson, string what, CancellationToken cancellationToken)
    {
        var (fileId, url) = ExtractImageReference(conversationJson);

        if (fileId != null)
        {
            return await DownloadAsync($"v1/files/{fileId}/content", cancellationToken);
        }

        if (url != null)
        {
            return await DownloadUrlAsync(url, cancellationToken);
        }

        throw new InvalidOperationException($"Mistral's image generation returned no image for the {what}.");
    }

    private static string SniffMime(byte[] image) =>
        image.Length > 1 && image[0] == 0x89 ? "image/png" : "image/jpeg";

    private static string BuildPanelPrompt(
        ComicPanel panel,
        int index,
        int total,
        string targetLanguage,
        string style)
    {
        var lines = string.Join("\n", panel.Lines.Select(line => $"{line.Speaker}: \"{line.Text}\""));

        return "Generate ONE single comic book panel image (a single panel, not a page of several panels). "
               + $"Style: {style}; bold black ink outlines, flat clean colors, expressive characters, clear composition. "
               + $"Scene: {panel.Scene}. "
               + "The panel MUST show the following dialogue in white speech bubbles with tails. "
               + "Draw EXACTLY one speech bubble per line listed below - no extra bubbles, no invented dialogue, "
               + "and each line is spoken only by its named speaker. "
               + "Each bubble's tail must point to exactly one character - its speaker - never between two characters. "
               + "Copy the dialogue character by character, EXACTLY as written below - including every accent "
               + "(å, ä, ö, é, ...) and all punctuation; never add, drop, reword or 'correct' a single letter, and do not translate. "
               + $"The dialogue is in {targetLanguage}:\n{lines}\n"
               + "Letter ALL speech-bubble text at one UNIFORM size, large and clearly readable "
               + "(each line of bubble text at least 5% of the panel height). "
               + "Do not add any other text, captions or watermarks to the image. "
               + $"This is panel {index + 1} of {total} in the strip; draw only this one panel.";
    }

    // The genre also drives the lettering style - best effort: image models
    // cannot load a specific font file, only imitate a lettering style.
    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure comic: dynamic poses, vibrant colors, sense of action, bold action comic lettering",
        "horror"    => "horror comic: moody dark palette, dramatic shadows, suspenseful atmosphere, jagged scratchy lettering",
        "romance"   => "romance comic: soft warm pastel palette, gentle tender mood, soft flowing cursive lettering",
        _           => "comedy comic: bright cheerful colors, exaggerated funny expressions, rounded bouncy lettering"
    };

    // The conversation response carries the generated image either as a
    // tool_file chunk (download via the files API), an image_url chunk, or -
    // with store:false - as a markdown image link inside a plain string
    // content pointing at a signed, publicly downloadable URL.
    private static (string? FileId, string? Url) ExtractImageReference(string conversationJson)
    {
        using var doc = JsonDocument.Parse(conversationJson);
        if (!doc.RootElement.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        string? fileId = null;
        string? url = null;
        foreach (var output in outputs.EnumerateArray())
        {
            if (!output.TryGetProperty("content", out var content))
            {
                continue;
            }

            if (content.ValueKind == JsonValueKind.String)
            {
                url ??= ExtractUrlFromText(content.GetString());
                continue;
            }

            if (content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var chunk in content.EnumerateArray())
            {
                if (chunk.TryGetProperty("file_id", out var fid) && fid.ValueKind == JsonValueKind.String)
                {
                    fileId = fid.GetString();
                }

                if (chunk.TryGetProperty("image_url", out var imageUrl)
                    && imageUrl.TryGetProperty("url", out var u)
                    && u.ValueKind == JsonValueKind.String)
                {
                    url = u.GetString();
                }
            }
        }

        return (fileId, url);
    }

    private static string? ExtractUrlFromText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        // Markdown image: ![alt](https://...)
        var match = MarkdownImageUrl().Match(text);
        return match.Success ? match.Groups["url"].Value : null;
    }

    [GeneratedRegex(@"!\[[^\]]*\]\((?<url>https?://[^)]+)\)")]
    private static partial Regex MarkdownImageUrl();

    private async Task<string> SendWithRetryAsync(string endpointPath, object request, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        string body = string.Empty;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            response?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                response = await _httpClient.PostAsJsonAsync(endpointPath, request, JsonOptions, cancellationToken);
                body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return body;
                }

                if (!IsTransient(response.StatusCode) || attempt == MaxAttempts - 1)
                {
                    break;
                }
            }
            catch (HttpRequestException) when (attempt < MaxAttempts - 1)
            {
                // fall through to the retry delay
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken);
        }

        throw new HttpRequestException(
            $"Mistral returned {(int?)response?.StatusCode} ({response?.ReasonPhrase}) for {endpointPath}: {body}",
            null,
            response?.StatusCode);
    }

    private async Task<byte[]> DownloadAsync(string endpointPath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // A request message cannot be sent twice: rebuild it per attempt.
                using var request = new HttpRequestMessage(HttpMethod.Get, endpointPath);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsByteArrayAsync(cancellationToken);
                }

                if (!IsTransient(response.StatusCode) || attempt == MaxAttempts - 1)
                {
                    throw new HttpRequestException(
                        $"Mistral file download returned {(int)response.StatusCode} ({response.ReasonPhrase})",
                        null,
                        response.StatusCode);
                }
            }
            catch (HttpRequestException) when (attempt < MaxAttempts - 1)
            {
                // retry below
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken);
        }

        throw new InvalidOperationException("Unreachable: download retry loop exited without a result.");
    }

    private Task<byte[]> DownloadUrlAsync(string url, CancellationToken cancellationToken)
        => _publicHttpClient.GetByteArrayAsync(url, cancellationToken);

    private static bool IsTransient(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.RequestTimeout      => true,
        HttpStatusCode.TooManyRequests    => true,
        HttpStatusCode.InternalServerError => true,
        HttpStatusCode.BadGateway          => true,
        HttpStatusCode.ServiceUnavailable  => true,
        HttpStatusCode.GatewayTimeout      => true,
        _                                  => false
    };
}
