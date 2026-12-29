using System.Text.Json;
using System.Text.Json.Serialization;

namespace Taslim.Api.Movies;

public sealed record MovieCastVoice(string Id, string Provider, string Voice, string Label, string? Locale = null, string? Gender = null, bool CheckPreview = false, string? CatalogId = null)
{
    public string PublicId => CatalogId ?? Id;
    public string OwnerLabel => CatalogId == null ? Label : $"{Label} ({Id.Split(':')[1]})";

    public bool Supports(string provider, string language) =>
        string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase)
        && (Locale is null || string.Equals(Locale.Split('-')[0], language, StringComparison.OrdinalIgnoreCase));
}

public static class MovieCastVoices
{
    // Public IDs are permanent and independent of display names, ordering and sample availability.
    // Stored IDs stay unchanged for existing cast assignments, policy checks and approved takes.
    private static MovieCastVoice Scripted(string publicId, string storedId, string voice, string label,
        string gender, bool checkPreview = false) =>
        new(storedId, "elevenlabs", voice, label, Gender: gender, CheckPreview: checkPreview, CatalogId: publicId);

    // These are actual synthesizer identities. Delivery notes and mutable style presets
    // must never silently substitute a different performer for a cast character.
    public static IReadOnlyList<MovieCastVoice> All { get; } =
    [
        Scripted("cast:01", "eleven:Talia", "OZ0L6eISlOejga3XjDFt", "Nora · Warm and gentle", "female"),
        Scripted("cast:02", "eleven:Maisie", "QtY3JBOUKEB5xzrRfOKc", "Dilan · Friendly and casual", "female"),
        Scripted("cast:03", "eleven:Jade", "g7LVvkPWALzPxOQbF6OE", "Zara · Upbeat and natural", "female"),
        Scripted("cast:04", "eleven:Warren", "7QN34D2r3hCNwbOYIeK0", "Aras · Relaxed", "male"),
        Scripted("cast:05", "eleven:Eddie", "l7kNoIfnJKPg7779LI2t", "Theo · Natural and helpful", "male", checkPreview: true),
        Scripted("cast:06", "eleven:Caleb", "AaOhDHYJ1XLZk74lXhdE", "Omar · Clear and steady", "male"),
        Scripted("cast:07", "eleven:Darian", "gOupLcAkjEnguROwi4oS", "Sami · Warm storytelling", "male"),
        Scripted("cast:08", "eleven:Elara", "WQP7cQUF5aAS6Axh5yaa", "Lina · Clear studio narration", "female"),
        Scripted("cast:09", "eleven:Baxter", "jSuBIjxMKhqIfb0wCK1F", "Finn · Calm Australian", "male"),
        Scripted("cast:10", "eleven:Eldrin", "6WwXjDDEMyNmFG95zycZ", "Idris · British baritone", "male"),
        Scripted("cast:11", "eleven:Callum", "fs2OqxduwXgp9foh2xjK", "Luca · Husky and playful", "male", checkPreview: true),
        Scripted("cast:12", "eleven:Elowen", "dvbL7qkNGZY1IqPGZAjM", "Shilan · Lively narration", "female", checkPreview: true),
        Scripted("cast:13", "eleven:Kaelen", "10NkTYmU7tSz3Kkl3Lex", "Azad · Deep and dramatic", "male"),
        Scripted("cast:14", "eleven:Lawrence", "ktkP7Nsj67dw2zcplQYt", "Milan · Bright and clear", "male"),
        Scripted("cast:15", "eleven:Alicia", "BFd5oBc2DDna33pSi4Gf", "Narin · Confident newsreader", "female"),
        Scripted("cast:16", "eleven:Sawyer", "8dEUmyPMdDdK91vboYih", "Rami · Low and intimate", "male"),
        Scripted("cast:17", "eleven:Finley", "fnYMz3F5gMEDGMWcH1ex", "Julian · Formal British", "male"),
        Scripted("cast:18", "eleven:Florence", "22N9cF8z0o7y23njdyaY", "Sofia · Expressive storytelling", "female", checkPreview: true),
        Scripted("cast:19", "eleven:Wyatt", "FrS6cKLB1wg4WYgPa9GW", "Kamal · Mature and reassuring", "male"),
        Scripted("cast:20", "eleven:Bella", "dsigZNN9uZvzbZVKvb6a", "Mira · Bright and warm", "female", checkPreview: true),
        Scripted("cast:21", "eleven:Adam", "eGSd0uV8dNQnZuEEX9lu", "Kian · Firm and confident", "male", checkPreview: true),
        Scripted("cast:22", "eleven:CallumWarm", "wNrcUqZN35sbTl2vAQU2", "Hugo · Warm British conversation", "male", checkPreview: true),
        new("runway:v4:Maya", "runway", "Maya", "Maya"),
        new("runway:v4:Arjun", "runway", "Arjun", "Arjun"),
        new("runway:v4:Serene", "runway", "Serene", "Serene"),
        new("runway:v4:Bernard", "runway", "Bernard", "Bernard"),
        new("runway:v4:Eleanor", "runway", "Eleanor", "Eleanor"),
        new("runway:v4:Elias", "runway", "Elias", "Elias"),
        new("runway:v4:Miriam", "runway", "Miriam", "Miriam"),
        new("runway:v4:Rina", "runway", "Rina", "Rina"),
        new("openai:alloy", "openai", "alloy", "Alloy"),
        new("openai:coral", "openai", "coral", "Coral"),
        new("openai:onyx", "openai", "onyx", "Onyx"),
        new("openai:fable", "openai", "fable", "Fable"),
        new("azure-speech:ar-IQ-RanaNeural", "azure-speech", "ar-IQ-RanaNeural", "Rana · Arabic (Iraq)", "ar-IQ"),
        new("azure-speech:ar-IQ-BasselNeural", "azure-speech", "ar-IQ-BasselNeural", "Bassel · Arabic (Iraq)", "ar-IQ"),
        new("azure-speech:ar-SA-ZariyahNeural", "azure-speech", "ar-SA-ZariyahNeural", "Zariyah · Arabic (Saudi Arabia)", "ar-SA"),
        new("azure-speech:ar-SA-HamedNeural", "azure-speech", "ar-SA-HamedNeural", "Hamed · Arabic (Saudi Arabia)", "ar-SA"),
        new("azure-speech:en-US-JennyNeural", "azure-speech", "en-US-JennyNeural", "Jenny · English (US)", "en-US"),
        new("azure-speech:en-US-GuyNeural", "azure-speech", "en-US-GuyNeural", "Guy · English (US)", "en-US"),
        new("azure-speech:en-US-ChristopherNeural", "azure-speech", "en-US-ChristopherNeural", "Christopher · English (US)", "en-US"),
    ];

    public static MovieCastVoice? Find(string? id) => All.FirstOrDefault(v => v.Id == id);

    public static string ToStoredId(string id) =>
        id.StartsWith("cast:", StringComparison.Ordinal) ? All.FirstOrDefault(v => v.CatalogId == id)?.Id ?? id : id;

    public static string? ToPublicId(string? id) => Find(id)?.PublicId ?? id;

    public static string? ValidateAssignment(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : Find(id.Trim())?.Id ?? throw new MovieStudioValidationException("Choose a voice from the cast voice catalog.");
}

// Apply only to movie API contracts. Worker payloads and owner settings use the original IDs.
public sealed class MovieVoiceIdConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? MovieCastVoices.ToStoredId(reader.GetString()!) : throw new JsonException();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(MovieCastVoices.ToPublicId(value));
}
