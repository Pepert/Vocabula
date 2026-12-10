using System.Net;
using System.Text;
using System.Text.Json;
using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

public sealed class AnifusionComicRendererTests
{
    private static readonly TimeSpan Instant = TimeSpan.FromMilliseconds(1);

    private static ComicStrip SampleComic(int panelCount = 2)
    {
        var panels = Enumerable.Range(1, panelCount)
            .Select(i => new ComicPanel($"Scen {i}", [new ComicLine("Sara", $"Replik {i} åäö.")]))
            .ToList();
        return new ComicStrip(
            "Hej",
            panels,
            ["heter"],
            "De träffas.",
            [new NewWordDefinition("heter", "is called")],
            [],
            new StoryState("Sara, Erik", "Stockholm", "Chapter 1."));
    }

    private static AnifusionComicRenderer CreateRenderer(RoutingHandler handler)
    {
        var apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://anifusion.ai/api/v1/") };
        var publicClient = new HttpClient(handler);
        return new AnifusionComicRenderer(apiClient, "anifusion-key", publicHttpClient: publicClient, pollInterval: Instant);
    }

    [Fact]
    public async Task RenderPanelsAsync_SendsWholeChapterAsOneWebtoonPrompt_AndReturnsSinglePageImage()
    {
        var handler = new RoutingHandler();
        var renderer = CreateRenderer(handler);

        var images = await renderer.RenderPanelsAsync(SampleComic(2), "Swedish", "comedy");

        // One chapter = one tall page image.
        var image = Assert.Single(images);
        Assert.True(image.Length > 0);

        // 1. Free estimate with the structured prompt, tall page size, right model.
        var estimate = handler.Requests.Single(r => r.Method == "POST" && r.Path == "images/estimates");
        Assert.Contains("Bearer anifusion-key", estimate.Authorization);
        Assert.False(string.IsNullOrEmpty(estimate.IdempotencyKey));
        Assert.Contains("\"model_id\":\"gpt-image-2.6-flare-low\"", estimate.Body);
        Assert.Contains("\"width\":1024", estimate.Body);
        Assert.Contains("\"height\":1536", estimate.Body);
        using var estimateJson = JsonDocument.Parse(estimate.Body);
        using var promptJson = JsonDocument.Parse(estimateJson.RootElement.GetProperty("prompt").GetString()!);
        Assert.Equal("webtoon", promptJson.RootElement.GetProperty("layout").GetString());
        Assert.Equal("Swedish", promptJson.RootElement.GetProperty("language").GetString());
        Assert.Contains("comedy manga", promptJson.RootElement.GetProperty("style").GetString());
        Assert.Contains("Sara, Erik", promptJson.RootElement.GetProperty("characters").GetString());
        var panels = promptJson.RootElement.GetProperty("panels");
        Assert.Equal(2, panels.GetArrayLength());
        Assert.Equal("Scen 1", panels[0].GetProperty("scene").GetString());
        Assert.Equal("Sara", panels[0].GetProperty("dialogue")[0].GetProperty("speaker").GetString());
        Assert.Equal("Replik 1 åäö.", panels[0].GetProperty("dialogue")[0].GetProperty("text").GetString());

        // 2. Generation started echoing the approved estimate.
        var start = handler.Requests.Single(r => r.Method == "POST" && r.Path == "images");
        Assert.Contains("\"estimate_id\":\"est-1\"", start.Body);
        Assert.Contains("\"max_credits\":10", start.Body);

        // 3. Operation polled, image read, page downloaded.
        Assert.Contains(handler.Requests, r => r.Method == "GET" && r.Path == "image-generations/op-1");
        Assert.Single(handler.Requests, r => r.Method == "GET" && r.Path == "images/img-1");
        Assert.Single(handler.Requests, r => r.Method == "GET" && r.Path == "page.png");
    }

    [Fact]
    public async Task RenderPanelsAsync_InsufficientCredits_ThrowsClearError()
    {
        var handler = new RoutingHandler { InsufficientCredits = true };
        var renderer = CreateRenderer(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
        Assert.Contains("insufficient credits", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RenderPanelsAsync_OperationFails_ThrowsWithError()
    {
        var handler = new RoutingHandler { OperationFails = true };
        var renderer = CreateRenderer(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
        Assert.Contains("provider_error", ex.Message);
    }

    [Fact]
    public async Task RenderPanelsAsync_TransientErrorOnStart_RetriesWithSameIdempotencyKey()
    {
        var handler = new RoutingHandler { FailFirstImageStart = true };
        var renderer = CreateRenderer(handler);

        var images = await renderer.RenderPanelsAsync(SampleComic(), "Swedish", null);

        Assert.Single(images);
        var starts = handler.Requests.Where(r => r.Method == "POST" && r.Path == "images").ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal(starts[0].IdempotencyKey, starts[1].IdempotencyKey);
    }

    private sealed record RecordedRequest(string Method, string Path, string Body, string? Authorization, string? IdempotencyKey);

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private int _pollCount;
        private bool _failedFirstImageStart;

        public bool InsufficientCredits { get; set; }
        public bool OperationFails { get; set; }
        public bool FailFirstImageStart { get; set; }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (path.StartsWith("api/v1/", StringComparison.Ordinal))
            {
                path = path["api/v1/".Length..];
            }
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var auth = request.Headers.Authorization?.ToString();
            var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            lock (Requests)
            {
                Requests.Add(new RecordedRequest(request.Method.Method, path, body, auth, idempotencyKey));
            }

            if (request.Method == HttpMethod.Post && path == "images/estimates")
            {
                return Json("{\"estimate_id\":\"est-1\",\"model_id\":\"gpt-image-2.6-flare-low\",\"expected_credits\":10," +
                    "\"has_sufficient_credits\":" + ((!InsufficientCredits) ? "true" : "false") + "," +
                    "\"expires_at\":\"2026-12-10T00:00:00Z\"}");
            }

            if (request.Method == HttpMethod.Post && path == "images")
            {
                if (FailFirstImageStart && !_failedFirstImageStart)
                {
                    _failedFirstImageStart = true;
                    return Json("{\"error\":\"capacity_limited\"}", HttpStatusCode.TooManyRequests);
                }
                return Json("{\"operation_id\":\"op-1\",\"status\":\"queued\",\"model_id\":\"gpt-image-2.6-flare-low\"}",
                    HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Get && path == "image-generations/op-1")
            {
                if (_pollCount++ == 0)
                {
                    return Json("{\"operation_id\":\"op-1\",\"status\":\"running\"}");
                }
                return OperationFails
                    ? Json("{\"operation_id\":\"op-1\",\"status\":\"failed\",\"error\":\"provider_error\"}")
                    : Json("{\"operation_id\":\"op-1\",\"status\":\"succeeded\",\"image_id\":\"img-1\"}");
            }

            if (request.Method == HttpMethod.Get && path == "images/img-1")
            {
                return Json("{\"image_id\":\"img-1\",\"url\":\"https://files.test/page.png\"}");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == "files.test")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(TinyPng)
                };
            }

            return Json("{}", HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static readonly byte[] TinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    }
}
