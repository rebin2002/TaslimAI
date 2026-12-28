namespace Taslim.Api.Movies;

public sealed record MovieCastVoice(string Id, string Provider, string Voice, string Label, string? Locale = null, string? Gender = null, bool CheckPreview = false)
{
    public bool Supports(string provider, string language) =>
        string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase)
        && (Locale is null || string.Equals(Locale.Split('-')[0], language, StringComparison.OrdinalIgnoreCase));
}

public static class MovieCastVoices
{
    // These are actual synthesizer identities. Delivery notes and mutable style presets
    // must never silently substitute a different performer for a cast character.
    public static IReadOnlyList<MovieCastVoice> All { get; } =
    [
        new("eleven:Talia", "elevenlabs", "OZ0L6eISlOejga3XjDFt", "Talia · Warm and gentle", Gender: "female"),
        new("eleven:Maisie", "elevenlabs", "QtY3JBOUKEB5xzrRfOKc", "Maisie · Friendly and casual", Gender: "female"),
        new("eleven:Jade", "elevenlabs", "g7LVvkPWALzPxOQbF6OE", "Jade · Upbeat and natural", Gender: "female"),
        new("eleven:Warren", "elevenlabs", "7QN34D2r3hCNwbOYIeK0", "Warren · Relaxed", Gender: "male"),
        new("eleven:Eddie", "elevenlabs", "l7kNoIfnJKPg7779LI2t", "Eddie · Natural and helpful", Gender: "male", CheckPreview: true),
        new("eleven:Caleb", "elevenlabs", "AaOhDHYJ1XLZk74lXhdE", "Caleb · Clear and steady", Gender: "male"),
        new("eleven:Darian", "elevenlabs", "gOupLcAkjEnguROwi4oS", "Darian · Warm storytelling", Gender: "male"),
        new("eleven:Elara", "elevenlabs", "WQP7cQUF5aAS6Axh5yaa", "Elara · Clear studio narration", Gender: "female"),
        new("eleven:Baxter", "elevenlabs", "jSuBIjxMKhqIfb0wCK1F", "Baxter · Calm Australian", Gender: "male"),
        new("eleven:Eldrin", "elevenlabs", "6WwXjDDEMyNmFG95zycZ", "Eldrin · British baritone", Gender: "male"),
        new("eleven:Callum", "elevenlabs", "fs2OqxduwXgp9foh2xjK", "Callum · Husky and playful", Gender: "male", CheckPreview: true),
        new("eleven:Elowen", "elevenlabs", "dvbL7qkNGZY1IqPGZAjM", "Elowen · Lively narration", Gender: "female", CheckPreview: true),
        new("eleven:Kaelen", "elevenlabs", "10NkTYmU7tSz3Kkl3Lex", "Kaelen · Deep and dramatic", Gender: "male"),
        new("eleven:Lawrence", "elevenlabs", "ktkP7Nsj67dw2zcplQYt", "Lawrence · Bright and clear", Gender: "male"),
        new("eleven:Alicia", "elevenlabs", "BFd5oBc2DDna33pSi4Gf", "Alicia · Confident newsreader", Gender: "female"),
        new("eleven:Sawyer", "elevenlabs", "8dEUmyPMdDdK91vboYih", "Sawyer · Low and intimate", Gender: "male"),
        new("eleven:Finley", "elevenlabs", "fnYMz3F5gMEDGMWcH1ex", "Finley · Formal British", Gender: "male"),
        new("eleven:Florence", "elevenlabs", "22N9cF8z0o7y23njdyaY", "Florence · Expressive storytelling", Gender: "female", CheckPreview: true),
        new("eleven:Wyatt", "elevenlabs", "FrS6cKLB1wg4WYgPa9GW", "Wyatt · Mature and reassuring", Gender: "male"),
        new("eleven:Bella", "elevenlabs", "dsigZNN9uZvzbZVKvb6a", "Bella · Bright and warm", Gender: "female", CheckPreview: true),
        new("eleven:Adam", "elevenlabs", "eGSd0uV8dNQnZuEEX9lu", "Adam · Firm and confident", Gender: "male", CheckPreview: true),
        new("eleven:CallumWarm", "elevenlabs", "wNrcUqZN35sbTl2vAQU2", "Callum · Warm British conversation", Gender: "male", CheckPreview: true),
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

    public static string? ValidateAssignment(string? id) => string.IsNullOrWhiteSpace(id) ? null
        : Find(id.Trim())?.Id ?? throw new MovieStudioValidationException("Choose a voice from the cast voice catalog.");
}
