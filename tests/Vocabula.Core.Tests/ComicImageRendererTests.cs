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
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest");

        var panels = await renderer.RenderPanelsAsync(SampleComic(4), "Swedish", "comedy");

        // One PNG per panel, in reading order, each a valid PNG.
        Assert.Equal(4, panels.Count);
        Assert.All(panels, png =>
        {
            Assert.True(png.Length > 8);
            Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png.Take(4).ToArray());
        });

        // One agent created and reused, one conversation per panel, one
        // file download per panel.
        Assert.Equal(1, handler.Count("POST", "v1/agents"));
        Assert.Equal(4, handler.Count("POST", "v1/conversations"));
        Assert.Equal(4, handler.Count("GET", "v1/files/"));

        // The agent carries the image_generation tool.
        var agentBody = handler.Bodies.Single(b => b.Path == "v1/agents");
        Assert.Contains("image_generation", agentBody.Body);

        // Every panel prompt carries its exact dialogue and the language.
        var conversationBodies = handler.Bodies.Where(b => b.Path == "v1/conversations").ToList();
        Assert.Equal(4, conversationBodies.Count);
        Assert.All(conversationBodies, b => Assert.Contains("Swedish", b.Body));
        Assert.Contains("Rad 1: vad heter du?", conversationBodies[0].Body);
        Assert.Contains("Rad 4: vad heter du?", conversationBodies[3].Body);
        Assert.All(conversationBodies, b => Assert.Contains("EXACTLY", b.Body));
    }

    [Fact]
    public async Task RenderPanelsAsync_ConversationAlwaysFailing_Throws()
    {
        var handler = new RoutingHandler { ConversationsStatus = HttpStatusCode.InternalServerError };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest");

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => renderer.RenderPanelsAsync(SampleComic(2), "Swedish", null));
        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);

        // Two attempts per panel (one retry), panels in parallel.
        Assert.Equal(4, handler.Count("POST", "v1/conversations"));
    }

    [Fact]
    public async Task RenderPanelsAsync_NoImageInResponse_Throws()
    {
        var handler = new RoutingHandler { EmptyConversation = true };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.mistral.ai/")
        };
        var renderer = new ComicImageRenderer(httpClient, "test-key", "mistral-medium-latest");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => renderer.RenderPanelsAsync(SampleComic(2), "Swedish", null));
    }

    private sealed record RecordedRequest(string Method, string Path, string Body);

    /// <summary>
    /// Routes Mistral API calls: agent creation, conversations (returning a
    /// tool_file reference per call) and file downloads (serving a small
    /// generated PNG).
    /// </summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private int _conversationCount;

        public HttpStatusCode ConversationsStatus { get; set; } = HttpStatusCode.OK;
        public bool EmptyConversation { get; set; }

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

            if (request.Method == HttpMethod.Post && path == "v1/agents")
            {
                return Json("{\"id\":\"ag-test\"}");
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

                var fileId = $"file-{Interlocked.Increment(ref _conversationCount)}";
                var outputs = EmptyConversation
                    ? "[]"
                    : $$"""[{"role":"assistant","content":[{"type":"text","text":"Here is the panel."},{"type":"tool_file","file_id":"{{fileId}}","file_name":"panel.png"}]}]""";
                return Json($$"""{"conversation_id":"conv-1","outputs":{{outputs}}}""");
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("v1/files/", StringComparison.Ordinal))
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
