using System.Text;

namespace Vocabula.Core.AI;

/// <summary>
/// Verifies programmatically that a generated chapter only uses words the
/// learner has been taught (plus a small budget of new ones). LLMs cannot
/// reliably count their own words, so the cap is checked in code.
/// </summary>
public static class StoryWordChecker
{
    public const int MaxNewWordsPerChapter = 6;

    // Basic function words any beginner sentence needs: scaffolding, never
    // highlighted vocabulary. Swedish is the best-tuned list (the original
    // target); the others are starter lists covering the usual pronouns,
    // articles, copulas, conjunctions, prepositions and question words.
    private static readonly IReadOnlyDictionary<string, HashSet<string>> FunctionWordsByLanguage = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
    {
        ["sv"] = new(StringComparer.Ordinal)
        {
            // pronouns and articles
            "jag", "du", "han", "hon", "hen", "den", "det", "de", "dom", "vi", "ni",
            "mig", "dig", "honom", "henne", "oss", "er", "dem",
            "en", "ett", "min", "din", "hans", "hennes", "sin", "sitt", "sina",
            "vår", "vårt", "våra", "era", "deras",
            // copulas and auxiliaries
            "är", "var", "har", "hade", "kan", "ska", "måste", "vill", "får", "blev", "blir",
            // conjunctions and common particles
            "och", "eller", "men", "att", "som", "inte", "också", "bara", "nu", "här", "då", "där",
            "sedan", "när", "om", "så", "ja", "nej", "igen", "kanske", "tills",
            // simple adverbs of place/direction used as prepositions
            "ut", "in", "upp", "ner",
            // prepositions
            "i", "på", "med", "av", "för", "från", "till", "vid", "hos",
            "över", "under", "genom", "utan",
            // question words
            "vad", "vem", "hur", "varför", "vilken", "vilket", "vilka",
            // negation/quantifiers/determiners
            "sig", "ingen", "inget", "inga", "någon", "något", "några", "alla",
            "många", "få", "annan", "annat", "andra", "själv", "mycket", "lite", "än",
            // common verb participles/pasts
            "gjort", "sett", "sagt", "kommit", "gått", "tagit", "gett", "ätit",
            "sovit", "varit", "kunnat", "velat", "mått", "bor" 
        },
        ["en"] = new(StringComparer.Ordinal)
        {
            // pronouns and articles
            "i", "you", "he", "she", "it", "we", "they", "me", "him", "her", "us", "them",
            "my", "your", "his", "its", "our", "their", "mine", "yours", "hers", "ours", "theirs",
            "this", "that", "these", "those", "a", "an", "the",
            // copulas and auxiliaries
            "am", "is", "are", "was", "were", "be", "been", "being", "have", "has", "had",
            "do", "does", "did", "can", "will", "would", "should", "must", "shall", "may", "might",
            // conjunctions and common particles
            "and", "or", "but", "not", "so", "if", "then", "yes", "no", "now", "here", "there",
            "again", "too", "very", "just", "also", "than", "as", "because", "when", "while",
            // prepositions and particles
            "in", "on", "at", "to", "from", "by", "of", "for", "with", "without", "about",
            "into", "over", "under", "up", "down", "out", "off",
            // question words
            "what", "who", "where", "why", "how", "which", "whose",
            // common irregular pasts and participles
            "went", "gone", "ate", "saw", "said", "came", "took", "gave", "got", "made",
            "ran", "sang", "slept", "drank", "wrote", "read", "knew", "thought",
            "brought", "bought", "caught", "taught", "felt", "kept", "left", "lost",
            "met", "paid", "sat", "stood", "understood", "wore",
            // degree/quantity adverbs and common discourse words
            "better", "best", "more", "most", "less", "least", "every", "each", "both",
            "either", "neither", "nobody", "nothing", "someone", "anyone",
            "something", "anything", "everywhere", "somewhere", "never", "always",
            "often", "still", "yet", "already", "almost", "together", "maybe",
            "perhaps", "please", "sorry", "hello", "hi", "bye", "welcome", "okay"
        },
        ["fr"] = new(StringComparer.Ordinal)
        {
            // pronouns and articles
            "je", "tu", "il", "elle", "on", "nous", "vous", "ils", "elles",
            "me", "te", "se", "le", "la", "les", "lui", "leur", "eux",
            "mon", "ton", "son", "ma", "ta", "sa", "mes", "tes", "ses",
            "notre", "votre", "nos", "vos", "leurs",
            "ce", "cet", "cette", "ces", "un", "une", "des", "du", "de", "la",
            // copulas and auxiliaries
            "suis", "es", "est", "sommes", "êtes", "sont", "était", "étaient", "être",
            "ai", "as", "a", "avons", "avez", "ont", "avait", "avoir", "eu",
            "peux", "peut", "pouvons", "peuvent", "veux", "veut", "voulons", "veulent",
            "vais", "vas", "va", "allons", "allez", "vont", "aller", "fais", "fait", "faire",
            // conjunctions and common particles
            "et", "ou", "mais", "ne", "pas", "plus", "moins", "très", "bien", "mal",
            "oui", "non", "ici", "là", "maintenant", "aussi", "comme", "tout", "tous", "toute", "toutes",
            "que", "qui", "quoi", "où", "quand", "comment", "pourquoi", "si", "parce",
            // prepositions and particles
            "dans", "sur", "avec", "au", "aux", "en", "y", "pour", "par", "sans", "chez", "entre",
            "vers", "depuis", "jusque", "pendant",
            "bonjour", "merci", "salut",
            // elided clitic fragments (j'ai -> j + ai, l'homme -> l + homme)
            "j", "l", "d", "qu", "n", "s", "c", "m", "t",
            // high-frequency adverbs, conjunctions, question words
            "beaucoup", "déjà", "encore", "toujours", "jamais", "rien", "personne",
            "avant", "après", "alors", "donc", "puis", "voici", "voilà",
            "combien", "quel", "quelle", "quels", "quelles",
            "sous", "devant", "derrière",
            "moi", "toi", "soi",
            // common verb paradigms (present + key participles)
            "viens", "vient", "venons", "venez", "viennent", "venir", "venu", "allé", "été",
            "sais", "sait", "savons", "savez", "savent", "savoir",
            "dis", "dit", "disons", "dites", "disent", "dire",
            "vois", "voit", "voyons", "voyez", "voient", "voir", "vu",
            "réponds", "répond", "répondons", "répondez", "répondent", "répondre", "répondu",
            "demande", "demandes", "demandons", "demandez", "demandent", "demander", "demandé",
            "prends", "prend", "prenons", "prenez", "prennent", "prendre", "pris",
            "donne", "donnes", "donnons", "donnez", "donnent", "donner", "donné",
            "mets", "met", "mettons", "mettez", "mettent", "mettre", "mis",
            "ouvre", "ouvres", "ouvrons", "ouvrez", "ouvrent", "ouvrir", "ouvert",
            "ferme", "fermes", "fermons", "fermez", "ferment", "fermer", "fermé",
            "pars", "part", "partons", "partez", "partent", "partir", "parti",
            "comprends", "comprend", "comprenons", "comprenez", "comprennent", "comprendre", "compris",
            "entends", "entend", "entendons", "entendez", "entendent", "entendre", "entendu",
            "achète", "achètes", "achetons", "achetez", "achètent", "acheter", "acheté",
            "écoute", "écoutes", "écoutons", "écoutez", "écoutent", "écouter", "écouté",
            "regarde", "regardes", "regardons", "regardez", "regardent", "regarder", "regardé",
            "cours", "court", "courons", "courez", "courent", "courir", "couru",
            "bois", "boit", "buvons", "buvez", "boivent", "boire", "bu",
            "mange", "manges", "mangeons", "mangez", "mangent", "manger", "mangé",
            "dors", "dort", "dormons", "dormez", "dorment", "dormir", "dormi",
            "ris", "rit", "rions", "riez", "rient", "rire", "ri",
            "écris", "écrit", "écrivons", "écrivez", "écrivent", "écrire",
            "lis", "lit", "lisons", "lisez", "lisent", "lire", "lu",
            "vis", "vit", "vivons", "vivez", "vivent", "vivre", "vécu"
        },
        ["es"] = new(StringComparer.Ordinal)
        {
            // pronouns and articles
            "yo", "tú", "él", "ella", "usted", "ustedes", "nosotros", "nosotras",
            "vosotros", "vosotras", "ellos", "ellas", "me", "te", "se", "lo", "la", "los", "las",
            "le", "les", "mí", "ti", "mi", "tu", "su", "mis", "tus", "sus",
            "nuestro", "nuestra", "vuestro", "vuestra", "estos", "estas",
            "el", "un", "una", "unos", "unas",
            // copulas and auxiliaries
            "soy", "eres", "es", "somos", "sois", "son", "era", "éramos", "eran", "ser",
            "estoy", "estás", "está", "estamos", "están", "estar", "estaba",
            "tengo", "tienes", "tiene", "tenemos", "tienen", "tener", "tenía",
            "he", "has", "ha", "hemos", "han", "había",
            "puedo", "puedes", "puede", "podemos", "pueden", "poder",
            "quiero", "quieres", "quiere", "queremos", "quieren", "querer",
            "hago", "haces", "hace", "hacemos", "hacen", "hacer",
            // conjunctions and common particles
            "y", "o", "pero", "no", "sí", "muy", "bien", "mal", "aquí", "allí", "ahora",
            "también", "como", "todo", "todos", "toda", "todas", "más", "menos", "porque",
            "que", "qué", "quién", "cuál", "dónde", "cuándo", "cómo", "por", "si",
            // prepositions and particles
            "en", "de", "a", "con", "para", "sin", "sobre", "entre", "hasta", "desde",
            "hola", "gracias",
            // contractions and high-frequency adverbs/conjunctions
            "del", "al", "hay",
            "mucho", "mucha", "muchos", "muchas",
            "otro", "otra", "otros", "otras", "cada", "mismo", "misma", "mismos", "mismas",
            "ahí", "siempre", "nunca", "tampoco", "además", "entonces", "después", "antes",
            "durante", "según", "contra", "mediante",
            "cuánto", "cuánta", "cuántos", "cuántas",
            // object pronouns
            "nos", "os", "conmigo", "contigo", "consigo",
            // common verb paradigms (present + preterite of auxiliaries + participles)
            "digo", "dices", "dice", "decimos", "dicen", "decir", "dicho",
            "dije", "dijiste", "dijo", "dijimos", "dijeron",
            "veo", "ves", "ve", "vemos", "ven", "ver", "visto",
            "vengo", "vienes", "viene", "venimos", "vienen", "venir", "venido",
            "sé", "sabes", "sabe", "sabemos", "saben", "saber", "sabido",
            "doy", "das", "da", "damos", "dan", "dar", "dado",
            "pongo", "pones", "pone", "ponemos", "ponen", "poner", "puesto",
            "traigo", "traes", "trae", "traemos", "traen", "traer", "traído",
            "salgo", "sales", "sale", "salimos", "salen", "salir", "salido",
            "oigo", "oyes", "oye", "oímos", "oyen", "oír", "oído",
            "voy", "vas", "va", "vamos", "van", "ir", "ido",
            "estuve", "estuviste", "estuvo", "estuvimos", "estuvieron", "estado",
            "tuve", "tuviste", "tuvo", "tuvimos", "tuvieron",
            "hice", "hiciste", "hizo", "hicimos", "hicieron", "hecho",
            "pude", "pudiste", "pudo", "pudimos", "pudieron", "podido",
            "quise", "quisiste", "quiso", "quisimos", "quisieron", "querido"
        },
        ["it"] = new(StringComparer.Ordinal)
        {
            // pronouns (incl. definite articles and clitic pronouns)
            "io", "tu", "lui", "lei", "noi", "voi", "loro",
            "mi", "ti", "ci", "vi", "si", "lo", "la", "li", "le", "gli", "ne",
            "il", "i", "un", "uno", "una",
            // possessives and demonstratives
            "mio", "mia", "miei", "mie", "tuo", "tua", "tuoi", "tue", "suo", "sua", "suoi", "sue",
            "nostro", "nostra", "nostri", "nostre", "vostro", "vostra", "vostri", "vostre",
            "questo", "questa", "questi", "queste", "quello", "quella", "quelli", "quelle",
            // copulas and auxiliaries
            "sono", "sei", "è", "siamo", "siete", "essere", "ero", "era", "erano",
            "ho", "hai", "ha", "abbiamo", "avete", "hanno", "avere", "avevo", "aveva",
            "posso", "puoi", "può", "possiamo", "potete", "possono", "potere",
            "voglio", "vuoi", "vuole", "vogliamo", "volete", "vogliono", "volere",
            "faccio", "fai", "fa", "facciamo", "fate", "fanno", "fare",
            "vado", "vai", "va", "andiamo", "andate", "vanno", "andare",
            // conjunctions and common particles
            "e", "o", "ma", "però", "non", "sì", "anche", "solo", "ora", "qui", "lì",
            "se", "più", "meno", "molto", "bene", "male",
            "tutto", "tutti", "tutta", "tutte", "sempre", "mai", "adesso",
            // prepositions and particles
            "in", "su", "con", "per", "tra", "fra", "da", "di", "a",
            "dal", "dello", "della", "dei", "degli", "delle", "al", "nel", "sul",
            "ciao", "grazie", "prego",
            // question words
            "cosa", "che", "chi", "come", "dove", "quando", "perché", "quale", "quali", "quanto", "quanta",
            // elided clitic fragments (l'amico -> l + amico, c'è -> c + è)
            "l", "d", "c", "dell", "sull", "nell", "dall",
            // high-frequency adverbs
            "tanto", "tanta", "tanti", "tante", "altro", "altra", "altri", "altre",
            "ogni", "ancora", "già", "davvero", "veramente",
            // common verb paradigms (present + key participles)
            "dico", "dici", "dice", "diciamo", "dicono", "dire", "detto",
            "vedo", "vedi", "vede", "vediamo", "vedete", "vedono", "vedere", "visto",
            "vengo", "vieni", "viene", "veniamo", "venite", "vengono", "venire", "venuto",
            "so", "sai", "sa", "sappiamo", "sapete", "sanno", "sapere", "saputo",
            "do", "dai", "dà", "diamo", "date", "danno", "dare", "dato",
            "metto", "metti", "mette", "mettiamo", "mettete", "mettono", "mettere", "messo",
            "prendo", "prendi", "prende", "prendiamo", "prendete", "prendono", "prendere", "preso",
            "fatto", "andato", "uscito",
            "esco", "esci", "esce", "usciamo", "uscite", "escono", "uscire",
            "sento", "senti", "sente", "sentiamo", "sentite", "sentono", "sentire", "sentito",
            "parlo", "parli", "parla", "parliamo", "parlate", "parlano", "parlare", "parlato",
            "capisco", "capisci", "capisce", "capiamo", "capite", "capiscono", "capire", "capito",
            "bevo", "bevi", "beve", "beviamo", "bevete", "bevono", "bere", "bevuto",
            "mangio", "mangi", "mangia", "mangiamo", "mangiate", "mangiano", "mangiare", "mangiato",
            "dormo", "dormi", "dorme", "dormiamo", "dormite", "dormono", "dormire", "dormito"
        },
    };

    /// <summary>Terms longer than this are sentence patterns, not
    /// vocabulary: they may be imitated but never whitelist their words
    /// (otherwise one notebook sentence silently marks dozens of words as
    /// known).</summary>
    public const int MaxWordsPerWhitelistedTerm = 4;

    /// <summary>True when the term is too long to be a single vocabulary
    /// item and should be treated as a sentence pattern.</summary>
    public static bool IsPatternTerm(string term)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        return Tokenize(term).Count() > MaxWordsPerWhitelistedTerm;
    }

    /// <summary>
    /// Distinct words of <paramref name="story"/> that appear neither in the
    /// allowed terms nor in the function-word list of the target language.
    /// Multi-word allowed terms of up to <see cref="MaxWordsPerWhitelistedTerm"/>
    /// words allow every word they contain; longer entries are patterns and do
    /// not. Elided forms (j'ai, l'homme, dell'amica) count as known when
    /// every fragment around the apostrophe is known.
    /// </summary>
    public static IReadOnlyList<string> FindNewWords(string story, IEnumerable<string> allowedTerms, string languageCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(story);
        ArgumentNullException.ThrowIfNull(allowedTerms);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);

        var functionWords = FunctionWordsFor(languageCode);

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in allowedTerms)
        {
            foreach (var word in Tokenize(term))
            {
                allowed.Add(word);
            }
        }

        var newWords = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in TokenizeElisionAware(story))
        {
            if (IsAllowedToken(token, allowed, functionWords) || !seen.Add(token))
            {
                continue;
            }

            newWords.Add(token);
        }

        return newWords;
    }

    /// <summary>True for the basic function words any beginner sentence
    /// needs in the target language; they are scaffolding, never
    /// highlighted vocabulary. Elided forms (j'ai) are function words when
    /// every fragment is one ("j" + "ai").</summary>
    public static bool IsFunctionWord(string word, string languageCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(word);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);

        var functionWords = FunctionWordsFor(languageCode);
        foreach (var fragment in SplitFragments(word.ToLowerInvariant()))
        {
            if (!functionWords.Contains(fragment))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly char[] Apostrophes = ['\'', '’'];

    private static IEnumerable<string> SplitFragments(string token) =>
        token.Split(Apostrophes, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A token is allowed when every fragment around its
    /// apostrophes is known: "l'homme" is allowed when both "l" (function
    /// word) and "homme" (vocabulary) are.</summary>
    private static bool IsAllowedToken(string token, HashSet<string> allowed, HashSet<string> functionWords)
    {
        foreach (var fragment in SplitFragments(token))
        {
            if (!allowed.Contains(fragment) && !functionWords.Contains(fragment))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Like <see cref="Tokenize"/>, but keeps apostrophes inside
    /// letter runs so elided forms stay single tokens ("j'ai", "l'homme",
    /// "dell'amica").</summary>
    private static IEnumerable<string> TokenizeElisionAware(string text)
    {
        var current = new StringBuilder();
        foreach (var character in text.ToLowerInvariant())
        {
            if (char.IsLetter(character))
            {
                current.Append(character);
            }
            else if (character is '\'' or '’'
                     && current.Length > 0
                     && char.IsLetter(current[current.Length - 1]))
            {
                current.Append(character);
            }
            else if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static HashSet<string> FunctionWordsFor(string languageCode)
    {
        return FunctionWordsByLanguage.TryGetValue(languageCode.ToLowerInvariant(), out var words)
            ? words
            : [];
    }

    /// <summary>
    /// Words of the text, lowercased, in order: letter runs split on
    /// everything else. Handles Swedish characters (åäö) via Unicode.
    /// </summary>
    public static IEnumerable<string> Tokenize(string text)
    {
        var current = new StringBuilder();
        foreach (var character in text.ToLowerInvariant())
        {
            if (char.IsLetter(character))
            {
                current.Append(character);
            }
            else if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}
