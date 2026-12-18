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
            new StoryState("Sara, Erik", "Stockholm", "Chapter 1.", "Sara: red sweater, jeans. Erik: black jacket.", "Sara: ponytail. Erik: short black hair."));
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
        var prompt = bodyJson.RootElement.GetProperty("prompt").GetString()!;

        // Plain numbered prose lines, not JSON: the image model ignores a
        // JSON panel script and fills panels with genre clichés.
        Assert.StartsWith("Draw a classic gag comedy manga", prompt);
        Assert.Contains("in Swedish with EXACTLY 2 panels", prompt);
        Assert.Contains("Characters: Sara, Erik. Setting: Stockholm.", prompt);
        Assert.Contains("Clothes: Sara: red sweater, jeans. Erik: black jacket.", prompt);
        Assert.Contains("Appearance: Sara: ponytail. Erik: short black hair.", prompt);
        Assert.Contains("classic gag comedy manga", prompt);
        Assert.Contains("chibi-leaning", prompt);
        Assert.Contains("same style in every panel", prompt);
        Assert.Contains("Panel 1: Scen 1. Sara: \"Replik 1 åäö.\".", prompt);
        Assert.Contains("Panel 2: Scen 2. Sara: \"Replik 2 åäö.\".", prompt);
        Assert.Contains("Draw ONLY these 2 panels in order.", prompt);
        Assert.Contains("Letter EXACTLY the quoted lines word for word in Swedish.", prompt);
        Assert.Contains("Each quoted line is spoken ONLY by its named speaker", prompt);
        Assert.Contains("Every person named in a panel's scene must appear in that panel, drawn exactly once.", prompt);
        Assert.Contains("never change hairstyle, hair length or color, facial features, or outfit", prompt);
        Assert.Contains("IDENTICALLY in every panel", prompt);
        Assert.Contains("appearance never changes from panel to panel", prompt);
        Assert.Contains("in EVERY panel, place the speakers left to right in the SAME order as their quoted lines", prompt);
        Assert.Contains("a reply never sits left of the line it answers", prompt);
        Assert.Contains("Environment universe: every panel's background belongs to the SAME world as the Setting above", prompt);
        Assert.Contains("never modern buildings", prompt);
        Assert.Contains("Do not add scenes, panels, or dialogue.", prompt);
    }

    [Fact]
    public async Task RenderPanelsAsync_MultiSpeakerPanel_RendersEveryQuotedLineInOrder()
    {
        var handler = new StubHandler();
        var renderer = CreateRenderer(handler);
        var comic = new ComicStrip(
            "Hej",
            [new ComicPanel("De pratar", [new ComicLine("Lena", "Hej!"), new ComicLine("Erik", "Hej då!")])],
            ["heter"],
            "De träffas.",
            [new NewWordDefinition("heter", "is called")],
            [],
            new StoryState("Lena, Erik", "Göteborg", "Kapitel 1."));

        await renderer.RenderPanelsAsync(comic, "Swedish", "romance");

        var call = Assert.Single(handler.Requests);
        using var bodyJson = JsonDocument.Parse(call.Body);
        var prompt = bodyJson.RootElement.GetProperty("prompt").GetString()!;
        Assert.Contains("shoujo manga", prompt);
        Assert.Contains("Panel 1: De pratar. Lena: \"Hej!\". Erik: \"Hej då!\".", prompt);
        Assert.Contains("Draw ONLY these 1 panels in order.", prompt);
        Assert.Contains("Letter EXACTLY the quoted lines word for word in Swedish.", prompt);
        Assert.DoesNotContain("Clothes:", prompt); // no clothes set -> line omitted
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
