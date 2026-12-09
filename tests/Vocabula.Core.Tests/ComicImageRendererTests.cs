using System.Net;
using System.Text;
using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

public sealed class ComicImageRendererTests
{
    private static ComicStrip SampleComic(int panels) => new(
        "Hej",
        Enumerable.Range(0, panels)
            .Select(i => new ComicPanel(
                $"Scen {i + 1}",
                [new ComicLine("Sara", $"Rad {i + 1}: vad heter du?"), new ComicLine("Jenny", "Hej!")]))
            .ToList(),
        ["heter"],
        "Sammanfattning.",
        [new NewWordDefinition("heter", "is called")],
        [new WordGloss("hej", "hello")],
        new StoryState("Sara, Jenny", "Stockholm", "Chapter 1."));

    [Fact]
    public async Task RenderPanelsAsync_GeneratesOneImagePerPanel_InReadingOrder()
    {
        var handler = new RoutingHandler();
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest", publicHttpClient: httpClient);

        var panels = await renderer.RenderPanelsAsync(SampleComic(4), "Swedish", "comedy");

        // One image per panel, in reading order, each a valid image.
        Assert.Equal(4, panels.Count);
        Assert.All(panels, image => Assert.True(image.Length > 8));

        // One style-reference conversation + one per panel, one image
        // download each, and no agent creation (not available on every
        // organization).
        Assert.Equal(0, handler.Count("POST", "v1/agents"));
        Assert.Equal(5, handler.Count("POST", "v1/conversations"));
        Assert.Equal(5, handler.Count("GET", "panel-"));

        var conversationBodies = handler.Bodies.Where(b => b.Path == "v1/conversations").ToList();
        Assert.All(conversationBodies, b => Assert.Contains("image_generation", b.Body));
        Assert.All(conversationBodies, b => Assert.Contains("mistral-medium-latest", b.Body));

        // The reference image request has no dialogue; every panel request
        // carries the exact dialogue, the language, and the reference image.
        var panelBodies = conversationBodies.Where(b => b.Body.Contains("vad heter du")).ToList();
        Assert.Equal(4, panelBodies.Count);
        Assert.Single(conversationBodies, b => !b.Body.Contains("vad heter du"));
        Assert.All(panelBodies, b => Assert.Contains("Swedish", b.Body));
        Assert.All(panelBodies, b => Assert.Contains("image_url", b.Body));
        Assert.All(panelBodies, b => Assert.Contains("data:image/", b.Body));
        Assert.Contains("Rad 1: vad heter du?", panelBodies[0].Body);
        Assert.Contains("Rad 4: vad heter du?", panelBodies[3].Body);
        Assert.All(panelBodies, b => Assert.Contains("EXACTLY", b.Body));
        Assert.All(panelBodies, b => Assert.Contains("one speech bubble per line", b.Body));
    }

    [Fact]
    public async Task RenderPanelsAsync_ToolFileChunkForm_DownloadsViaFilesApi()
    {
        var handler = new RoutingHandler { UseToolFileChunks = true };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest", publicHttpClient: httpClient);

        var panels = await renderer.RenderPanelsAsync(SampleComic(2), "Swedish", null);

        Assert.Equal(2, panels.Count);
        // Reference image + 2 panels all download via the files API.
        Assert.Equal(3, handler.Count("GET", "v1/files/"));
    }

    [Fact]
    public async Task RenderPanelsAsync_ConversationAlwaysFailing_Throws()
    {
        var handler = new RoutingHandler { ConversationsStatus = HttpStatusCode.InternalServerError };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest", publicHttpClient: httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => renderer.RenderPanelsAsync(SampleComic(2), "Swedish", null));
        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);

        // The style-reference call fails after two attempts (one retry).
        Assert.Equal(2, handler.Count("POST", "v1/conversations"));
    }

    [Fact]
    public async Task RenderPanelsAsync_NoImageInResponse_Throws()
    {
        var handler = new RoutingHandler { EmptyConversation = true };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest", publicHttpClient: httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(2), "Swedish", null));
    }

    private sealed record RecordedRequest(string Method, string Path, string Body);

    /// <summary>
    /// Routes Mistral API calls: conversations (returning a generated image
    /// per call, either as a markdown link or a tool_file chunk) and image
    /// downloads (serving a small fixed PNG).
    /// </summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private int _conversationCount;

        public HttpStatusCode ConversationsStatus { get; set; } = HttpStatusCode.OK;
        public bool EmptyConversation { get; set; }
        public bool UseToolFileChunks { get; set; }

        public List<RecordedRequest> Bodies { get; } = [];

        public int Count(string method, string pathPrefix) =>
            Bodies.Count(b => b.Method == method && b.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var body = request.Content == null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(new RecordedRequest(request.Method.Method, path, body));
            }

            if (request.Method == HttpMethod.Post && path == "v1/conversations")
            {
                if (ConversationsStatus != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(ConversationsStatus)
                    {
                        Content = new StringContent("{\"error\":\"boom\"}", Encoding.UTF8, "application/json")
                    };
                }

                if (EmptyConversation)
                {
                    return Json("""{"conversation_id":"conv-1","outputs":[]}""");
                }

                var n = Interlocked.Increment(ref _conversationCount);
                string outputs;
                if (UseToolFileChunks)
                {
                    outputs = $$"""[{"role":"assistant","content":[{"type":"text","text":"Here is the panel."},{"type":"tool_file","file_id":"file-{{n}}","file_name":"panel.png"}]}]""";
                }
                else
                {
                    outputs = $$"""[{"role":"assistant","content":"Here you go:\n\n![panel](https://files.test/panel-{{n}}.jpg)"}]""";
                }
                return Json($$"""{"conversation_id":"conv-1","outputs":{{outputs}}}""");
            }

            if (request.Method == HttpMethod.Get &&
                (path.StartsWith("v1/files/", StringComparison.Ordinal) || path.StartsWith("panel-", StringComparison.Ordinal)))
            {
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

        // 1x1 blue PNG.
        private static readonly byte[] TinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    }
}
