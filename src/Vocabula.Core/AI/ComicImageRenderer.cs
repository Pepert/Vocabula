using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Turns a <see cref="ComicStrip"/> into real comic-panel images. Each panel
/// is drawn by Mistral's image_generation tool (agents + conversations API,
/// model mistral-medium-latest). Panels are generated concurrently, so a
/// strip costs roughly one panel's latency, not the sum of all panels. The
/// app lays the panels out as a grid, comic-strip style.
/// </summary>
public sealed class ComicImageRenderer : IComicImageRenderer
{
    // Image generation is far slower than chat; one attempt per panel plus
    // a single retry on transient errors keeps a stuck panel from hanging
    // the whole strip for minutes.
    private const int MaxAttempts = 2;

    private readonly HttpClient _httpClient;
    private readonly string _imageModel;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _agentLock = new(1, 1);
    private string? _agentId;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public ComicImageRenderer(
        HttpClient httpClient,
        string apiKey,
        string imageModel,
        ILogger<ComicImageRenderer>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageModel);

        _httpClient = httpClient;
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

        var agentId = await GetOrCreateAgentAsync(cancellationToken);
        var style = GenreStyle(genre);

        // Task.WhenAll preserves the input order, so panels come back in
        // reading order.
        return await Task.WhenAll(comic.Panels.Select((panel, index) =>
            GeneratePanelAsync(agentId, panel, index, comic.Panels.Count, targetLanguage, style, cancellationToken)));
    }

    private async Task<string> GetOrCreateAgentAsync(CancellationToken cancellationToken)
    {
        await _agentLock.WaitAsync(cancellationToken);
        try
        {
            if (_agentId != null)
            {
                return _agentId;
            }

            // The image_generation tool only runs on agents, so one agent is
            // created lazily and reused for every panel of every chapter.
            var request = new
            {
                model = _imageModel,
                name = "Vocabula Comic Artist",
                description = "Draws one comic panel per request for Vocabula language-learning chapters.",
                instructions = "Always answer by using the image generation tool. Generate exactly one image per request, nothing else.",
                tools = new[] { new { type = "image_generation" } },
                completion_args = new { temperature = 0.3, top_p = 0.95 }
            };

            var body = await SendWithRetryAsync("v1/agents", request, cancellationToken);
            using var doc = JsonDocument.Parse(body);
            _agentId = doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
            return _agentId ?? throw new InvalidOperationException("Mistral returned an agent without an id.");
        }
        finally
        {
            _agentLock.Release();
        }
    }

    private async Task<byte[]> GeneratePanelAsync(
        string agentId,
        ComicPanel panel,
        int index,
        int total,
        string targetLanguage,
        string style,
        CancellationToken cancellationToken)
    {
        var request = new
        {
            agent_id = agentId,
            store = false,
            stream = false,
            inputs = BuildPanelPrompt(panel, index, total, targetLanguage, style)
        };

        var body = await SendWithRetryAsync("v1/conversations", request, cancellationToken);
        var (fileId, url) = ExtractImageReference(body);

        byte[] imageBytes;
        if (fileId != null)
        {
            imageBytes = await DownloadAsync($"v1/files/{fileId}/content", cancellationToken);
        }
        else if (url != null)
        {
            imageBytes = await DownloadUrlAsync(url, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException(
                $"Mistral's image agent returned no image for panel {index + 1}/{total}.");
        }

        _logger.LogInformation(
            "Comic panel {Index}/{Total} drawn ({Bytes} bytes)",
            index + 1, total, imageBytes.Length);
        return imageBytes;
    }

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
               + "The panel MUST show the following dialogue in white speech bubbles with tails, lettered in a clear "
               + "hand-lettered comic font, with the words EXACTLY as written below - do not translate, reword or "
               + $"correct them, and keep every accent. The dialogue is in {targetLanguage}:\n{lines}\n"
               + "Do not add any other text, captions or watermarks to the image. "
               + $"This is panel {index + 1} of {total} in the strip; draw only this one panel.";
    }

    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure comic: dynamic poses, vibrant colors, sense of action",
        "horror"    => "horror comic: moody dark palette, dramatic shadows, suspenseful atmosphere",
        "romance"   => "romance comic: soft warm pastel palette, gentle tender mood",
        _           => "comedy comic: bright cheerful colors, exaggerated funny expressions"
    };

    // The conversation response carries the generated image as a tool_file
    // chunk (download via the files API) or, on some models, as an image_url.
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
            if (!output.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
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
        => _httpClient.GetByteArrayAsync(url, cancellationToken);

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
