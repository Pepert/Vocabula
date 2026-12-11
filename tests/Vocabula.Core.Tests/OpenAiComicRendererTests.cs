using System.Net;
using System.Text;
using System.Text.Json;
using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

public sealed class OpenAiComicRendererTests
{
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

    private static OpenAiComicRenderer CreateRenderer(StubHandler handler)
    {
        var apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.com/") };
        return new OpenAiComicRenderer(apiClient, "openai-key");
    }

    [Fact]
    public async Task RenderPanelsAsync_SendsWholeChapterAsOneWebtoonPrompt_AndReturnsSinglePageImage()
    {
        var handler = new StubHandler();
        var renderer = CreateRenderer(handler);

        var images = await renderer.RenderPanelsAsync(SampleComic(2), "Swedish", "comedy");

        // One chapter = one tall page image, decoded from b64_json.
        var image = Assert.Single(images);
        Assert.Equal(StubHandler.TinyJpeg, image);

        // Single direct call: model gpt-image-2.6-flare, low quality, tall page.
        var call = Assert.Single(handler.Requests);
        Assert.Equal("POST", call.Method);
        Assert.Equal("v1/images/generations", call.Path);
        Assert.Contains("Bearer openai-key", call.Authorization);
        Assert.Contains("\"model\":\"gpt-image-2.6-flare\"", call.Body);
        Assert.Contains("\"quality\":\"low\"", call.Body);
        Assert.Contains("\"size\":\"1024x1536\"", call.Body);
        using var bodyJson = JsonDocument.Parse(call.Body);
        using var promptJson = JsonDocument.Parse(bodyJson.RootElement.GetProperty("prompt").GetString()!);
        Assert.Equal("webtoon", promptJson.RootElement.GetProperty("layout").GetString());
        Assert.Equal("Swedish", promptJson.RootElement.GetProperty("language").GetString());
        Assert.Contains("comedy manga", promptJson.RootElement.GetProperty("style").GetString());
        Assert.Contains("Sara, Erik", promptJson.RootElement.GetProperty("characters").GetString());
        var panels = promptJson.RootElement.GetProperty("panels");
        Assert.Equal(2, panels.GetArrayLength());
        Assert.Equal("Scen 1", panels[0].GetProperty("scene").GetString());
        Assert.Equal("Sara", panels[0].GetProperty("dialogue")[0].GetProperty("speaker").GetString());
        Assert.Equal("Replik 1 åäö.", panels[0].GetProperty("dialogue")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task RenderPanelsAsync_ProviderError_ThrowsWithStatusAndBody()
    {
        var handler = new StubHandler { FailWith = HttpStatusCode.PaymentRequired };
        var renderer = CreateRenderer(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
        Assert.Contains("402", ex.Message);
        Assert.Contains("insufficient_quota", ex.Message);
    }

    [Fact]
    public async Task RenderPanelsAsync_TransientError_Retries()
    {
        var handler = new StubHandler { FailFirstWith = HttpStatusCode.TooManyRequests };
        var renderer = CreateRenderer(handler);

        var images = await renderer.RenderPanelsAsync(SampleComic(), "Swedish", null);

        Assert.Single(images);
        Assert.Equal(2, handler.Requests.Count);
    }

    private sealed record RecordedRequest(string Method, string Path, string Body, string? Authorization);

    private sealed class StubHandler : HttpMessageHandler
    {
        public static readonly byte[] TinyJpeg = [0xFF, 0xD8, 0xFF, 0xD9];

        private bool _failedFirst;

        public HttpStatusCode? FailWith { get; set; }
        public HttpStatusCode? FailFirstWith { get; set; }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(new RecordedRequest(
                    request.Method.Method,
                    request.RequestUri!.AbsolutePath.TrimStart('/'),
                    body,
                    request.Headers.Authorization?.ToString()));
            }

            if (FailWith is { } fail)
            {
                return Json("{\"error\":{\"message\":\"insufficient_quota\"}}", fail);
            }
            if (FailFirstWith is { } failFirst && !_failedFirst)
            {
                _failedFirst = true;
                return Json("{\"error\":{\"message\":\"rate limited\"}}", failFirst);
            }

            return Json("{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(TinyJpeg) + "\"}]}");
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
