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

    private static AnifusionComicRenderer CreateRenderer(RoutingHandler handler, out HttpClient apiClient, out HttpClient publicClient)
    {
        apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://anifusion.ai/api/v1/") };
        publicClient = new HttpClient(handler);
        return new AnifusionComicRenderer(apiClient, "anifusion-key", publicHttpClient: publicClient, pollInterval: Instant);
    }

    [Fact]
    public async Task RenderPanelsAsync_RunsDraftEstimateGeneratePollFlow_AndDownloadsPanelsInOrder()
    {
        var handler = new RoutingHandler();
        var renderer = CreateRenderer(handler, out _, out _);

        var images = await renderer.RenderPanelsAsync(SampleComic(2), "Swedish", "comedy");

        Assert.Equal(2, images.Count);
        Assert.All(images, image => Assert.True(image.Length > 0));

        // 1. Draft created with explicit panels, no AI planning fields.
        var draft = handler.Requests.Single(r => r.Method == "POST" && r.Path == "comic-projects");
        Assert.Contains("Bearer anifusion-key", draft.Authorization);
        Assert.False(string.IsNullOrEmpty(draft.IdempotencyKey));
        Assert.Contains("\"layout_id\":\"two-panel-wide\"", draft.Body);
        Assert.Contains("\"format_id\":\"a4-page\"", draft.Body);
        Assert.Contains("\"reading_order\":\"left-to-right\"", draft.Body);
        Assert.DoesNotContain("dialogue_language", draft.Body);
        Assert.Contains("\"client_panel_id\":\"p1\"", draft.Body);
        Assert.Contains("Scen 1", draft.Body);
        // exact dialogue, lettered by AniFusion (decoded, regardless of JSON escaping)
        using var draftJson = JsonDocument.Parse(draft.Body);
        var firstDialogue = draftJson.RootElement.GetProperty("panels")[0].GetProperty("dialogue")[0].GetString();
        Assert.Equal("Replik 1 åäö.", firstDialogue);
        Assert.Contains("Sara, Erik", draft.Body);     // characters in the art prompt
        Assert.Contains("Swedish", draft.Body);

        // 2. Estimate requested, then generation started echoing estimate_id + page_version.
        Assert.Single(handler.Requests, r => r.Path.EndsWith("/generation-estimates"));
        var start = handler.Requests.Single(r => r.Path.EndsWith("/generations"));
        Assert.Contains("\"estimate_id\":\"est-1\"", start.Body);
        Assert.Contains("\"page_version\":\"" + new string('a', 64) + "\"", start.Body);
        Assert.Contains("\"max_credits\":7", start.Body);

        // 3. Operation polled until succeeded, then one image per panel downloaded.
        Assert.True(handler.Requests.Count(r => r.Method == "GET" && r.Path.StartsWith("operations/")) >= 2);
        Assert.Equal(2, handler.Requests.Count(r => r.Method == "GET" && r.Path.StartsWith("img-")));
    }

    [Fact]
    public async Task RenderPanelsAsync_MoreThanSixPanels_SplitsIntoMultiplePages()
    {
        var handler = new RoutingHandler();
        var renderer = CreateRenderer(handler, out _, out _);

        var images = await renderer.RenderPanelsAsync(SampleComic(7), "Swedish", null);

        Assert.Equal(7, images.Count);
        var drafts = handler.Requests.Where(r => r.Method == "POST" && r.Path == "comic-projects").ToList();
        Assert.Equal(2, drafts.Count);
        Assert.Contains("\"layout_id\":\"six-panel-grid\"", drafts[0].Body);
        Assert.Contains("\"layout_id\":\"single-panel\"", drafts[1].Body);
        Assert.Equal(7, handler.Requests.Count(r => r.Method == "GET" && r.Path.StartsWith("img-")));
    }

    [Fact]
    public async Task RenderPanelsAsync_InsufficientCredits_ThrowsClearError()
    {
        var handler = new RoutingHandler { InsufficientCredits = true };
        var renderer = CreateRenderer(handler, out _, out _);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
        Assert.Contains("insufficient credits", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RenderPanelsAsync_OperationFails_ThrowsWithErrorCode()
    {
        var handler = new RoutingHandler { OperationFails = true };
        var renderer = CreateRenderer(handler, out _, out _);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
        Assert.Contains("provider_error", ex.Message);
    }

    [Fact]
    public async Task RenderPanelsAsync_TransientErrorOnStart_RetriesWithSameIdempotencyKey()
    {
        var handler = new RoutingHandler { FailFirstGenerationStart = true };
        var renderer = CreateRenderer(handler, out _, out _);

        var images = await renderer.RenderPanelsAsync(SampleComic(), "Swedish", null);

        Assert.Equal(2, images.Count);
        var starts = handler.Requests.Where(r => r.Path.EndsWith("/generations")).ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal(starts[0].IdempotencyKey, starts[1].IdempotencyKey);
    }

    private sealed record RecordedRequest(string Method, string Path, string Body, string? Authorization, string? IdempotencyKey);

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private int _projectCount;
        private int _operationCount;
        private bool _failedFirstGenerationStart;
        private readonly Dictionary<string, int> _pollCounts = new();
        private readonly Dictionary<string, int> _pagePanelCounts = new(); // page id -> panel count
        private readonly Dictionary<string, string> _operationPages = new(); // op id -> page id

        public bool InsufficientCredits { get; set; }
        public bool OperationFails { get; set; }
        public bool FailFirstGenerationStart { get; set; }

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

            if (request.Method == HttpMethod.Post && path == "comic-projects")
            {
                var n = ++_projectCount;
                var panelCount = JsonDocument.Parse(body).RootElement
                    .GetProperty("panels").GetArrayLength();
                var pageId = $"page-{n}";
                _pagePanelCounts[pageId] = panelCount;
                return Json("{\"project_id\":\"proj-" + n + "\",\"title\":\"Hej\",\"status\":\"draft\",\"page_count\":1," +
                    "\"pages\":[{\"page_id\":\"" + pageId + "\",\"index\":0,\"panel_count\":" + panelCount + ",\"status\":\"planned\"}]," +
                    "\"editor_url\":\"https://anifusion.ai/editor/proj-" + n + "\"}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/generation-estimates", StringComparison.Ordinal))
            {
                var pageId = path.Split('/')[3];
                return Json($$"""{"estimate_id":"est-{{_projectCount}}","model_id":"flux-manga","panel_count":{{_pagePanelCounts[pageId]}},"expected_credits":7,"has_sufficient_credits":{{(!InsufficientCredits).ToString().ToLowerInvariant()}},"page_version":"{{new string('a', 64)}}","expires_at":"2026-12-10T00:00:00Z"}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/generations", StringComparison.Ordinal))
            {
                if (FailFirstGenerationStart && !_failedFirstGenerationStart)
                {
                    _failedFirstGenerationStart = true;
                    return Json("""{"error":"capacity_limited"}""", HttpStatusCode.TooManyRequests);
                }
                var n = ++_operationCount;
                var pageId = path.Split('/')[3];
                var operationId = $"op-{n}";
                _operationPages[operationId] = pageId;
                return Json($$"""{"operation_id":"{{operationId}}","status":"queued","project_id":"proj-{{n}}","page_id":"{{pageId}}","model_id":"flux-manga","expected_credits":7,"credit_ceiling":7,"charged_credits":0,"results":[],"items":[],"editor_url":null,"created_at":"2026-12-10T00:00:00Z","updated_at":"2026-12-10T00:00:00Z","completed_at":null}""", HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("operations/", StringComparison.Ordinal))
            {
                var operationId = path["operations/".Length..];
                _pollCounts.TryGetValue(operationId, out var polls);
                _pollCounts[operationId] = polls + 1;

                if (polls == 0)
                {
                    return Json($$"""{"operation_id":"{{operationId}}","status":"running","results":[],"items":[]}""");
                }

                if (OperationFails)
                {
                    return Json($$"""{"operation_id":"{{operationId}}","status":"failed","results":[],"items":[{"position":1,"panel_id":"p1","status":"failed","error_code":"provider_error"}]}""");
                }

                var panelCount = _pagePanelCounts[_operationPages[operationId]];
                var results = string.Join(",", Enumerable.Range(1, panelCount)
                    .Select(pos => $"{{\"panel_id\":\"p{pos}\",\"position\":{pos},\"asset_id\":\"asset-{pos}\",\"url\":\"https://files.test/img-{operationId}-{pos}.png\"}}"));
                return Json("{\"operation_id\":\"" + operationId + "\",\"status\":\"succeeded\",\"results\":[" + results + "],\"items\":[]}");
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
