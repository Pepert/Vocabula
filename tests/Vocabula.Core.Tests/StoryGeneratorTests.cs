using System.Text.Json;
using Microsoft.Extensions.Logging;
using Vocabula.Core.AI;
using Vocabula.Core.Models;

namespace Vocabula.Core.Tests;

public sealed class StoryGeneratorTests
{
    private static readonly NotebookKnowledge Knowledge = new(
        "Swedish",
        "a notebook page",
        [new VocabularyEntry("hej", "hej", "hello", "interjection", "seen on page")],
        [],
        []);

    private static readonly StoryState SampleState = new(
        "Anna (a teacher), Erik (her neighbour)",
        "Stockholm, Sweden",
        "Chapter 1: Anna and Erik met at a café.");

    private sealed class RecordingMistralClient : IMistralClient
    {
        private readonly Queue<object> _responses = new();

        public List<object> Requests { get; } = [];

        public void Enqueue(object response) => _responses.Enqueue(response);

        public Task<T> SendAsync<T>(
            object request,
            JsonSerializerOptions jsonOptions,
            string endpointPath = "v1/chat/completions",
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);

            var response = _responses.Dequeue();
            if (response is Exception exception)
            {
                throw exception;
            }

            return Task.FromResult((T)response);
        }
    }

    // The first user message (a system message precedes it since the
    // prompt review): prompt assertions always target it.
    private static string MessageContent(RecordingMistralClient client, int index = 0)
    {
        var document = JsonSerializer.SerializeToDocument(client.Requests[index]);
        return document.RootElement.GetProperty("messages")
            .EnumerateArray()
            .First(message => message.GetProperty("role").GetString() == "user")
            .GetProperty("content")
            .GetString()!;
    }

    private static GeneratedStory ValidStory(string title = "A morning in Stockholm") => new(
        title,
        "Hej! sade hon...",
        ["hej"],
        [],
        [],
        "Hon säger hej.",
        [new NewWordDefinition("sade", "said")],
        [new WordGloss("sade", "said (past of säga)")],
        SampleState);

    // "sade" is the only word outside the supplied "hej" vocabulary,
    // so this story passes the code-enforced word cap without a rewrite.
    private static GeneratedStory OverCapStory(string title) => new(
        title,
        "Banan klockan solen skiner morgonen regnet vinden.",
        ["hej"],
        [],
        [],
        "Han äter banan.",
        [new NewWordDefinition("klockan", "clock")],
        [],
        SampleState);

    [Fact]
    public async Task GenerateAsync_WithPreviousSummary_PromptsForContinuation()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", "Nora found a red envelope under the door...", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("Continue the following story with its next chapter", content);
        Assert.Contains("Story so far", content);
        Assert.Contains("Nora found a red envelope under the door...", content);
        Assert.Contains("hej", content); // the knowledge is still part of the prompt
    }

    [Fact]
    public async Task GenerateAsync_WithoutPreviousSummary_PromptsForNewStory()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("Write the first chapter of a simple beginner story", content);
        Assert.DoesNotContain("Continue the following story", content);
        Assert.DoesNotContain("Story so far", content);
    }

    [Fact]
    public async Task GenerateAsync_ReturnsGeneratedStory()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", "previous chapter summary");

        Assert.Equal("A morning in Stockholm", story.Title);
        Assert.Contains("Hej", story.Story);
        Assert.Equal("Hon säger hej.", story.Summary);
    }

    [Fact]
    public async Task GenerateAsync_SendsSystemMessageWithWriterRole()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var messages = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        var system = messages[0].GetProperty("content").GetString()!;
        Assert.Contains("story writer", system);
        Assert.Contains("JSON schema", system);
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task GenerateAsync_PromptRequestsTwoToFiveParagraphs()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("2 to 5 paragraphs", content);
        Assert.Contains("120 to 250 words", content);
        Assert.Contains("blank line", content);
        // Longer chapters must not come from padding.
        Assert.Contains("never pad with repetition", content);
    }

    [Fact]
    public async Task GenerateAsync_PromptRequiresGlossForEverySuppliedWordInStory()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("EVERY supplied-vocabulary word that appears in the story", content);
        Assert.Contains("without a gloss is an error", content);
    }

    [Fact]
    public async Task GenerateAsync_SchemaRequiresStoryState()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var schema = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema");

        Assert.Contains("storyState", schema.GetProperty("required")
            .EnumerateArray()
            .Select(required => required.GetString()));
        var state = schema.GetProperty("properties").GetProperty("storyState");
        foreach (var field in new[] { "characters", "setting", "plotSoFar", "clothes", "appearance" })
        {
            Assert.Contains(field, state.GetProperty("required")
                .EnumerateArray()
                .Select(required => required.GetString()));
            Assert.Equal("string", state.GetProperty("properties").GetProperty(field).GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task GenerateAsync_WithPreviousStoryState_IncludesItAndDemandsContinuity()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var stateJson = JsonSerializer.Serialize(SampleState);
        await generator.GenerateAsync(
            Knowledge,
            "sv",
            previousStorySummary: "Anna träffade Erik på ett café.",
            definitionLanguageName: null,
            previousStoryState: stateJson,
            cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("Story state so far (JSON):", content);
        Assert.Contains("Anna (a teacher)", content);
        Assert.Contains("CONTINUITY: continue exactly from the story state", content);
        Assert.Contains("same characters with the same traits", content);
        Assert.Contains("UPDATED storyState", content);
    }

    [Fact]
    public async Task GenerateAsync_WithoutPreviousStoryState_OmitsStateSectionButKeepsRule()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.DoesNotContain("Story state so far", content);
        // First chapter: the model must create the state from the chapter.
        Assert.Contains("If no story state is supplied (first chapter), create it", content);
    }

    [Fact]
    public async Task GenerateComicAsync_PromptAsksForFourToSixPanels_AndCarriesGenre()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateComicAsync(Knowledge, "sv", genre: "romance", cancellationToken: default);

        var content = ComicMessageContent(client);
        Assert.Contains("COMIC FORMAT: 4 to 6 panels", content);
        Assert.Contains("in the romance genre", content);
        Assert.Contains("beginner COMIC STRIP", content);
    }

    [Fact]
    public async Task GenerateComicAsync_SchemaConstrainsPanelsToFourToSix()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        var schema = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema");

        Assert.Contains("panels", schema.GetProperty("required")
            .EnumerateArray()
            .Select(required => required.GetString()));
        var panels = schema.GetProperty("properties").GetProperty("panels");
        Assert.Equal(4, panels.GetProperty("minItems").GetInt32());
        Assert.Equal(6, panels.GetProperty("maxItems").GetInt32());
        var panel = panels.GetProperty("items").GetProperty("properties");
        Assert.Contains("scene", panel.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Contains("lines", panel.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task GenerateComicAsync_VerifiesNewWordCapOnTheDialogueTranscript()
    {
        var client = new RecordingMistralClient();
        // "klockan" is outside the "hej" vocabulary and not a function word:
        // the comic passes the cap only if the transcript is what gets checked.
        client.Enqueue(new ComicStrip(
            "Kapitel",
            [new ComicPanel("🏠", [new ComicLine("Anna", "Hej! klockan.")]),
             new ComicPanel("☕", [new ComicLine("Erik", "Hej!")])],
            ["klockan"],
            "Anna säger hej.",
            [new NewWordDefinition("klockan", "the clock")],
            [],
            SampleState));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var comic = await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(["klockan"], comic.PotentiallyNewLanguage);
        var word = Assert.Single(comic.NewWords);
        Assert.Equal("klockan", word.Word);
        Assert.Equal("the clock", word.Definition);
        Assert.Equal(NewWordKinds.Ai, word.Kind);
    }

    [Fact]
    public async Task GenerateComicAsync_OneSpeakerSayingAlmostEverything_TriggersRebalanceRewrite()
    {
        var client = new RecordingMistralClient();
        // First answer: Anna says 4 of 5 lines - the rewrite must be requested.
        client.Enqueue(new ComicStrip(
            "Hej",
            [new ComicPanel("🏠", [new ComicLine("Anna", "Hej!"), new ComicLine("Anna", "Jag heter Anna.")]),
             new ComicPanel("☕", [new ComicLine("Anna", "Vill du ha kaffe?"), new ComicLine("Anna", "Jag med."),
                               new ComicLine("Erik", "Ja!")])],
            [],
            "Anna säger hej.",
            [],
            [],
            SampleState));
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var comic = await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        var second = JsonSerializer.SerializeToDocument(client.Requests[1]);
        var messages = second.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var feedback = messages.Last(m => m.GetProperty("role").GetString() == "user")
            .GetProperty("content").GetString()!;
        Assert.Contains("Rebalance", feedback);
        Assert.Contains("Anna", feedback);
        Assert.Single(comic.Panels);
    }

    [Fact]
    public async Task GenerateComicAsync_BalancedSpeakers_NoRewriteRequested()
    {
        var client = new RecordingMistralClient();
        // "heter" and "erik" are outside the "hej" vocabulary: they must be
        // declared in newWords, otherwise the claim-completeness rule (not
        // the speaker balance) would trigger the rewrite this test excludes.
        client.Enqueue(new ComicStrip(
            "Hej",
            [new ComicPanel("🏠", [new ComicLine("Anna", "Hej!"), new ComicLine("Erik", "Hej!")]),
             new ComicPanel("☕", [new ComicLine("Anna", "Vad heter du?"), new ComicLine("Erik", "Erik.")])],
            [],
            "Anna och Erik säger hej.",
            [new NewWordDefinition("heter", "is called"), new NewWordDefinition("erik", "Erik (name)")],
            [],
            SampleState));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task GenerateAsync_UndeclaredNewWord_TriggersRewriteNamingTheWord()
    {
        var client = new RecordingMistralClient();
        // "sade" is used in the text but not declared in newWords: the
        // reader would see a blue underline with the placeholder dash
        // instead of a translation, so a rewrite must be requested.
        client.Enqueue(ValidStory() with { NewWords = [] });
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        var retry = JsonSerializer.SerializeToDocument(client.Requests[1])
            .RootElement.GetProperty("messages");
        var feedback = retry[retry.GetArrayLength() - 1].GetProperty("content").GetString()!;
        Assert.Contains("UNDECLARED WORDS", feedback);
        Assert.Contains("sade", feedback);
        Assert.Equal(["sade"], story.PotentiallyNewLanguage);
    }

    [Fact]
    public async Task GenerateComicAsync_UndeclaredNewWord_TriggersRewriteNamingTheWord()
    {
        var client = new RecordingMistralClient();
        // Balanced speakers, within the cap, vocabulary used - the only
        // failing rule is the undeclared "klockan".
        client.Enqueue(new ComicStrip(
            "Kapitel",
            [new ComicPanel("🏠", [new ComicLine("Anna", "Hej! klockan."), new ComicLine("Erik", "Hej!")])],
            [],
            "Anna säger hej.",
            [],
            [],
            SampleState));
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        var retry = JsonSerializer.SerializeToDocument(client.Requests[1])
            .RootElement.GetProperty("messages");
        var feedback = retry[retry.GetArrayLength() - 1].GetProperty("content").GetString()!;
        Assert.Contains("UNDECLARED WORDS", feedback);
        Assert.Contains("klockan", feedback);
    }

    [Fact]
    public async Task Generate_CapsMaxTokens_SoLargeAnswersWithinTheAlbTimeout()
    {
        // Without a cap, mistral-large runs away on full chapter prompts
        // (measured 56 s vs 9-13 s capped) and the request 504s.
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-large-latest");
        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);
        var storyRequest = JsonSerializer.SerializeToDocument(client.Requests[0]).RootElement;
        Assert.Equal(4096, storyRequest.GetProperty("max_tokens").GetInt32());

        var comicClient = new RecordingMistralClient();
        comicClient.Enqueue(ComicSample());
        var comicGenerator = new StoryGenerator(comicClient, "mistral-large-latest");
        await comicGenerator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);
        var comicRequest = JsonSerializer.SerializeToDocument(comicClient.Requests[0]).RootElement;
        Assert.Equal(6144, comicRequest.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task GenerateComicAsync_MalformedJsonAnswer_RetriesWithRecoveryNudge()
    {
        var client = new RecordingMistralClient();
        // First answer arrives truncated/malformed (as mistral-large used to
        // produce under its reasoning budget): the generator must not fail,
        // it asks once more for the complete JSON.
        client.Enqueue(new System.Text.Json.JsonException("truncated"));
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var comic = await generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        var second = JsonSerializer.SerializeToDocument(client.Requests[1]);
        var lastUser = second.RootElement.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "user")
            .GetProperty("content").GetString()!;
        Assert.Contains("COMPLETE JSON", lastUser);
        Assert.Single(comic.Panels);
    }

    [Fact]
    public async Task GenerateAsync_EmptyStory_RetriesThenFailsAsRetryable()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "   " });
        client.Enqueue(ValidStory() with { Story = "" });
        client.Enqueue(ValidStory() with { Story = "  " });
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        // MaxRewrites = 2: three empty answers exhaust the retries and the
        // generator throws JsonException, which the controller maps to a
        // retryable 503 - never the ArgumentException 500 seen in prod.
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(
            () => generator.GenerateAsync(Knowledge, "sv", cancellationToken: default));
        Assert.Equal(3, client.Requests.Count);
    }

    [Fact]
    public async Task GenerateAsync_EmptyStoryThenValid_RetriesAndSucceeds()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "" });
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        Assert.False(string.IsNullOrWhiteSpace(story.Story));
    }

    [Fact]
    public async Task GenerateComicAsync_EmptyTranscript_FailsAsRetryableNot500()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ComicSample() with { Panels = [] });
        client.Enqueue(ComicSample() with { Panels = [] });
        client.Enqueue(ComicSample() with { Panels = [] });
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(
            () => generator.GenerateComicAsync(Knowledge, "sv", cancellationToken: default));
        Assert.Equal(3, client.Requests.Count);
    }

    private static ComicStrip ComicSample() => new(
        "Hej",
        [new ComicPanel("🏠", [new ComicLine("Anna", "Hej!")])],
        [],
        "Anna säger hej.",
        [],
        [],
        SampleState);

    // The first user message (a system message precedes it): prompt assertions target it.
    private static string ComicMessageContent(RecordingMistralClient client)
    {
        var document = JsonSerializer.SerializeToDocument(client.Requests[0]);
        return document.RootElement.GetProperty("messages")
            .EnumerateArray()
            .First(message => message.GetProperty("role").GetString() == "user")
            .GetProperty("content")
            .GetString()!;
    }

    [Fact]
    public async Task GenerateAsync_PromptIncludesGenreConstraint()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", genre: "horror", cancellationToken: default);

        var content = MessageContent(client);
        Assert.Contains("GENRE: write this chapter in the horror genre", content);
    }

    [Fact]
    public async Task GenerateAsync_WithoutGenre_DefaultsToComedy()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Contains("in the comedy genre", MessageContent(client));
    }

    [Fact]
    public async Task GenerateAsync_KnowledgePayloadIsSlim()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        // Term, base form and part of speech go in; meaning/evidence are
        // display data and stay in the DB, keeping the payload small.
        Assert.Contains("hej", content);
        Assert.Contains("interjection", content);
        Assert.DoesNotContain("hello", content);
        Assert.DoesNotContain("seen on page", content);
    }

    [Fact]
    public async Task GenerateAsync_AcquiredVocabularyIsWindowed()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "word1 word2 word3 word4 word5. Hej!" });
        var generator = new StoryGenerator(client, "mistral-medium-latest");
        var manyTerms = Enumerable.Range(1, 200).Select(i => $"word{i}").ToList();

        await generator.GenerateAsync(Knowledge, "sv", acquiredVocabulary: manyTerms, cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("word1", content);
        Assert.DoesNotContain("word200", content);
    }

    [Fact]
    public async Task GenerateAsync_LowVocabUsage_TriggersRewriteListingUnusedWords()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "Ja. Det är fint." });
        client.Enqueue(ValidStory() with { Story = "Kaffe, läkare, pojkvän, Solna och Örebro. Hej!" });
        var generator = new StoryGenerator(client, "mistral-medium-latest");
        var acquired = new[] { "kaffe", "läkare", "pojkvän", "Solna", "Örebro" };

        await generator.GenerateAsync(Knowledge, "sv", acquiredVocabulary: acquired, cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        var second = JsonSerializer.SerializeToDocument(client.Requests[1]);
        var lastUser = second.RootElement.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "user")
            .GetProperty("content").GetString()!;
        Assert.Contains("VOCABULARY USE", lastUser);
        Assert.Contains("coherence and natural speech come FIRST", lastUser);
        Assert.Contains("kaffe", lastUser);
    }

    [Fact]
    public async Task GenerateAsync_SufficientVocabUsage_NoExtraRewrite()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "Kaffe, läkare, pojkvän, Solna och Örebro." });
        var generator = new StoryGenerator(client, "mistral-medium-latest");
        var acquired = new[] { "kaffe", "läkare", "pojkvän", "Solna", "Örebro" };

        await generator.GenerateAsync(Knowledge, "sv", acquiredVocabulary: acquired, cancellationToken: default);

        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task GenerateAsync_PromptRequiresVocabUsageButPrioritizesNaturalness()
    {
        Assert.Contains("VOCABULARY USE", DefaultPrompts.Get(PromptKeys.StoryConstraints));
        Assert.Contains("Coherence and natural speech come FIRST", DefaultPrompts.Get(PromptKeys.StoryConstraints));
        Assert.Contains("VOCABULARY USE", DefaultPrompts.Get(PromptKeys.ComicConstraints));
    }

    [Fact]
    public async Task GenerateAsync_PromptLimitMatchesTheCodeEnforcedCap()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        // The prompt cap must equal the code cap: the template carries the
        // {maxNewWords} placeholder, filled from StoryWordChecker.
        Assert.Contains($"AT MOST {StoryWordChecker.MaxNewWordsPerChapter} words", content);
        Assert.DoesNotContain("{maxNewWords}", content);
        Assert.Contains("{maxNewWords}", DefaultPrompts.Get(PromptKeys.StoryConstraints));
        Assert.Contains("{maxNewWords}", DefaultPrompts.Get(PromptKeys.ComicConstraints));
        Assert.Contains("Use ONLY the vocabulary and grammar supplied", content);
        // The model must self-check the count instead of exceeding the cap.
        Assert.Contains("rewrite the chapter", content);
        // New words need learner-friendly definitions.
        Assert.Contains("short English definition", content);
    }

    [Fact]
    public async Task GenerateAsync_DefinitionsFollowTheDefinitionLanguage()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", definitionLanguageName: "French", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("short French definition", content);
        Assert.Contains("word-level French gloss", content);
        Assert.DoesNotContain("English definition", content);
    }

    [Fact]
    public async Task GenerateAsync_DefinitionLanguageDefaultsToEnglish()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", definitionLanguageName: null, cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("short English definition", content);
        Assert.Contains("word-level English gloss", content);
    }

    [Fact]
    public async Task GenerateAsync_PromptRequiresChapterTitleInTargetLanguage()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("Write the title of THIS chapter in Swedish", content);
        Assert.Contains("never in another language", content);
    }

    [Fact]
    public async Task GenerateAsync_PromptPutsDialogueLinesOnSeparateLines()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("put every spoken line on its own line", content);
        Assert.Contains("em dash", content);
    }

    [Fact]
    public async Task GenerateAsync_PromptLimitsEmojiToOne()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("at most one emoji", content);
    }

    [Fact]
    public async Task GenerateAsync_PromptRequestsChapterRecapInSummary()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("recapping what happened in this chapter", content);
    }

    [Fact]
    public async Task GenerateAsync_SummaryIsWrittenInTargetLanguageLevel()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("1 to 3 short sentences in Swedish", content);
        Assert.Contains("learner's level", content);
    }

    [Fact]
    public async Task GenerateAsync_SchemaRequiresSummaryField()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var schema = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema");

        Assert.Contains("summary", schema.GetProperty("required")
            .EnumerateArray()
            .Select(required => required.GetString()));
        Assert.Equal("string", schema.GetProperty("properties")
            .GetProperty("summary")
            .GetProperty("type")
            .GetString());
    }

    [Fact]
    public async Task GenerateAsync_SchemaRequiresNewWordsWithDefinitions()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var schema = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema");

        Assert.Contains("newWords", schema.GetProperty("required")
            .EnumerateArray()
            .Select(required => required.GetString()));

        var newWords = schema.GetProperty("properties").GetProperty("newWords");
        Assert.Equal("array", newWords.GetProperty("type").GetString());
        var wordItem = newWords.GetProperty("items");
        Assert.Equal("string", wordItem.GetProperty("properties").GetProperty("word").GetProperty("type").GetString());
        Assert.Equal("string", wordItem.GetProperty("properties").GetProperty("definition").GetProperty("type").GetString());
    }

    [Fact]
    public async Task GenerateAsync_WithAcquiredKnowledge_IncludesItInPrompt()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory() with { Story = "Hus, katt, springer. Hej!" });
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(
            Knowledge,
            targetLanguageCode: "sv",
            previousStorySummary: null,
            acquiredVocabulary: ["hus", "katt", "springer"],
            acquiredGrammar: ["present tense"],
            cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("already acquired", content);
        Assert.Contains("hus", content);
        Assert.Contains("katt", content);
        Assert.Contains("springer", content);
        Assert.Contains("present tense", content);
    }

    [Fact]
    public async Task GenerateAsync_WithoutAcquiredKnowledge_OmitsAcquiredSection()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.DoesNotContain("already acquired", content);
    }

    [Fact]
    public async Task GenerateAsync_CompliantChapter_SingleCallAndComputedNewWords()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Single(client.Requests);
        // The word check result replaces whatever the model claimed: only
        // "sade" is outside the "hej" vocabulary (hon is a function word).
        Assert.Equal(["sade"], story.PotentiallyNewLanguage);
        Assert.Equal(["sade"], story.NewWords.Select(entry => entry.Word));
        Assert.Equal("said", story.NewWords[0].Definition);
    }

    [Fact]
    public async Task GenerateAsync_DropsClaimsNotPresentInTheStory()
    {
        // Claims are verified against the text: words that are not in the
        // story are dropped. Every computed new word must be declared
        // (claim completeness), so the fixture declares them all plus one
        // fantasy claim that must not survive.
        var client = new RecordingMistralClient();
        client.Enqueue(new GeneratedStory(
            "En dag",
            "Hej! Katten bananer solen.",
            ["hej"],
            [],
            [],
            "Katten säger hej.",
            [
                new NewWordDefinition("katten", "the cat"),
                new NewWordDefinition("bananer", "bananas"),
                new NewWordDefinition("solen", "the sun"),
                new NewWordDefinition("fiende", "enemy") // fantasy claim: not in the story
            ],
            [new WordGloss("katten", "the cat")],
            SampleState));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        // Computed new words (used for the cap): all words outside "hej".
        Assert.Equal(["katten", "bananer", "solen"], story.PotentiallyNewLanguage);
        // Displayed words: the declared claims that appear in the text.
        Assert.Equal(3, story.NewWords.Count);
        Assert.DoesNotContain(story.NewWords, word => word.Word == "fiende");
        var bananer = story.NewWords.Single(word => word.Word == "bananer");
        Assert.Equal("bananas", bananer.Definition);
        Assert.Equal(NewWordKinds.Ai, bananer.Kind); // story-introduced vocabulary
    }

    [Fact]
    public async Task GenerateAsync_RecapWordsDoNotCountAgainstTheCap()
    {
        // The previous chapter's recap whitelists its words, so recurring
        // characters (Anna) are neither counted as new vocabulary nor retried.
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory("Anna kommer"));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(
            Knowledge,
            targetLanguageCode: "sv",
            previousStorySummary: "Anna säger hej. Hon bor i Solna.",
            cancellationToken: default);

        Assert.Single(client.Requests); // no rewrite necessary
        // "säger" and "hon" are whitelisted by the recap.
        Assert.Equal(["sade"], story.PotentiallyNewLanguage);
    }

    [Fact]
    public async Task GenerateAsync_PromptExcludesProperNounsFromNewWords()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var content = MessageContent(client);

        Assert.Contains("Never list proper nouns", content);
        Assert.Contains("reuse the same character names", content);
        Assert.Contains("Every word of a supplied entry of up to 4 words counts as known", content);
        Assert.Contains("longer entries are sentence patterns to imitate", content);
        // Claims must be exhaustive: no unclaimed unknown words.
        Assert.Contains("There are no unimportant words", content);
        // Word-level glosses for notebook vocabulary beat phrase translations.
        Assert.Contains("word-level English gloss", content);
        Assert.Contains("never the notebook's full phrase translation", content);
    }

    [Fact]
    public async Task GenerateAsync_SchemaRequiresWordGlosses()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        var schema = JsonSerializer.SerializeToDocument(client.Requests[0])
            .RootElement
            .GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema");

        Assert.Contains("wordGlosses", schema.GetProperty("required")
            .EnumerateArray()
            .Select(required => required.GetString()));
        var glossItem = schema.GetProperty("properties").GetProperty("wordGlosses").GetProperty("items");
        Assert.Equal("string", glossItem.GetProperty("properties").GetProperty("word").GetProperty("type").GetString());
        Assert.Equal("string", glossItem.GetProperty("properties").GetProperty("gloss").GetProperty("type").GetString());
    }

    [Fact]
    public async Task GenerateAsync_DropsClaimsOfWordsInsideKnownPhrases()
    {
        // Knowing "Vad heter du?" means "heter" is known: the model may
        // still claim it, but the word checker whitelists it and the
        // claim is dropped from the words shown to the learner. The one
        // genuinely new word ("erik") is declared, as claim completeness
        // requires.
        var client = new RecordingMistralClient();
        client.Enqueue(new GeneratedStory(
            "Vad heter du?",
            "Vad heter du? Jag heter Erik! Hej!",
            ["hej"],
            [],
            [],
            "Erik frågar.",
            [new NewWordDefinition("heter", "is called"), new NewWordDefinition("erik", "Erik (name)")],
            [],
            SampleState));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(
            Knowledge,
            targetLanguageCode: "sv",
            previousStorySummary: null,
            acquiredVocabulary: ["Vad heter du?"],
            cancellationToken: default);

        Assert.Equal(["erik"], story.PotentiallyNewLanguage);
        var erik = Assert.Single(story.NewWords);
        Assert.Equal("erik", erik.Word);
        Assert.DoesNotContain(story.NewWords, word => word.Word == "heter");
    }

    [Fact]
    public async Task GenerateAsync_DefinitionCaseInsensitiveMatch()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(new GeneratedStory(
            "En dag",
            "Hej! Solen skiner.",
            ["hej"],
            [],
            [],
            "Solen skiner.",
            [new NewWordDefinition("Solen", "the sun"), new NewWordDefinition("skiner", "shines")],
            [new WordGloss("solen", "the sun")],
            SampleState));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        // The capitalized claim "Solen" matches the computed lowercase
        // token and keeps its definition.
        var solen = story.NewWords.Single(word => word.Word.ToLowerInvariant() == "solen");
        Assert.Equal("the sun", solen.Definition);
    }

    [Fact]
    public async Task GenerateAsync_OverCapChapter_IsRewrittenWithFeedback()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(OverCapStory("Kapitel ett"));
        client.Enqueue(ValidStory("Kapitel ett, bättre"));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        // The retry request replays the first attempt as an assistant
        // message, then points at the exact words that broke the cap.
        // (messages: system, user, assistant, user)
        Assert.Equal(2, client.Requests.Count);
        var retry = JsonSerializer.SerializeToDocument(client.Requests[1])
            .RootElement
            .GetProperty("messages");
        Assert.Equal(4, retry.GetArrayLength());
        Assert.Equal("system", retry[0].GetProperty("role").GetString());
        Assert.Equal("assistant", retry[2].GetProperty("role").GetString());
        Assert.Contains("Kapitel ett", retry[2].GetProperty("content").GetString());

        var feedback = retry[3].GetProperty("content").GetString()!;
        Assert.Equal("user", retry[3].GetProperty("role").GetString());
        Assert.Contains("klockan", feedback);
        Assert.Contains("morgonen", feedback);
        // Rewrites must not shrink the chapter into a few lines.
        Assert.Contains("2 to 5 paragraphs", feedback);
        Assert.Contains("do not shorten", feedback);

        Assert.Equal("Kapitel ett, bättre", story.Title);
        Assert.Equal(["sade"], story.PotentiallyNewLanguage);
    }

    [Fact]
    public async Task GenerateAsync_RepeatedlyOverCap_ReturnsLatestChapterAfterMaxRetries()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(OverCapStory("Overlimit chapter one"));
        client.Enqueue(OverCapStory("Overlimit chapter two"));
        client.Enqueue(OverCapStory("Overlimit chapter three"));
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        // Initial attempt plus two rewrites, then give up gracefully.
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal("Overlimit chapter three", story.Title);
        ConfirmThenRewrite(client.Requests[1], firstOffending: "Overlimit chapter one");
        ConfirmThenRewrite(client.Requests[2], firstOffending: "Overlimit chapter two");
    }


    [Fact]
    public async Task GenerateAsync_InjectsGenreBeatForTheChapterNumber()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", genre: "romance", chapterNumber: 4, cancellationToken: default);

        var content = MessageContent(client);
        Assert.Contains("STORY BEAT for chapter 4:", content);
        Assert.Contains("first kiss", content);
        Assert.Contains("story state always wins", content);
    }

    [Fact]
    public async Task GenerateAsync_ChapterBeyondTheSheet_UsesDefaultBeat()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", genre: "horror", chapterNumber: 12, cancellationToken: default);

        var content = MessageContent(client);
        Assert.Contains("STORY BEAT for chapter 12:", content);
        Assert.Contains("never repeat the same scare", content);
    }

    [Fact]
    public async Task GenerateAsync_WithoutChapterNumber_InjectsNoBeat()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(Knowledge, "sv", genre: "comedy", cancellationToken: default);

        Assert.DoesNotContain("STORY BEAT", MessageContent(client));
    }

    [Fact]
    public async Task GenerateComicAsync_InjectsBeatAndLineLengthCap()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ComicSample());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateComicAsync(Knowledge, "sv", genre: "adventure", chapterNumber: 7, cancellationToken: default);

        var content = ComicMessageContent(client);
        Assert.Contains("STORY BEAT for chapter 7:", content);
        Assert.Contains("separated or trapped", content);
        Assert.Contains("at most 8 words", content);
    }


    [Fact]
    public async Task GenerateAsync_ChapterRepeatingPreviousContent_TriggersLoopRewrite()
    {
        var client = new RecordingMistralClient();
        var repeated = ValidStory();
        client.Enqueue(repeated);
        client.Enqueue(repeated);
        client.Enqueue(repeated); // initial attempt + MaxRewrites
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        // The previous chapter has exactly the content the model returns:
        // the loop detector must fire and ask for a rewrite.
        await generator.GenerateAsync(
            Knowledge, "sv",
            previousStorySummary: "Recap.",
            previousChapterContent: repeated.Story,
            cancellationToken: default);

        Assert.Equal(3, client.Requests.Count); // initial + 2 rewrites, then accepted
        var lastUser = JsonSerializer.SerializeToDocument(client.Requests[1])
            .RootElement.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "user")
            .GetProperty("content").GetString()!;
        Assert.Contains("repeats the previous chapter", lastUser);
        Assert.Contains("RESOLVE", lastUser);
    }

    [Fact]
    public async Task GenerateAsync_NewContent_NoLoopRewrite()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        var generator = new StoryGenerator(client, "mistral-medium-latest");

        await generator.GenerateAsync(
            Knowledge, "sv",
            previousStorySummary: "Something completely different happened.",
            previousChapterContent: "Annan text helt och hållet med andra ord här.",
            cancellationToken: default);

        Assert.Single(client.Requests);
    }


    [Fact]
    public async Task GenerateAsync_ConsistencyCheckPasses_AcceptsAfterCheck()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        client.Enqueue(new ConsistencyReport(true, []));
        var generator = new StoryGenerator(client, "mistral-medium-latest", consistencyModel: "mistral-small-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(2, client.Requests.Count); // generation + check
        Assert.Equal("A morning in Stockholm", story.Title);
        // The check runs on the small model with a JSON schema.
        var checkRequest = JsonSerializer.SerializeToDocument(client.Requests[1]);
        Assert.Equal("mistral-small-latest", checkRequest.RootElement.GetProperty("model").GetString());
        Assert.Contains("quality checker", checkRequest.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task GenerateAsync_ConsistencyCheckFlagsIssue_RewritesWithIssues()
    {
        var client = new RecordingMistralClient();
        client.Enqueue(ValidStory());
        client.Enqueue(new ConsistencyReport(false, ["age conflict: 13 then 14 years old"]));
        client.Enqueue(ValidStory("Fixed chapter"));
        client.Enqueue(new ConsistencyReport(true, []));
        var generator = new StoryGenerator(client, "mistral-medium-latest", consistencyModel: "mistral-small-latest");

        var story = await generator.GenerateAsync(Knowledge, "sv", cancellationToken: default);

        Assert.Equal(4, client.Requests.Count); // gen + check + gen + check
        Assert.Equal("Fixed chapter", story.Title);
        var rewrite = JsonSerializer.SerializeToDocument(client.Requests[2])
            .RootElement.GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "user")
            .GetProperty("content").GetString()!;
        Assert.Contains("age conflict: 13 then 14 years old", rewrite);
    }

    private sealed class CaptureLogger : ILogger<StoryGenerator>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task GenerateAsync_LogsRewriteReasonsPerAttempt()
    {
        var client = new RecordingMistralClient();
        var logger = new CaptureLogger();
        client.Enqueue(OverCapStory("Kapitel ett"));
        client.Enqueue(ValidStory("Kapitel zwei"));
        var generator = new StoryGenerator(client, "mistral-medium-latest", logger: logger);

        await generator.GenerateAsync(Knowledge, "sv", chapterNumber: 7, cancellationToken: default);

        Assert.Equal(2, client.Requests.Count);
        Assert.Contains(logger.Messages, m => m.Contains("Chapter 7") && m.Contains("attempt 1") && m.Contains("rewrite") && m.Contains("over-cap"));
        Assert.Contains(logger.Messages, m => m.Contains("attempt 2") && m.Contains("accepted"));
    }

    [Fact]
    public async Task GenerateAsync_LogsFallbackAcceptWhenRewritesExhausted()
    {
        var client = new RecordingMistralClient();
        var logger = new CaptureLogger();
        client.Enqueue(OverCapStory("one"));
        client.Enqueue(OverCapStory("two"));
        client.Enqueue(OverCapStory("three"));
        var generator = new StoryGenerator(client, "mistral-medium-latest", logger: logger);

        await generator.GenerateAsync(Knowledge, "sv", chapterNumber: 3, cancellationToken: default);

        Assert.Equal(3, client.Requests.Count);
        Assert.Contains(logger.Messages, m => m.Contains("accepted-fallback") && m.Contains("over-cap"));
    }

    private static void ConfirmThenRewrite(object request, string firstOffending)
    {
        // The attempt that broke the cap is replayed as the assistant message.
        var messages = JsonSerializer.SerializeToDocument(request)
            .RootElement
            .GetProperty("messages");
        Assert.Contains(firstOffending, messages[messages.GetArrayLength() - 2]
            .GetProperty("content")
            .GetString());
    }
}
