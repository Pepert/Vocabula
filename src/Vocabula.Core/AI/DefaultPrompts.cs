namespace Vocabula.Core.AI;

/// <summary>
/// Built-in prompt templates, seeded into prompt_templates as version 1 and
/// used as the fallback when the DB has no active row for a key. {placeholder}
/// slots are filled by <see cref="PromptFill"/>; request data (vocabulary JSON,
/// story state, ...) is assembled in code and passed as values.
/// </summary>
public static class DefaultPrompts
{
    private static readonly IReadOnlyDictionary<string, string> All = new Dictionary<string, string>
    {
        [PromptKeys.StorySchema] = """
{
  "type": "object",
  "additionalProperties": false,
  "required": ["title", "story", "usedVocabulary", "usedGrammarPoints", "potentiallyNewLanguage", "summary", "newWords", "wordGlosses", "storyState"],
  "properties": {
    "title": { "type": "string" },
    "story": { "type": "string" },
    "usedVocabulary": { "type": "array", "items": { "type": "string" } },
    "usedGrammarPoints": { "type": "array", "items": { "type": "string" } },
    "potentiallyNewLanguage": { "type": "array", "items": { "type": "string" } },
    "summary": { "type": "string" },
    "newWords": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["word", "definition"],
        "properties": {
          "word": { "type": "string" },
          "definition": { "type": "string" }
        }
      }
    },
    "wordGlosses": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["word", "gloss"],
        "properties": {
          "word": { "type": "string" },
          "gloss": { "type": "string" }
        }
      }
    },
    "storyState": {
      "type": "object",
      "additionalProperties": false,
      "required": ["characters", "setting", "plotSoFar", "clothes", "appearance"],
      "properties": {
        "characters": { "type": "string" },
        "setting": { "type": "string" },
        "plotSoFar": { "type": "string" },
        "clothes": { "type": "string" },
        "appearance": { "type": "string" }
      }
    }
  }
}
""",
        [PromptKeys.ComicSchema] = """
{
  "type": "object",
  "additionalProperties": false,
  "required": ["title", "panels", "potentiallyNewLanguage", "summary", "newWords", "wordGlosses", "storyState"],
  "properties": {
    "title": { "type": "string" },
    "panels": {
      "type": "array",
      "minItems": 4,
      "maxItems": 6,
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["scene", "lines"],
        "properties": {
          "scene": { "type": "string" },
          "lines": {
            "type": "array",
            "items": {
              "type": "object",
              "additionalProperties": false,
              "required": ["speaker", "text"],
              "properties": {
                "speaker": { "type": "string" },
                "text": { "type": "string" }
              }
            }
          }
        }
      }
    },
    "potentiallyNewLanguage": { "type": "array", "items": { "type": "string" } },
    "summary": { "type": "string" },
    "newWords": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["word", "definition"],
        "properties": {
          "word": { "type": "string" },
          "definition": { "type": "string" }
        }
      }
    },
    "wordGlosses": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["word", "gloss"],
        "properties": {
          "word": { "type": "string" },
          "gloss": { "type": "string" }
        }
      }
    },
    "storyState": {
      "type": "object",
      "additionalProperties": false,
      "required": ["characters", "setting", "plotSoFar", "clothes", "appearance"],
      "properties": {
        "characters": { "type": "string" },
        "setting": { "type": "string" },
        "plotSoFar": { "type": "string" },
        "clothes": { "type": "string" },
        "appearance": { "type": "string" }
      }
    }
  }
}
""",
        [PromptKeys.Beats("comedy")] = """
1: The main character gets a silly goal or problem (win a contest, find a lost thing, fix something broken).
2: The first attempt fails in a funny way.
3: A friend tries to help but makes everything worse.
4: Everything goes wrong at once - the funniest disaster yet.
5: A small win that creates an even bigger problem.
6: The problem peaks; the character thinks it is all over.
7: A clever or lucky idea appears out of nowhere.
8: The plan is ready - but someone spoils it at the last moment.
9: The plan works, but not at all as expected.
10: Happy ending with a joke, and a hint of a new problem.
default: Resolve the running gag, FOLLOW UP on the previous chapter's unresolved action or cliffhanger, and escalate to a NEW funny situation (a new character, a new place, or a bigger mess) - never repeat the same scene, never repeat the previous closing line, never introduce random objects - ending on a fresh cliffhanger.
""",
        [PromptKeys.Beats("adventure")] = """
1: The hero discovers something mysterious (a map, a message, a strange object).
2: The quest begins; the first obstacle blocks the road.
3: A new companion joins the journey.
4: The first real danger - they barely escape.
5: They reach a new place and learn an important secret.
6: Something is stolen or broken; the trail of the antagonist appears.
7: The group is separated or trapped.
8: Someone makes a brave choice or sacrifice.
9: The final confrontation with the antagonist begins.
10: Victory - and a new mystery hints at the next adventure.
default: Resolve the current obstacle, FOLLOW UP on the previous chapter's unresolved action or cliffhanger, and reveal the next step of the quest (a new clue, a new place, or the antagonist's next move) - never repeat the same obstacle, never repeat the previous closing line, never introduce random objects - ending on a fresh cliffhanger.
""",
        [PromptKeys.Beats("horror")] = """
1: Something small but scary happens (a strange sound, a shadow, a missing object).
2: The characters investigate and find a clue.
3: Things get stranger - objects move or change at night.
4: The characters are separated against their will.
5: One character makes a frightening discovery.
6: They try to leave, but the way out is gone.
7: One character is locked in or trapped.
8: They find out what the ghost or creature wants.
9: The final scare - escape seems impossible.
10: The antagonist is revealed and outsmarted; relief - but one last strange sound...
default: Resolve the current scare, FOLLOW UP on the previous chapter's unresolved action or cliffhanger, and reveal something NEW about the creature or the place - never repeat the same scare, never repeat the previous closing line, never introduce random objects - ending on a fresh, stronger cliffhanger.
""",
        [PromptKeys.Beats("romance")] = """
1: Two characters meet - a first spark or a funny first impression.
2: They spend time together; trust grows in small moments.
3: A first misunderstanding or a moment of jealousy.
4: The first kiss - or almost: interrupted at the perfect moment.
5: A date or a secret shared; they grow closer.
6: A small conflict - feelings are hurt.
7: Almost: a moment that nearly becomes more, then stops.
8: The misunderstanding deepens; one of them thinks it is over.
9: A sincere apology or confession - the grand gesture.
10: A new character appears and flirts with one of them - the couple's future is suddenly unsure.
default: FOLLOW UP on the previous chapter's unresolved action or cliffhanger, then a NEW romantic development between the main characters (a look, a touch, a confession, a jealousy moment) - never repeat the same argument, never repeat the previous closing line, never introduce random objects - ending on a fresh cliffhanger.
""",
        [PromptKeys.ConsistencyCheck] = """
You are a strict quality checker for a beginner language-learning story written in {targetLanguage}. You receive the generated chapter as JSON and the story state.
Report ONLY real problems: (1) internal contradictions (a number, name or fact that conflicts within the chapter), (2) contradictions with the story state, (3) wrong or unnatural grammar in {targetLanguage} for a beginner (wrong conjugation, wrong gender agreement, odd word choice), (4) implausible or absurd events (an object containing another object, an action with no setup in the story state, a random object appearing for no reason), (5) missing diacritics: any word in {targetLanguage} written without its required accents or special letters (Spanish á é í ó ú ñ ¿ ¡, French é è à ù ç, Swedish å ä ö - "Como" instead of "Cómo" is an issue), (6) an action, chase, question or event introduced but never followed up or resolved within the chapter, (7) a chapter ending that just shrugs or repeats a cliché instead of moving the plot.
Do not report style preferences. Reply with JSON only, matching the supplied schema: {"ok": true, "issues": []} when the chapter is fine, otherwise {"ok": false, "issues": ["...", ...]}.
Chapter: {chapterJson}
Story state: {storyState}
""",
        [PromptKeys.StorySystem] = """
You are Vocabula's story writer. You write one chapter at a time of an ongoing beginner-level story in the language the learner is studying, using only the vocabulary and grammar supplied for that learner. You always answer with the supplied JSON schema, exactly and nothing else.
""",
        [PromptKeys.StoryMalformedFeedback] = """
Your previous answer was not valid JSON (it was cut off or malformed). Return the COMPLETE JSON object now - every required field filled in, nothing before the opening brace and nothing after the closing brace.
""",
        [PromptKeys.ExtractSchema] = """
{
  "type": "object",
  "additionalProperties": false,
  "required": ["targetLanguage", "sourceSummary", "vocabulary", "grammarPoints", "uncertainItems"],
  "properties": {
    "targetLanguage": { "type": "string" },
    "sourceSummary": { "type": "string" },
    "tenseInventory": { "type": "array", "items": { "type": "string" } },
    "vocabulary": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["term", "baseForm", "meaning", "partOfSpeech", "evidence"],
        "properties": {
          "term": { "type": "string" },
          "baseForm": { "type": "string" },
          "meaning": { "type": "string" },
          "partOfSpeech": { "type": "string" },
          "evidence": { "type": "string" },
          "entryKind": { "type": "string", "enum": ["word", "pattern"] },
          "gender": { "type": "string" },
          "tense": { "type": "string" }
        }
      }
    },
    "grammarPoints": {
      "type": "array",
      "items": {
        "type": "object",
        "additionalProperties": false,
        "required": ["name", "explanation", "examples"],
        "properties": {
          "name": { "type": "string" },
          "explanation": { "type": "string" },
          "examples": { "type": "array", "items": { "type": "string" } }
        }
      }
    },
    "uncertainItems": { "type": "array", "items": { "type": "string" } }
  }
}
""",
        [PromptKeys.StoryConstraints] = """
STRICT CONSTRAINTS: 1. Write at beginner level with short, simple sentences. 2. LENGTH: write the chapter as 2 to 5 paragraphs separated by a blank line, roughly 120 to 250 words in total. Aim for 3 or 4 paragraphs; the more vocabulary is supplied below, the longer the chapter may be, and with very little vocabulary 2 paragraphs are enough. Every paragraph must move the story forward — never pad with repetition. 3. Write the title of THIS chapter in {targetLanguage} (never in another language), maximum 4 words, favouring words from the supplied vocabulary. 4. Use ONLY the vocabulary and grammar supplied below, plus the basic function words needed to form sentences. 5. You may use AT MOST {maxNewWords} words that are not in the supplied lists. Count them before answering: if you find more than {maxNewWords}, rewrite the chapter with simpler wording instead of answering. List every such word in potentiallyNewLanguage. 6. If the chapter contains dialogue, put every spoken line on its own line, starting with an em dash followed by a space (example: — Hej, säger Anna.). 7. Include at most one emoji in the chapter. 8. Do not claim an item was used unless it appears in the story. 9. Write in the summary field 1 to 3 short sentences in {targetLanguage} at the learner's level, recapping what happened in this chapter, so the next chapter can continue the story. 10. Never list proper nouns (people's names, place names) in newWords or potentiallyNewLanguage — they are not vocabulary to learn; reuse the same character names as earlier chapters. Every word of a supplied entry of up to 4 words counts as known (knowing 'Vad heter du?' means 'heter' is known); longer entries are sentence patterns to imitate - their words still count as new unless known separately. There are no unimportant words: every word of the story that is not in the supplied lists and not a proper noun must appear in potentiallyNewLanguage and newWords, with no exception — even words that look basic or international. Every entry in newWords is a content word that appears in the story and is not already known, with a short {definitionLanguage} definition a beginner can understand. 11. In wordGlosses, give a short word-level {definitionLanguage} gloss for EVERY supplied-vocabulary word that appears in the story (example: bor -> live; Solna -> Solna, an area of Stockholm). A supplied word that appears in the story without a gloss is an error — always include it. The gloss is for the single word, never the notebook's full phrase translation. 12. CONTINUITY: continue exactly from the story state below — same characters with the same traits, same setting, no contradictions with earlier chapters (a dog never becomes a human, nobody orders a drink they cannot have). If no story state is supplied (first chapter), create it from this chapter. In storyState.clothes, describe what each character wears (example: 'Lena: a blue sweater and jeans. Erik: a black jacket.') - set it in the first chapter and NEVER change it in later chapters unless the plot explicitly requires new clothes. In storyState.appearance, describe each character precisely and completely: hair color + exact length + style, face shape, eye color, build, and one distinguishing mark (example: 'Lena: long brown hair in a ponytail, green eyes, slim. Erik: short black hair, brown eyes, tall.'). Set it in the first chapter and NEVER change any detail - not hair length, not hair color, not face. Return the UPDATED storyState (characters, setting, plotSoFar including this chapter, and the unchanged clothes) in the storyState field. 13. GENRE: write this chapter in the {genre} genre (adventure = an exciting quest, horror = suspenseful and a little scary, comedy = light and funny, romance = tender and warm). Keep the beginner level and every other constraint. 14. SPELLING: always write correct {targetLanguage} spelling with ALL its diacritics (Spanish á é í ó ú ñ ¿ ¡, French é è à ù ç, Swedish å ä ö, Italian à è ì ò ù) - never drop an accent: never write "Como" for "Cómo", "ests" for "estás", "t" for "tú". 15. VOCABULARY USE: weave as many of the supplied vocabulary items into the plot as you naturally can - at least 5 content words (not greetings or function words). Coherence and natural speech come FIRST: never force a word that breaks the story or sounds unnatural. 16. SETTING UNIVERSE: the story stays inside the setting declared in the story state for the whole chapter - scenes may move within it (a door leads to another room of the SAME castle), but never jump to a different world or era (no castle to modern hotel).


""",
        [PromptKeys.StoryUser] = """
{continuation}{targetLanguage}.
{constraints}{previousSummarySection}{storyStateSection}{beatSection}{acquiredSection}Approved notebook knowledge (words: term, base form, part of speech; grammar: name, explanation, examples):
{knowledgeJson}
""",
        [PromptKeys.ComicConstraints] = """
STRICT CONSTRAINTS: 1. Write at beginner level with short, simple sentences in the dialogue. 2. COMIC FORMAT: 4 to 6 panels. Each panel has a scene and lines. The scene is ONE short narration sentence in {targetLanguage} at beginner level, using ONLY the supplied vocabulary, describing what happens in that panel - the app displays it as a caption between the panels, so write real narration, not a label. Each line is a speaker (a character name from the story state) and their spoken text. Every panel must move the story forward - never pad with repetition. Every line must be a logical, in-character reply to what was just said, in CORRECT {targetLanguage} grammar (for example in Swedish 'Han heter...' answers 'Vad heter du?' from the other person - never 'Jag heter han'). Check every line for logic and grammar before answering. Alternate speakers naturally: each line is the logical reply of the right character, and no single character may speak more than half of all lines in the strip. Keep every line short - at most 8 words - so the lettering stays readable in the drawn panels. 3. Write the title of THIS chapter in {targetLanguage}, maximum 4 words, favouring words from the supplied vocabulary. 4. Use ONLY the vocabulary and grammar supplied below, plus the basic function words needed to form sentences. 5. You may use AT MOST {maxNewWords} words that are not in the supplied lists across ALL panels; Count them before answering: if you find more than {maxNewWords}, rewrite with simpler wording instead of answering. List every such word in potentiallyNewLanguage - an unknown word that is NOT listed is a critical error. 6. Do not claim an item was used unless it appears in a line. 7. Write in the summary field 1 to 3 short sentences in {targetLanguage} at the learner's level, recapping what happened in this chapter, so the next chapter can continue the story. 8. Never list proper nouns (people's names, place names) in newWords or potentiallyNewLanguage; reuse the same character names as the story state. Every word of a supplied entry of up to 4 words counts as known; longer entries are sentence patterns to imitate - their words still count as new unless known separately. There are no unimportant words: every word of the dialogue that is not in the supplied lists and not a proper noun must appear in potentiallyNewLanguage and newWords, with no exception. Every entry in newWords is a content word that appears in a line and is not already known, with a short {definitionLanguage} definition a beginner can understand. 9. In wordGlosses, give a short word-level {definitionLanguage} gloss for EVERY supplied-vocabulary word that appears in the dialogue. A supplied word that appears without a gloss is an error - always include it. The gloss is for the single word, never the notebook's full phrase translation. 10. CONTINUITY: continue exactly from the story state below - same characters with the same traits, same setting, no contradictions with earlier chapters. If no story state is supplied (first chapter), create it from this chapter. In storyState.clothes, describe what each character wears (example: 'Lena: a blue sweater and jeans. Erik: a black jacket.') - set it in the first chapter and NEVER change it in later chapters unless the plot explicitly requires new clothes. In storyState.appearance, describe each character precisely and completely: hair color + exact length + style, face shape, eye color, build, and one distinguishing mark (example: 'Lena: long brown hair in a ponytail, green eyes, slim. Erik: short black hair, brown eyes, tall.'). Set it in the first chapter and NEVER change any detail - not hair length, not hair color, not face. Return the UPDATED storyState (characters, setting, plotSoFar including this chapter, and the unchanged clothes). 11. GENRE: write this chapter in the {genre} genre (adventure = an exciting quest, horror = suspenseful and a little scary, comedy = light and funny, romance = tender and warm). Keep the beginner level and every other constraint. 12. ENDING AND FOLLOW-UP: every panel must follow up on the previous panel's last action or question, and the strip must end on an action or a plot-moving question - never on a shrug, a bare exclamation of surprise, or a repeated cliché phrase. 13. SPELLING: always write correct {targetLanguage} spelling with ALL its diacritics (Spanish á é í ó ú ñ ¿ ¡, French é è à ù ç, Swedish å ä ö, Italian à è ì ò ù) - never drop an accent: never write "Como" for "Cómo", "ests" for "estás", "t" for "tú". 14. VOCABULARY USE: weave as many of the supplied vocabulary items into the dialogue and scenes as you naturally can - at least 5 content words (not greetings or function words). Coherence and natural speech come FIRST: never force a word that breaks the story or sounds unnatural. 15. SETTING UNIVERSE: the story stays inside the setting declared in the story state for the whole strip - panels may move within it (a door leads to another room of the SAME castle), but never jump to a different world or era (no castle to modern hotel).


""",
        [PromptKeys.ComicUser] = """
{continuation}{targetLanguage}.
{constraints}{previousSummarySection}{storyStateSection}{beatSection}{acquiredSection}Approved notebook knowledge (words: term, base form, part of speech; grammar: name, explanation, examples):
{knowledgeJson}
""",
        [PromptKeys.StoryRewriteFeedback] = """
Your chapter uses more than {maxNewWords} words that are not in the supplied lists: {newWords}. Rewrite the chapter with the same constraints and the same JSON output format, replacing these words with supplied vocabulary wherever possible. Keep the same story and the same summary, and keep the requested length (2 to 5 paragraphs) — do not shorten the chapter.
""",
        [PromptKeys.ExtractUser] = """
Analyze this language-learning notebook page. {languageContext}If the page is clearly NOT written in the target language, return EMPTY vocabulary and grammarPoints and put every item in uncertainItems - never mix languages in one profile. Extract only vocabulary and grammar supported by visible evidence. Preserve the studied-language spelling. Give meanings and explanations in {definitionLanguage}. Put unreadable or ambiguous content in uncertainItems instead of guessing. Classify each vocabulary entry: entryKind "word" for one content word (noun, verb, adjective, adverb) with its baseForm, partOfSpeech, gender for nouns in gendered languages, and tense for verb forms; entryKind "pattern" for a sentence or phrase to imitate (full text as term, baseForm = its main content word). Never store a sentence of 5+ words as a "word" entry: decompose it into word entries plus one pattern entry. Also fill tenseInventory with every tense or mood visibly studied on the page (for example ["present", "passe compose"]). Return JSON matching the supplied schema.
""",
    };

    public static string Get(string key) =>
        All.TryGetValue(key, out var content)
            ? content
            : throw new KeyNotFoundException($"No default prompt for key '{key}'.");
}

/// <summary>Serves the built-in defaults; used in tests/CLI and as fallback.</summary>
public sealed class DefaultPromptStore : IPromptStore
{
    public static readonly DefaultPromptStore Instance = new();

    public Task<string> GetAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(DefaultPrompts.Get(key));
}
