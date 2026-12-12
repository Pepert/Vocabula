using System.Text.Json;
using Vocabula.Core.Models;

namespace Vocabula.Core.AI;

public sealed class NotebookKnowledgeExtractor : INotebookKnowledgeExtractor
{
    private readonly IMistralClient _mistralClient;
    private readonly string _visionModel;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly IPromptStore _prompts;

    public NotebookKnowledgeExtractor(IMistralClient mistralClient, string visionModel, IPromptStore? prompts = null)
    {
        ArgumentNullException.ThrowIfNull(mistralClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(visionModel);

        _mistralClient = mistralClient;
        _visionModel = visionModel;
        _prompts = prompts ?? DefaultPromptStore.Instance;
    }

    // The extractor uses the chat/completions vision API: the image and the
    // structured-output schema go in a single chat message. Mistral's OCR
    // API (v1/ocr) returns transcribed text and cannot produce structured
    // knowledge; routing there sent chat bodies to a non-existent endpoint
    // ("v1/documents/process") and failed with 404.
    public async Task<NotebookKnowledge> ExtractAsync(
        Stream image,
        string mediaType,
        string? expectedLanguageName = null,
        string? definitionLanguageName = null,
        CancellationToken cancellationToken = default)
    {
        var imageDataUri = LocalImage.ToDataUri(image, mediaType);

        // Definitions and explanations follow the account's UI language,
        // defaulting to English.
        var definitionLanguage = string.IsNullOrWhiteSpace(definitionLanguageName)
            ? "English"
            : definitionLanguageName;

        // Knowing which language the learner studies keeps extraction anchored:
        // handwriting that is unreadable or not written in that language lands
        // in uncertainItems instead of becoming vocabulary in the wrong tongue.
        var languageContext = string.IsNullOrEmpty(expectedLanguageName)
            ? ""
            : "The notebook teaches " + expectedLanguageName + "; treat any page that is "
              + "clearly not written in it as uncertain. ";

        var userTemplate = await _prompts.GetAsync(PromptKeys.ExtractUser, cancellationToken);
        var userText = PromptFill.Fill(userTemplate, new Dictionary<string, string>
        {
            ["languageContext"] = languageContext,
            ["definitionLanguage"] = definitionLanguage
        });
        var knowledgeSchema = await _prompts.GetAsync(PromptKeys.ExtractSchema, cancellationToken);

        var request = new
        {
            model = _visionModel,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            text = userText
                        },
                        new
                        {
                            type = "image_url",
                            image_url = imageDataUri
                        }
                    }
                }
            },
            temperature = 0,
            response_format = StructuredOutput("notebook_knowledge", knowledgeSchema)
        };

        return await _mistralClient.SendAsync<NotebookKnowledge>(request, JsonOptions, "v1/chat/completions", cancellationToken);
    }

    private static object StructuredOutput(string name, string schema)
    {
        return new
        {
            type = "json_schema",
            json_schema = new
            {
                name,
                strict = true,
                schema = JsonSerializer.Deserialize<JsonElement>(schema)
            }
        };
    }
}
