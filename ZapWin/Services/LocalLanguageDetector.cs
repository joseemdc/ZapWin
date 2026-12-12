using System.Text.RegularExpressions;

namespace ZapWin.Services;

/// <summary>
/// Fast, 100% offline, zero-dependency local language detector tuned for short WhatsApp chat messages.
/// Distinguishes non-Latin scripts immediately and uses diacritic + stopword + bigram scoring
/// to separate close European languages (Spanish, Catalan, Galician, Portuguese, French, Italian, English, German, etc.).
/// </summary>
public static partial class LocalLanguageDetector
{
    public sealed record DetectionResult(string LanguageCode, double Confidence);

    [GeneratedRegex(@"https?://\S+|www\.\S+|@\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StripNoiseRegex();

    [GeneratedRegex(@"[\p{L}']+")]
    private static partial Regex WordRegex();

    private static readonly Dictionary<string, string> DisplayNamesEs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["es"] = "español",
        ["en"] = "inglés",
        ["fr"] = "francés",
        ["de"] = "alemán",
        ["it"] = "italiano",
        ["pt"] = "portugués",
        ["ca"] = "catalán",
        ["gl"] = "gallego",
        ["ru"] = "ruso",
        ["uk"] = "ucraniano",
        ["ar"] = "árabe",
        ["zh"] = "chino",
        ["ja"] = "japonés",
        ["ko"] = "coreano",
        ["nl"] = "neerlandés",
        ["pl"] = "polaco",
        ["tr"] = "turco",
        ["el"] = "griego",
    };

    private static readonly Dictionary<string, HashSet<string>> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["es"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "el", "la", "los", "las", "un", "una", "unos", "unas", "de", "del", "al", "en", "por", "para",
            "con", "sin", "sobre", "entre", "que", "qué", "como", "cómo", "pero", "porque", "cuando", "cuándo",
            "donde", "dónde", "quien", "quién", "todo", "toda", "todos", "todas", "muy", "más", "menos", "también",
            "tampoco", "ahora", "hoy", "mañana", "ayer", "siempre", "nunca", "aquí", "allí", "esto", "eso", "esta",
            "ese", "hola", "buenas", "buenos", "días", "tardes", "noches", "gracias", "vale", "bueno", "bien", "mal",
            "estoy", "estás", "está", "estamos", "están", "tengo", "tienes", "tiene", "tenemos", "tienen",
            "puedo", "puedes", "puede", "podemos", "quiero", "quieres", "quiere", "vamos", "voy", "vas", "va",
            "soy", "eres", "somos", "son", "hay", "hacer", "haciendo", "hecho", "dicho", "creo", "parece",
            "algo", "nada", "alguien", "nadie", "mucho", "mucha", "muchos", "poco", "ya", "sí", "así", "entonces",
            "aunque", "mientras", "después", "antes", "luego", "pronto", "mejor", "peor", "claro", "venga", "tío"
        },
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "be", "to", "of", "and", "in", "that", "have", "it", "for", "not", "on", "with", "he", "as",
            "you", "do", "at", "this", "but", "his", "by", "from", "they", "we", "say", "her", "she", "or", "an",
            "will", "my", "one", "all", "would", "there", "their", "what", "so", "up", "out", "if", "about", "who",
            "get", "which", "go", "me", "when", "make", "can", "like", "time", "just", "him", "know", "take",
            "into", "your", "good", "some", "could", "them", "see", "other", "than", "then", "now", "look", "only",
            "come", "its", "over", "think", "also", "back", "after", "use", "two", "how", "our", "work", "first",
            "well", "way", "even", "new", "want", "because", "any", "these", "give", "day", "most", "us", "is",
            "are", "was", "were", "been", "has", "had", "did", "does", "am", "i'm", "it's", "don't", "can't",
            "won't", "didn't", "you're", "we're", "they're", "that's", "there's", "let's", "hello", "hey", "hi",
            "thanks", "thank", "please", "sorry", "sure", "yeah", "yep", "nope", "today", "tomorrow", "tonight",
            "going", "doing", "getting", "really", "actually", "maybe", "already", "still", "always", "never", "bro"
        },
        ["fr"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "le", "la", "les", "de", "des", "du", "un", "une", "et", "est", "sont", "suis", "es", "sommes", "êtes",
            "je", "tu", "il", "elle", "nous", "vous", "ils", "elles", "on", "ce", "cet", "cette", "ces", "ça",
            "que", "qui", "quoi", "où", "quand", "comment", "pourquoi", "pas", "plus", "ne", "pour", "dans", "sur",
            "avec", "sans", "sous", "entre", "mais", "ou", "donc", "car", "ni", "si", "très", "bien", "mal", "tout",
            "tous", "toute", "toutes", "rien", "beaucoup", "peu", "aussi", "encore", "toujours", "jamais", "ici",
            "là", "aujourd'hui", "demain", "hier", "bonjour", "salut", "coucou", "bonsoir", "merci", "pardon",
            "désolé", "oui", "non", "d'accord", "c'est", "j'ai", "n'est", "qu'est", "qu'il", "d'un", "l'on",
            "faire", "fait", "aller", "vais", "vas", "allons", "peux", "peut", "veux", "veut", "avoir", "être"
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "der", "die", "das", "den", "dem", "des", "ein", "eine", "einen", "einem", "einer", "und", "oder",
            "aber", "nicht", "kein", "keine", "ich", "du", "er", "sie", "es", "wir", "ihr", "ihm", "ihn", "mir",
            "mich", "dir", "dich", "uns", "euch", "ist", "bin", "bist", "sind", "seid", "war", "waren", "haben",
            "habe", "hast", "hat", "kann", "kannst", "können", "will", "willst", "wollen", "muss", "müssen",
            "mit", "für", "auf", "von", "zu", "zum", "zur", "aus", "bei", "nach", "über", "unter", "vor", "zwischen",
            "wie", "was", "wer", "wo", "wann", "warum", "weil", "dass", "wenn", "als", "auch", "noch", "schon",
            "sehr", "gut", "viel", "mehr", "alles", "nichts", "immer", "nie", "hier", "dort", "heute", "morgen",
            "gestern", "hallo", "guten", "danke", "bitte", "tschüss", "ja", "nein", "doch", "mal", "eigentlich"
        },
        ["it"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "il", "lo", "la", "i", "gli", "le", "un", "uno", "una", "di", "del", "della", "dei", "degli", "delle",
            "da", "in", "nel", "nella", "su", "sul", "sulla", "con", "per", "tra", "fra", "che", "chi", "cui",
            "non", "ma", "però", "perché", "quando", "dove", "come", "quanto", "sono", "sei", "è", "siamo", "siete",
            "ho", "hai", "ha", "abbiamo", "hanno", "posso", "puoi", "può", "voglio", "vuoi", "vuole", "faccio",
            "fai", "fa", "andiamo", "vado", "vai", "io", "tu", "lui", "lei", "noi", "voi", "loro", "questo",
            "questa", "questi", "queste", "quello", "quella", "tutto", "tutti", "molto", "poco", "anche", "ancora",
            "sempre", "mai", "qui", "oggi", "domani", "ieri", "ciao", "buongiorno", "buonasera", "grazie", "prego",
            "scusa", "sì", "bene", "va", "allora", "comunque", "davvero", "proprio", "magari", "c'è", "l'ho"
        },
        ["pt"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "o", "a", "os", "as", "um", "uma", "uns", "umas", "de", "do", "da", "dos", "das", "no", "na", "nos",
            "nas", "ao", "aos", "à", "às", "pelo", "pela", "em", "por", "para", "pra", "com", "sem", "sobre",
            "que", "quem", "qual", "onde", "quando", "como", "porque", "porquê", "mas", "porém", "não", "sim",
            "eu", "tu", "ele", "ela", "você", "vocês", "nós", "eles", "elas", "meu", "minha", "seu", "sua",
            "este", "esta", "isso", "isto", "aquele", "aquela", "tudo", "todo", "todos", "muito", "muita", "muitos",
            "pouco", "mais", "menos", "também", "ainda", "sempre", "nunca", "agora", "hoje", "amanhã", "ontem",
            "aqui", "ali", "olá", "oi", "bom", "boa", "obrigado", "obrigada", "valeu", "beleza", "bem", "estou",
            "está", "estão", "tenho", "tem", "temos", "têm", "posso", "pode", "quero", "quer", "vamos", "vou",
            "vai", "sou", "somos", "são", "fazer", "fazendo", "feito", "já", "só", "então", "acho", "cara"
        },
        ["ca"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "el", "la", "els", "les", "un", "una", "uns", "unes", "de", "del", "dels", "al", "als", "en", "amb",
            "per", "sense", "sobre", "entre", "que", "què", "qui", "on", "quan", "com", "perquè", "però", "doncs",
            "això", "allò", "aquest", "aquesta", "aquests", "aquestes", "jo", "tu", "ell", "ella", "nosaltres",
            "vosaltres", "ells", "elles", "meu", "meva", "teu", "teva", "nostre", "vostre", "molt", "molta",
            "molts", "moltes", "poc", "més", "menys", "també", "tampoc", "encara", "sempre", "mai", "ara", "avui",
            "demà", "ahir", "aquí", "allà", "tot", "tota", "tots", "totes", "res", "algú", "ningú", "bon", "bona",
            "dia", "tarda", "nit", "gràcies", "mercès", "sisplau", "adéu", "apa", "bé", "estic", "estàs", "està",
            "estem", "estan", "tinc", "tens", "té", "tenim", "tenen", "puc", "pots", "pot", "podem", "vull", "vols",
            "vol", "anem", "vaig", "vas", "sóc", "ets", "som", "són", "fer", "fent", "fet", "ja", "només", "llavors"
        },
        ["gl"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "o", "a", "os", "as", "un", "unha", "uns", "unhas", "de", "do", "da", "dos", "das", "no", "na", "nos",
            "nas", "ao", "aos", "polo", "pola", "polos", "polas", "con", "sen", "para", "por", "que", "quen",
            "onde", "cando", "como", "porque", "pero", "mais", "tamén", "tampouco", "moi", "moito", "moita",
            "moitos", "pouco", "todo", "toda", "todos", "todas", "eu", "ti", "el", "ela", "nós", "vós", "eles",
            "elas", "meu", "miña", "teu", "túa", "noso", "voso", "isto", "iso", "aquilo", "este", "esta", "agora",
            "hoxe", "mañá", "onte", "aquí", "alí", "ola", "bo", "boa", "bos", "boas", "grazas", "ben", "estou",
            "estás", "está", "estamos", "están", "teño", "tes", "ten", "temos", "teñen", "podo", "podes", "pode",
            "quero", "queres", "quere", "imos", "vou", "vas", "vai", "son", "es", "somos", "facer", "facendo",
            "feito", "xa", "só", "entón", "aínda", "sempre", "nunca", "non", "si", "claro", "home", "neno"
        },
        ["nl"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "de", "het", "een", "van", "en", "in", "is", "op", "te", "dat", "die", "voor", "met", "niet", "zijn",
            "aan", "om", "ook", "als", "maar", "dan", "nog", "wel", "ik", "je", "jij", "hij", "zij", "wij", "we",
            "jullie", "ze", "mijn", "jouw", "ons", "hallo", "hoi", "dank", "bedankt", "alsjeblieft", "ja", "nee",
            "goed", "heel", "veel", "meer", "alles", "niets", "altijd", "nooit", "hier", "daar", "vandaag", "morgen",
            "gisteren", "kan", "kunnen", "wil", "willen", "heb", "hebt", "heeft", "hebben", "ben", "bent", "gaat"
        },
        ["pl"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "i", "w", "z", "na", "do", "nie", "to", "że", "się", "jest", "jak", "ale", "co", "za", "od", "po",
            "tak", "czy", "już", "tylko", "bardzo", "też", "może", "mam", "masz", "ma", "mamy", "cześć", "hej",
            "dziękuję", "dzięki", "proszę", "dobrze", "dzisiaj", "jutro", "wczoraj", "wszystko", "tutaj", "gdzie"
        },
        ["tr"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "ve", "bir", "bu", "da", "de", "için", "ile", "ne", "ama", "çok", "ben", "sen", "biz", "siz", "var",
            "yok", "evet", "hayır", "merhaba", "selam", "teşekkür", "teşekkürler", "lütfen", "iyi", "güzel",
            "bugün", "yarın", "dün", "şimdi", "burada", "nasıl", "neden", "tamam", "değil", "olarak", "gibi"
        }
    };

    public static string GetDisplayNameEs(string? code) =>
        !string.IsNullOrWhiteSpace(code) && DisplayNamesEs.TryGetValue(code.Trim(), out var name)
            ? name
            : (code ?? "otro idioma");

    public static DetectionResult? Detect(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;

        var cleaned = StripNoiseRegex().Replace(rawText, " ").Trim();
        if (cleaned.Length < 3) return null;

        int letters = 0;
        int latin = 0;
        int cyrillic = 0;
        int ukrainianSpecific = 0;
        int arabic = 0;
        int cjk = 0;
        int kana = 0;
        int hangul = 0;
        int greek = 0;

        foreach (char c in cleaned)
        {
            if (!char.IsLetter(c)) continue;
            letters++;

            if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x31F0 && c <= 0x31FF)) kana++;
            else if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF)) hangul++;
            else if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF)) cjk++;
            else if (c >= 0x0600 && c <= 0x06FF) arabic++;
            else if (c >= 0x0400 && c <= 0x04FF)
            {
                cyrillic++;
                char lc = char.ToLowerInvariant(c);
                if (lc is 'і' or 'ї' or 'є' or 'ґ') ukrainianSpecific++;
            }
            else if (c >= 0x0370 && c <= 0x03FF) greek++;
            else if (c <= 0x024F || (c >= 0x1E00 && c <= 0x1EFF)) latin++;
        }

        if (letters < 2) return null;

        if (kana >= 1) return new DetectionResult("ja", 0.98);
        if (hangul >= 2) return new DetectionResult("ko", 0.98);
        if (cjk >= 2) return new DetectionResult("zh", 0.96);
        if (arabic >= 2) return new DetectionResult("ar", 0.98);
        if (greek >= 2) return new DetectionResult("el", 0.98);
        if (cyrillic >= 2) return new DetectionResult(ukrainianSpecific >= 1 ? "uk" : "ru", 0.96);

        if (latin < 3) return null;

        var words = new List<string>();
        foreach (Match m in WordRegex().Matches(cleaned))
        {
            words.Add(m.Value.ToLowerInvariant());
        }
        if (words.Count == 0) return null;

        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var lang in Stopwords.Keys)
        {
            scores[lang] = 0.0;
        }

        // 1. Word-level scoring
        foreach (var w in words)
        {
            foreach (var (lang, set) in Stopwords)
            {
                if (set.Contains(w))
                {
                    scores[lang] += w.Length >= 4 ? 2.4 : 1.5;
                }
            }
        }

        // 2. Distinctive character & digraph cues
        var lower = cleaned.ToLowerInvariant();
        if (lower.Contains('¿') || lower.Contains('¡')) scores["es"] += 4.5;
        if (lower.Contains('ñ')) { scores["es"] += 2.6; scores["gl"] += 2.2; }
        if (lower.Contains('ß')) scores["de"] += 6.0;
        if (lower.Contains('ä') || lower.Contains('ö') || lower.Contains('ü')) scores["de"] += 2.2;
        if (lower.Contains("l·l") || lower.Contains("ny")) scores["ca"] += 3.5;
        if (lower.Contains("ç")) { scores["fr"] += 1.8; scores["pt"] += 1.8; scores["ca"] += 1.8; scores["tr"] += 1.6; }
        if (lower.Contains('ã') || lower.Contains('õ')) scores["pt"] += 5.5;
        if (lower.Contains("nh") || lower.Contains("lh")) { scores["pt"] += 2.4; scores["gl"] += 1.2; }
        if (lower.Contains('ê') || lower.Contains('î') || lower.Contains('ô') || lower.Contains('œ')) scores["fr"] += 2.6;
        if (lower.Contains("qu'") || lower.Contains("d'") || lower.Contains("l'") || lower.Contains("j'") || lower.Contains("c'"))
        {
            scores["fr"] += 2.2;
            scores["ca"] += 1.4;
            scores["it"] += 1.4;
        }
        if (lower.Contains("gli") || lower.Contains("zione") || lower.Contains("che ")) scores["it"] += 1.8;
        if (lower.Contains("sch") || lower.Contains("ich ") || lower.Contains("ung ")) scores["de"] += 2.4;
        if (lower.Contains("th") || lower.Contains("wh") || lower.Contains("ing ") || lower.Contains("tion")) scores["en"] += 1.8;
        if (lower.Contains("ij") || lower.Contains("oe") || lower.Contains("eeuw")) scores["nl"] += 2.0;
        if (lower.IndexOfAny(['ł', 'ś', 'ć', 'ż', 'ź', 'ą', 'ę', 'ń']) >= 0) scores["pl"] += 5.0;
        if (lower.IndexOfAny(['ğ', 'ş', 'ı', 'İ']) >= 0) scores["tr"] += 5.0;

        string bestLang = string.Empty;
        double bestScore = 0.0;
        double secondScore = 0.0;
        foreach (var (lang, sc) in scores)
        {
            if (sc > bestScore)
            {
                secondScore = bestScore;
                bestScore = sc;
                bestLang = lang;
            }
            else if (sc > secondScore)
            {
                secondScore = sc;
            }
        }

        if (bestScore < 1.8) return null;
        double margin = bestScore - secondScore;
        double confidence = Math.Clamp((bestScore / (bestScore + secondScore + 1.5)) + (margin > 2.5 ? 0.18 : 0.0), 0.0, 0.99);
        if (confidence < 0.42) return null;

        return new DetectionResult(bestLang, confidence);
    }
}
