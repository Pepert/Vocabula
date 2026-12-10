using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Comic renderer backed by the AniFusion API (anifusion.ai, OpenAPI at
/// /api/v1/openapi.json). One chapter = ONE tall vertical page image: the
/// whole chapter script is sent as a single structured prompt (layout
/// "webtoon" + style + language + characters + panels with scene and
/// dialogue per line) to a standalone text-to-image generation, so the page
/// is drawn in one call - consistent characters and lettered speech bubbles
/// across the whole chapter, no overlay needed. Flow: POST /images/estimates
/// (free), POST /images with the approved estimate, poll
/// GET /image-generations/{id}, read GET /images/{image_id} for the
/// temporary display URL, download it.
/// </summary>
public sealed class AnifusionComicRenderer : IComicImageRenderer
{
    private const int MaxAttempts = 3;
    private const string ModelId = "gpt-image-2.6-flare-low"; // GPT Image Flare Low, 10 credits/image
    private const int PageWidth = 1024;
    private const int PageHeight = 1536; // tall vertical page, allowed size for this model

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromMinutes(8);

    private readonly HttpClient _apiClient;
    private readonly HttpClient _publicHttpClient;
    private readonly ILogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _operationTimeout;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public AnifusionComicRenderer(
        HttpClient apiClient,
        string apiKey,
        ILogger<AnifusionComicRenderer>? logger = null,
        HttpClient? publicHttpClient = null,
        TimeSpan? pollInterval = null,
        TimeSpan? operationTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(apiClient);

        _apiClient = apiClient;
        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _publicHttpClient = publicHttpClient ?? new HttpClient();
        _logger = logger ?? NullLogger<AnifusionComicRenderer>.Instance;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _operationTimeout = operationTimeout ?? DefaultOperationTimeout;
    }

    public async Task<IReadOnlyList<byte[]>> RenderPanelsAsync(
        ComicStrip comic,
        string targetLanguage,
        string? genre,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(comic);
        if (comic.Panels.Count == 0)
        {
            throw new ArgumentException("The comic has no panels to draw.", nameof(comic));
        }

        // The whole chapter goes into one prompt, structured like the manual
        // console test: layout/style/language/characters/panels. The dialogue
        // is lettered into the bubbles by the model, exactly as written.
        var prompt = JsonSerializer.Serialize(new
        {
            layout = "webtoon",
            style = GenreStyle(genre),
            language = targetLanguage,
            characters = $"{comic.StoryState.Characters}. Setting: {comic.StoryState.Setting}.",
            panels = comic.Panels.Select(panel => new
            {
                scene = panel.Scene,
                dialogue = panel.Lines.Select(line => new { speaker = line.Speaker, text = line.Text }).ToList()
            }).ToList()
        }, JsonOptions);

        // 1. Free estimate of the credit cost.
        var estimate = await SendAsync(
            HttpMethod.Post, "images/estimates", new
            {
                operation = "text_to_image",
                model_id = ModelId,
                prompt,
                width = PageWidth,
                height = PageHeight
            }, Guid.NewGuid().ToString(), cancellationToken);
        var estimateId = RequiredString(estimate, "estimate_id");
        var expectedCredits = estimate.RootElement.TryGetProperty("expected_credits", out var credits)
            && credits.ValueKind == JsonValueKind.Number ? credits.GetInt32() : 0;
        if (estimate.RootElement.TryGetProperty("has_sufficient_credits", out var sufficient)
            && sufficient.ValueKind == JsonValueKind.False)
        {
            throw new InvalidOperationException(
                $"AniFusion account has insufficient credits for a comic page (needs {expectedCredits}).");
        }

        // 2. Start the generation with the approved estimate.
        var operation = await SendAsync(
            HttpMethod.Post, "images", new
            {
                operation = "text_to_image",
                model_id = ModelId,
                prompt,
                width = PageWidth,
                height = PageHeight,
                estimate_id = estimateId,
                max_credits = Math.Max(expectedCredits, 1)
            }, Guid.NewGuid().ToString(), cancellationToken);
        var operationId = RequiredString(operation, "operation_id");

        // 3. Poll the operation, then resolve the finished image's URL.
        var imageUrl = await WaitForImageUrlAsync(operation, operationId, cancellationToken);
        var image = await _publicHttpClient.GetByteArrayAsync(imageUrl, cancellationToken);
        _logger.LogInformation(
            "AniFusion drew a comic page for chapter '{Title}': {Bytes} bytes", comic.Title, image.Length);
        return [image];
    }

    private async Task<string> WaitForImageUrlAsync(
        JsonDocument firstOperation, string operationId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _operationTimeout;
        var operation = firstOperation;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = RequiredString(operation, "status");

            switch (status)
            {
                case "succeeded":
                {
                    // The operation may carry the image id directly, or a URL.
                    var directUrl = FindString(operation.RootElement, "url", "display_url", "image_url");
                    if (directUrl != null)
                    {
                        return directUrl;
                    }
                    var imageId = RequiredString(operation, "image_id");
                    var image = await SendAsync(HttpMethod.Get, $"images/{imageId}", null, Guid.NewGuid().ToString(), cancellationToken);
                    var url = FindString(image.RootElement, "url", "display_url", "image_url");
                    return url ?? throw new InvalidOperationException("AniFusion returned an image without a URL.");
                }
                case "failed":
                case "cancelled":
                    var error = FindString(operation.RootElement, "error", "error_code", "message");
                    throw new InvalidOperationException(
                        $"AniFusion image generation {status} (operation {operationId}). {error}".Trim());
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"AniFusion image generation operation {operationId} did not finish within {_operationTimeout}.");
            }

            await Task.Delay(_pollInterval, cancellationToken);
            operation = await SendAsync(
                HttpMethod.Get, $"image-generations/{operationId}", null, Guid.NewGuid().ToString(), cancellationToken);
        }
    }

    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure manga: dynamic action poses, vibrant colors, bold black ink outlines",
        "horror"    => "horror manga: dark moody palette, dramatic shadows, bold black ink outlines",
        "romance"   => "romance manga: soft warm pastel palette, tender mood, clean ink lines",
        _           => "comedy manga: bright cheerful colors, exaggerated expressions, bold black ink outlines"
    };

    private static string RequiredString(JsonDocument doc, string propertyName)
    {
        if (doc.RootElement.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text)
        {
            return text;
        }
        throw new InvalidOperationException($"AniFusion response is missing '{propertyName}'.");
    }

    private static string? FindString(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } text)
            {
                return text;
            }
        }
        return null;
    }

    private async Task<JsonDocument> SendAsync(
        HttpMethod method, string path, object? body, string idempotencyKey, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        string responseBody = string.Empty;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            response?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                if (body != null)
                {
                    request.Content = JsonContent.Create(body, options: JsonOptions);
                }

                response = await _apiClient.SendAsync(request, cancellationToken);
                responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    return JsonDocument.Parse(responseBody);
                }

                if (!IsTransient(response.StatusCode) || attempt == MaxAttempts - 1)
                {
                    break;
                }
            }
            catch (HttpRequestException) when (attempt < MaxAttempts - 1)
            {
                // retry below
            }

            await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), cancellationToken);
        }

        throw new HttpRequestException(
            $"AniFusion returned {(int?)response?.StatusCode} ({response?.ReasonPhrase}) for {method} {path}: {responseBody}",
            null,
            response?.StatusCode);
    }

    private static bool IsTransient(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.RequestTimeout      => true,
        HttpStatusCode.TooManyRequests     => true,
        HttpStatusCode.InternalServerError => true,
        HttpStatusCode.BadGateway          => true,
        HttpStatusCode.ServiceUnavailable  => true,
        HttpStatusCode.GatewayTimeout      => true,
        _                                  => false
    };
}
