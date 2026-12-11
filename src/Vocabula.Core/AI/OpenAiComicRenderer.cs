using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Comic renderer that calls the OpenAI Images API directly
/// (POST https://api.openai.com/v1/images/generations) instead of going through a
/// reseller. One chapter = ONE tall vertical page image: the whole chapter
/// script is sent as the same structured prompt as
/// <see cref="AnifusionComicRenderer"/> (ComicPagePrompt), with model
/// gpt-image-2.6-flare at low quality - the exact model AniFusion's
/// "gpt-image-2.6-flare-low" id maps to. Exists for an A/B comparison:
/// same prompt, same model, direct billing (~$0.025/page at low quality).
/// </summary>
public sealed class OpenAiComicRenderer : IComicImageRenderer
{
    private const int MaxAttempts = 3;
    private const string Model = "gpt-image-2.6-flare"; // quality "low" == AniFusion's flare-low
    private const string Quality = "low";
    private const string Size = "1024x1536"; // tall vertical page

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _apiClient;
    private readonly ILogger _logger;

    public OpenAiComicRenderer(
        HttpClient apiClient,
        string apiKey,
        ILogger<OpenAiComicRenderer>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentNullException.ThrowIfNull(apiClient);

        _apiClient = apiClient;
        _apiClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _logger = logger ?? NullLogger<OpenAiComicRenderer>.Instance;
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

        // Identical structured prompt to the AniFusion renderer.
        var prompt = ComicPagePrompt.Build(comic, targetLanguage, genre);

        var response = await SendAsync(new
        {
            model = Model,
            prompt,
            n = 1,
            quality = Quality,
            size = Size,
            output_format = "jpeg" // b64_json is the default for gpt-image models; response_format is rejected
        }, cancellationToken);

        var data = response.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("OpenAI returned no image data for the comic page.");
        }

        var b64 = data[0].TryGetProperty("b64_json", out var b64Element)
            && b64Element.ValueKind == JsonValueKind.String
            ? b64Element.GetString()
            : null;
        if (string.IsNullOrEmpty(b64))
        {
            throw new InvalidOperationException("OpenAI returned an image without b64_json data.");
        }

        var image = Convert.FromBase64String(b64);
        _logger.LogInformation(
            "OpenAI ({Model}/{Quality}) drew a comic page for chapter '{Title}': {Bytes} bytes",
            Model, Quality, comic.Title, image.Length);
        return [image];
    }

    private async Task<JsonDocument> SendAsync(object body, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        string responseBody = string.Empty;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            response?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "v1/images/generations")
                {
                    Content = JsonContent.Create(body, options: JsonOptions)
                };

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
            $"OpenAI returned {(int?)response?.StatusCode} ({response?.ReasonPhrase}) for POST v1/images/generations: {responseBody}",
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
