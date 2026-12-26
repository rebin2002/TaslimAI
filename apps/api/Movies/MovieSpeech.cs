using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Persistence;

namespace Taslim.Api.Movies;

public sealed class MovieSpeechSettings
{
    public int Id { get; set; } = 1;
    public Guid Revision { get; set; }
    public string SettingsJson { get; set; } = "{}";
}

public sealed record SpeechPolicy(string[] DisabledLanguages, string[] DisabledDialects,
    string[] NativeLanguages, bool ElevenEnabled, string[] DisabledVoices)
{
    public static SpeechPolicy Default => new([], [], ["en","zh","es","id","ms","th","pt","vi","ja","ko"], true, []);

    public bool Allows(string? lang, string? dialect = null) =>
        lang != null && MovieSpeech.Languages.ContainsKey(lang) && !DisabledLanguages.Contains(lang) &&
        (string.IsNullOrEmpty(dialect) || MovieSpeech.Dialects.TryGetValue(lang, out var list)
            && list.Contains(dialect) && !DisabledDialects.Contains($"{lang}:{dialect}"));

    public static async Task<SpeechPolicy> ReadAsync(TaslimDbContext db, CancellationToken ct) =>
        Decode(await db.Set<MovieSpeechSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct));

    public static SpeechPolicy Decode(MovieSpeechSettings? row) => row == null ? Default
        : JsonSerializer.Deserialize<SpeechPolicy>(row.SettingsJson) ?? throw new InvalidOperationException();

    public bool Valid()
    {
        static bool Subset(string[]? items, IEnumerable<string> known) => items is { Length: <= 512 } &&
            items.Distinct().Count() == items.Length && !items.Except(known).Any();
        return Subset(DisabledLanguages, MovieSpeech.Languages.Keys) && Subset(NativeLanguages, MovieSpeech.Languages.Keys)
            && Subset(DisabledDialects, MovieSpeech.Dialects.SelectMany(x => x.Value.Select(d => $"{x.Key}:{d}")))
            && Subset(DisabledVoices, MovieCastVoices.All.Select(v => v.Id));
    }
}

public static partial class MovieSpeech
{
    // Eleven v4 language catalog, https://elevenlabs.io/docs/overview/models
    // Use ckb internally. Legacy projects may still have ku dialogue lines.
    public static readonly Dictionary<string, string> Languages = new()
    {
        ["ace"] = "Acehnese",
        ["af"] = "Afrikaans",
        ["am"] = "Amharic",
        ["gcf"] = "Antillean Creole",
        ["ar"] = "Arabic",
        ["hy"] = "Armenian",
        ["as"] = "Assamese",
        ["ast"] = "Asturian",
        ["az"] = "Azerbaijani",
        ["ban"] = "Balinese",
        ["bci"] = "Baoulé",
        ["ba"] = "Bashkir",
        ["eu"] = "Basque",
        ["be"] = "Belarusian",
        ["bn"] = "Bengali",
        ["bew"] = "Betawi",
        ["bhb"] = "Bhili",
        ["bik"] = "Bikol",
        ["bs"] = "Bosnian",
        ["bg"] = "Bulgarian",
        ["my"] = "Burmese",
        ["yue"] = "Cantonese",
        ["ca"] = "Catalan",
        ["ceb"] = "Cebuano",
        ["hr"] = "Croatian",
        ["cs"] = "Czech",
        ["da"] = "Danish",
        ["doi"] = "Dogri",
        ["nl"] = "Dutch",
        ["en"] = "English",
        ["et"] = "Estonian",
        ["ee"] = "Ewe",
        ["fan"] = "Fang",
        ["fil"] = "Filipino",
        ["fi"] = "Finnish",
        ["fr"] = "French",
        ["ff"] = "Fula (Pulaar)",
        ["gl"] = "Galician",
        ["ka"] = "Georgian",
        ["de"] = "German",
        ["el"] = "Greek",
        ["gu"] = "Gujarati",
        ["ha"] = "Hausa",
        ["he"] = "Hebrew",
        ["hi"] = "Hindi",
        ["hu"] = "Hungarian",
        ["is"] = "Icelandic",
        ["ilo"] = "Ilocano",
        ["id"] = "Indonesian",
        ["ga"] = "Irish",
        ["it"] = "Italian",
        ["jam"] = "Jamaican Creole",
        ["ja"] = "Japanese",
        ["jv"] = "Javanese",
        ["kab"] = "Kabyle",
        ["kam"] = "Kamba",
        ["kn"] = "Kannada",
        ["ks"] = "Kashmiri",
        ["kk"] = "Kazakh",
        ["km"] = "Khmer",
        ["rw"] = "Kinyarwanda",
        ["kok"] = "Konkani",
        ["ko"] = "Korean",
        ["ky"] = "Kyrgyz",
        ["lo"] = "Lao",
        ["lv"] = "Latvian",
        ["lt"] = "Lithuanian",
        ["lg"] = "Luganda",
        ["luy"] = "Luhya",
        ["lb"] = "Luxembourgish",
        ["mk"] = "Macedonian",
        ["mak"] = "Makasar",
        ["mg"] = "Malagasy",
        ["ms"] = "Malay",
        ["ml"] = "Malayalam",
        ["mt"] = "Maltese",
        ["zh"] = "Mandarin Chinese",
        ["mi"] = "Māori",
        ["mr"] = "Marathi",
        ["mn"] = "Mongolian",
        ["mfe"] = "Morisyen",
        ["ne"] = "Nepali",
        ["no"] = "Norwegian",
        ["oc"] = "Occitan",
        ["or"] = "Odia",
        ["ryu"] = "Okinawan",
        ["pap"] = "Papiamento",
        ["ps"] = "Pashto",
        ["fa"] = "Persian",
        ["pl"] = "Polish",
        ["pt"] = "Portuguese",
        ["pa"] = "Punjabi",
        ["ro"] = "Romanian",
        ["ru"] = "Russian",
        ["sas"] = "Sasak",
        ["sr"] = "Serbian",
        ["sn"] = "Shona",
        ["sd"] = "Sindhi",
        ["si"] = "Sinhala",
        ["sk"] = "Slovak",
        ["sl"] = "Slovenian",
        ["so"] = "Somali",
        ["ckb"] = "Sorani Kurdish",
        ["es"] = "Spanish",
        ["suk"] = "Sukuma",
        ["su"] = "Sundanese",
        ["sw"] = "Swahili",
        ["sv"] = "Swedish",
        ["tg"] = "Tajik",
        ["ta"] = "Tamil",
        ["tt"] = "Tatar",
        ["te"] = "Telugu",
        ["th"] = "Thai",
        ["bo"] = "Tibetan",
        ["ti"] = "Tigrinya",
        ["tn"] = "Tswana",
        ["tr"] = "Turkish",
        ["uk"] = "Ukrainian",
        ["ur"] = "Urdu",
        ["ug"] = "Uyghur",
        ["uz"] = "Uzbek",
        ["vi"] = "Vietnamese",
        ["cy"] = "Welsh",
        ["wo"] = "Wolof",
        ["yo"] = "Yoruba",
        ["zza"] = "Zaza",
        ["zu"] = "Zulu",
    };

    // These are optional performance directions. The provider has no guaranteed dialect selector.
    public static readonly Dictionary<string,string[]> Dialects = new()
    {
        ["ar"] = ["Modern Standard Arabic", "Iraqi", "Levantine (Shaami)", "Egyptian", "Gulf (Khaleeji)", "Maghrebi", "Sudanese", "Saudi", "Emirati", "Lebanese", "Syrian", "Jordanian", "Palestinian", "Moroccan", "Algerian", "Tunisian", "Yemeni"],
        ["ckb"] = ["Sorani", "Erbil Sorani", "Sulaymaniyah Sorani", "Badini (experimental)", "Kurmanji (experimental)"],
        ["en"] = ["American", "British", "Australian", "Irish", "Scottish", "Canadian", "Indian", "New Zealand", "South African", "Nigerian"],
        ["es"] = ["Castilian", "Mexican", "Argentinian", "Colombian", "Chilean", "Peruvian", "Caribbean"],
        ["fr"] = ["Parisian", "Canadian French", "Belgian", "Swiss French"],
        ["de"] = ["Standard German", "Austrian", "Swiss German"],
        ["pt"] = ["Brazilian", "European Portuguese"],
        ["zh"] = ["Mainland Mandarin", "Taiwanese Mandarin"],
        ["fa"] = ["Iranian", "Dari"], ["nl"] = ["Netherlands Dutch", "Flemish"],
        ["it"] = ["Standard Italian", "Northern Italian", "Southern Italian"],
        ["tr"] = ["Istanbul", "Aegean"], ["ja"] = ["Tokyo", "Kansai"],
        ["hi"] = ["Delhi", "Mumbai"], ["bn"] = ["Bangladeshi", "West Bengali"],
        ["ko"] = ["Seoul", "Busan"], ["vi"] = ["Northern Vietnamese", "Southern Vietnamese"],
        ["pa"] = ["Eastern Punjabi", "Western Punjabi"], ["sw"] = ["Kenyan", "Tanzanian"]
    };
    public static string Code(string code) => code == "ku" ? "ckb" : code;

    public static async Task ApplyAsync(TaslimDbContext db, MovieCharacter actor, string? language, string? dialect, CancellationToken ct)
    {
        if (language == null && dialect == null) return; // Older clients preserve the cast profile.
        var code = MovieStudioHelpers.Clean(language)?.ToLowerInvariant();
        var accent = MovieStudioHelpers.Clean(dialect);
        if (code != null) code = Code(code);
        if (code != null || accent != null)
        {
            var settings = await SpeechPolicy.ReadAsync(db, ct);
            if (!settings.Allows(code, accent))
                throw new MovieStudioValidationException("Choose an available language and dialect.");
        }
        actor.SpeechLanguage = code;
        actor.SpeechDialect = accent;
    }
}
