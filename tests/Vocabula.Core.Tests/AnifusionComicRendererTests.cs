using System.Net;
using System.Text;
using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

public sealed class AnifusionComicRendererTests
{
    private static ComicStrip SampleComic() => new(
        "Hej",
        [new ComicPanel("Caféet", [new ComicLine("Sara", "Hej! Vad heter du?"), new ComicLine("Erik", "Jag heter Erik.")]),
         new ComicPanel("Parken", [new ComicLine("Erik", "Var bor du?")])],
        ["heter"],
        "De träffas.",
        [new NewWordDefinition("heter", "is called")],
        [],
        new StoryState("Sara, Erik", "Stockholm", "Chapter 1."));

    [Fact]
    public async Task RenderPanelsAsync_SendsWholeScriptAsOnePage_AndDownloadsImagesInOrder()
    {
        var handler = new RoutingHandler();
        using var apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.anifusion.ai/") };
        using var publicClient = new HttpClient(handler);
        var renderer = new AnifusionComicRenderer(apiClient, "anifusion-key", publicHttpClient: publicClient);

        var images = await renderer.RenderPanelsAsync(SampleComic(), "Swedish", "comedy");

        Assert.Equal(2, images.Count);
        Assert.All(images, image => Assert.True(image.Length > 0));

        var pageCall = handler.Bodies.Single(b => b.Method == "POST").Body;
        Assert.Contains("Bearer anifusion-key", handler.Bodies.Single(b => b.Method == "POST").Authorization);
        Assert.Contains("webtoon", pageCall);
        Assert.Contains("Swedish", pageCall);
        Assert.Contains("Sara, Erik", pageCall);
        // The full script goes in one request - panels, scenes AND dialogue.
        Assert.Contains("Caf", pageCall); // é is JSON-escaped in the body
        Assert.Contains("Hej! Vad heter du?", pageCall);
        Assert.Contains("Jag heter Erik.", pageCall);
        Assert.Equal(2, handler.Count("GET", "img-"));
    }

    [Fact]
    public async Task RenderPanelsAsync_TransientError_RetriesOnce()
    {
        var handler = new RoutingHandler { FailFirst = true };
        using var apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.anifusion.ai/") };
        using var publicClient = new HttpClient(handler);
        var renderer = new AnifusionComicRenderer(apiClient, "anifusion-key", publicHttpClient: publicClient);

        var images = await renderer.RenderPanelsAsync(SampleComic(), "Swedish", null);

        Assert.Equal(2, images.Count);
        Assert.Equal(2, handler.Count("POST", "v1/comics/pages"));
    }

    [Fact]
    public async Task RenderPanelsAsync_NoImages_Throws()
    {
        var handler = new RoutingHandler { Empty = true };
        using var apiClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.anifusion.ai/") };
        using var publicClient = new HttpClient(handler);
        var renderer = new AnifusionComicRenderer(apiClient, "anifusion-key", publicHttpClient: publicClient);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(), "Swedish", null));
    }

    private sealed record RecordedRequest(string Method, string Path, string Body, string? Authorization);

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private int _imageCount;

        public bool FailFirst { get; set; }
        public bool Empty { get; set; }

        public List<RecordedRequest> Bodies { get; } = [];

        public int Count(string method, string pathPrefix) =>
            Bodies.Count(b => b.Method == method && b.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var auth = request.Headers.Authorization?.ToString();
            lock (Bodies)
            {
                Bodies.Add(new RecordedRequest(request.Method.Method, path, body, auth));
            }

            if (request.Method == HttpMethod.Post && path == "v1/comics/pages")
            {
                if (FailFirst)
                {
                    FailFirst = false;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{\"error\":\"boom\"}", Encoding.UTF8, "application/json")
                    };
                }

                if (Empty)
                {
                    return Json("{\"images\":[]}");
                }

                return Json("""{"images":[{"url":"https://files.test/img-1.png"},{"url":"https://files.test/img-2.png"}]}""");
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("img-", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _imageCount);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(TinyPng)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        private static readonly byte[] TinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    }
}
