using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

/// <summary>
/// Comic renderer backed by the AniFusion API (anifusion.ai, OpenAPI at
/// /api/v1/openapi.json). AniFusion is purpose-built for comics: we create a
/// comic draft with explicit panels (our script: scene, art prompt and the
/// exact dialogue lines), then run one page-artwork generation per page.
/// AniFusion lays out the panels AND letters the dialogue into speech bubbles,
/// and returns one image URL per panel. Panels are grouped into pages of at
/// most 6 (the largest layout preset), so a chapter becomes ceil(n/6) drafts.
/// </summary>
public sealed class AnifusionComicRenderer : IComicImageRenderer
{
    private const int MaxAttempts = 3;
    private const int MaxPanelsPerPage = 6;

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

        var images = new List<byte[]>();
        var chunks = comic.Panels
            .Select((panel, index) => (panel, index))
            .Chunk(MaxPanelsPerPage);

        var pageNumber = 0;
        foreach (var chunk in chunks)
        {
            pageNumber++;
            var pageImages = await RenderPageAsync(
                comic, chunk.ToList(), pageNumber, targetLanguage, genre, cancellationToken);
            images.AddRange(pageImages);
        }

        _logger.LogInformation(
            "AniFusion drew {Panels} panel(s) in {Pages} page request(s), {Bytes} bytes",
            images.Count, pageNumber, images.Sum(i => i.Length));
        return images;
    }

    private async Task<List<byte[]>> RenderPageAsync(
        ComicStrip comic,
        List<(ComicPanel panel, int index)> chunk,
        int pageNumber,
        string targetLanguage,
        string? genre,
        CancellationToken cancellationToken)
    {
        // 1. Create the draft with our explicit panels (no AI planning, no
        //    dialogue_language: our lettering is preserved as supplied).
        var draft = new
        {
            title = chunk.Count < comic.Panels.Count
                ? $"{comic.Title} - part {pageNumber}"
                : comic.Title,
            format_id = "a4-page",
            reading_order = "left-to-right",
            layout_id = LayoutFor(chunk.Count),
            panels = chunk.Select(c => new
            {
                client_panel_id = $"p{c.index + 1}",
                description = c.panel.Scene,
                prompt = BuildPrompt(comic, c.panel, targetLanguage, genre),
                dialogue = c.panel.Lines.Select(l => l.Text).ToList(),
                dialogue_line_kinds = c.panel.Lines.Select(_ => "speech").ToList()
            }).ToList()
        };

        var created = await SendAsync<DraftResponse>(
            HttpMethod.Post, "comic-projects", draft, Guid.NewGuid().ToString(), cancellationToken);
        if (created.Pages.Count == 0)
        {
            throw new InvalidOperationException("AniFusion returned a comic draft without pages.");
        }
        var page = created.Pages[0];

        // 2. Estimate the credit cost (does not spend credits).
        var estimate = await SendAsync<EstimateResponse>(
            HttpMethod.Post,
            $"comic-projects/{created.ProjectId}/pages/{page.PageId}/generation-estimates",
            new { },
            Guid.NewGuid().ToString(),
            cancellationToken);
        if (!estimate.HasSufficientCredits)
        {
            throw new InvalidOperationException(
                $"AniFusion account has insufficient credits for a comic page (needs {estimate.ExpectedCredits}).");
        }

        // 3. Start the artwork generation with the approved estimate.
        var start = new
        {
            estimate_id = estimate.EstimateId,
            page_version = estimate.PageVersion,
            max_credits = estimate.ExpectedCredits
        };
        var operation = await SendAsync<OperationResponse>(
            HttpMethod.Post,
            $"comic-projects/{created.ProjectId}/pages/{page.PageId}/generations",
            start,
            Guid.NewGuid().ToString(),
            cancellationToken);

        // 4. Poll the operation until it finishes, then download the panels.
        var urls = await WaitForResultsAsync(operation.OperationId, cancellationToken);
        var images = await Task.WhenAll(
            urls.Select(url => _publicHttpClient.GetByteArrayAsync(url, cancellationToken)));
        return images.ToList();
    }

    private async Task<List<string>> WaitForResultsAsync(string operationId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _operationTimeout;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = await SendAsync<OperationResponse>(
                HttpMethod.Get, $"operations/{operationId}", null, Guid.NewGuid().ToString(), cancellationToken);

            switch (operation.Status)
            {
                case "succeeded":
                case "partially_succeeded":
                    var urls = operation.Results
                        .OrderBy(r => r.Position)
                        .Select(r => r.Url)
                        .ToList();
                    if (urls.Count == 0)
                    {
                        throw new InvalidOperationException("AniFusion finished but returned no panel images.");
                    }
                    return urls;

                case "failed":
                case "cancelled":
                    var errors = string.Join(", ", operation.Items
                        .Where(i => i.ErrorCode != null)
                        .Select(i => $"panel {i.Position}: {i.ErrorCode}"));
                    throw new InvalidOperationException(
                        $"AniFusion generation {operation.Status} (operation {operationId}). {errors}".Trim());
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"AniFusion generation operation {operationId} did not finish within {_operationTimeout}.");
            }

            await Task.Delay(_pollInterval, cancellationToken);
        }
    }

    private static string BuildPrompt(
        ComicStrip comic, ComicPanel panel, string targetLanguage, string? genre)
    {
        var style = GenreStyle(genre);
        var speakerHints = string.Join(" ", panel.Lines.Select(line =>
            $"{line.Speaker} speaks one line and the speech-bubble tail must point at {line.Speaker}."));
        return $"{style}. Vertical webtoon panel. Scene: {panel.Scene}. " +
               $"Setting: {comic.StoryState.Setting}. " +
               $"Characters - keep their faces, hair, body and clothes IDENTICAL in every panel of this page: {comic.StoryState.Characters}. " +
               $"{speakerHints} " +
               $"Letter the dialogue EXACTLY as given, in {targetLanguage}, with correct spelling - no extra words, no typos.";
    }

    private static string GenreStyle(string? genre) => genre switch
    {
        "adventure" => "Adventure manga style: dynamic action poses, vibrant colors, bold ink lines",
        "horror"    => "Horror manga style: dark moody palette, dramatic shadows, bold ink lines",
        "romance"   => "Romance manga style: soft warm pastel palette, tender mood, clean ink lines",
        _           => "Comedy manga style: bright cheerful colors, exaggerated expressions, bold black ink outlines"
    };

    private static string LayoutFor(int panelCount) => panelCount switch
    {
        1 => "single-panel",
        2 => "two-panel-wide",
        3 => "three-panel-strip",
        4 => "four-panel-grid",
        5 => "five-panel-balanced",
        _ => "six-panel-grid"
    };

    private async Task<T> SendAsync<T>(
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
                    return JsonSerializer.Deserialize<T>(responseBody, JsonOptions)
                        ?? throw new InvalidOperationException($"AniFusion returned an empty body for {path}.");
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

    private sealed record DraftResponse(
        [property: JsonPropertyName("project_id")] string ProjectId,
        [property: JsonPropertyName("pages")] List<PageResponse> Pages);

    private sealed record PageResponse(
        [property: JsonPropertyName("page_id")] string PageId,
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("panel_count")] int PanelCount);

    private sealed record EstimateResponse(
        [property: JsonPropertyName("estimate_id")] string EstimateId,
        [property: JsonPropertyName("page_version")] string PageVersion,
        [property: JsonPropertyName("expected_credits")] int ExpectedCredits,
        [property: JsonPropertyName("has_sufficient_credits")] bool HasSufficientCredits);

    private sealed record OperationResponse(
        [property: JsonPropertyName("operation_id")] string OperationId,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("results")] List<ResultResponse> Results,
        [property: JsonPropertyName("items")] List<ItemResponse> Items);

    private sealed record ResultResponse(
        [property: JsonPropertyName("panel_id")] string PanelId,
        [property: JsonPropertyName("position")] int Position,
        [property: JsonPropertyName("url")] string Url);

    private sealed record ItemResponse(
        [property: JsonPropertyName("position")] int Position,
        [property: JsonPropertyName("panel_id")] string PanelId,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("error_code")] string? ErrorCode);
}
