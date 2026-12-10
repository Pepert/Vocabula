using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Comic renderer backed by the AniFusion API (anifusion.ai/developers/api).
/// Unlike general image models, AniFusion is purpose-built for comics: one
/// request takes the whole chapter script (panels with scene + dialogue per
/// line + character descriptions) and returns a laid-out page WITH the
/// dialogue lettered into speech bubbles, so no text overlay is needed.
/// Endpoint paths/fields follow their published OpenAPI spec; the base URL
/// is configurable in case it changes.
/// </summary>
public sealed class AnifusionComicRenderer : IComicImageRenderer
{
    private const int MaxAttempts = 2;

    private readonly HttpClient _apiClient;
    private readonly HttpClient _publicHttpClient;
    private readonly ILogger _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public AnifusionComicRenderer(
        HttpClient apiClient,
        string apiKey,
        ILogger<AnifusionComicRenderer>? logger = null,
        HttpClient? publicHttpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(apiClient);

        _apiClient = apiClient;
        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _publicHttpClient = publicHttpClient ?? new HttpClient();
        _logger = logger ?? NullLogger<AnifusionComicRenderer>.Instance;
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

        // One page request with the full script: AniFusion lays out the
        // panels and letters the dialogue into bubbles itself.
        var request = new
        {
            layout = "webtoon",
            style = GenreStyle(genre),
            language = targetLanguage,
            characters = comic.StoryState.Characters,
            panels = comic.Panels.Select(panel => new
            {
                scene = panel.Scene,
                dialogue = panel.Lines.Select(line => new { speaker = line.Speaker, text = line.Text }).ToList()
            }).ToList()
        };

        var body = await SendWithRetryAsync("v1/comics/pages", request, cancellationToken);
        var urls = ExtractImageUrls(body);
        if (urls.Count == 0)
        {
            throw new InvalidOperationException("AniFusion returned no images for the comic page.");
        }

        var images = await Task.WhenAll(urls.Select(url => _publicHttpClient.GetByteArrayAsync(url, cancellationToken)));
        _logger.LogInformation("AniFusion drew a comic page: {Count} image(s), {Bytes} bytes", images.Length, images.Sum(i => i.Length));
        return images;
    }

    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "adventure manga: dynamic action poses, vibrant colors",
        "horror"    => "horror manga: dark moody palette, dramatic shadows",
        "romance"   => "romance manga: soft warm pastel palette, tender mood",
        _           => "comedy manga: bright cheerful colors, exaggerated expressions"
    };

    // Response carries image URLs either as data[].url (OpenAI-style) or
    // images[].url - handle both.
    private static List<string> ExtractImageUrls(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var urls = new List<string>();
        foreach (var propertyName in new[] { "data", "images" })
        {
            if (doc.RootElement.TryGetProperty(propertyName, out var array)
                && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                        && url.GetString() is { } value)
                    {
                        urls.Add(value);
                    }
                }
            }
        }
        return urls;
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
                response = await _apiClient.PostAsJsonAsync(endpointPath, request, JsonOptions, cancellationToken);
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
                // retry below
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken);
        }

        throw new HttpRequestException(
            $"AniFusion returned {(int?)response?.StatusCode} ({response?.ReasonPhrase}) for {endpointPath}: {body}",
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
