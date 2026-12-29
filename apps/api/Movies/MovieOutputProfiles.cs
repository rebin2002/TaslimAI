using Taslim.Api.Domain;
using Taslim.Api.Operations;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed record MovieOutputSettings(string Resolution, string Quality, bool Audio, bool Voiceover = false,
    string? Ambience = null)
{
    public bool Valid => Resolution is "480p" or "720p" or "1080p" or "2160p"
        && Quality is "Fast" or "Standard" or "Cinematic"
        && Ambience is null or "rain" or "wind" or "room" or "street" or "action";
}

public sealed record MovieOutputProfile(string Key, string Model, string Name, int MaximumSeconds,
    decimal? Sd, decimal? Hd, decimal? FullHd, decimal? Uhd, int[] Suggested)
{
    public string Route => Key + "/" + Model;
    public bool Sand => Model == "magi-2";
    public static readonly string[] Resolutions = ["480p","720p","1080p","2160p"];
    public static readonly string[] Levels = ["Fast","Standard","Cinematic"];

    // Online generation, no video input. BytePlus USD per million output tokens,
    // Sand real-time USD per second. Temporary discounts never fund a customer quote.
    internal static readonly MovieOutputProfile[] ReceiptProfiles = [
        new("sd20mini","dreamina-seedance-2-0-mini-260615","Seedance 2.0 Mini",15,3.5m,3.5m,null,null,[90,0,0]),
        new("sd20fast","dreamina-seedance-2-0-fast-260128","Seedance 2.0 Fast",15,5.6m,5.6m,null,null,[80,0,0]),
        new("sd20","dreamina-seedance-2-0-260128","Seedance 2.0",15,7m,7m,7.7m,4m,[0,70,0]),
        new("sd25flash","dreamina-seedance-2-5-flash-261115","Seedance 2.5 Flash",30,7m,7m,null,null,[0,90,0]),
        new("sd25","dreamina-seedance-2-5-260628","Seedance 2.5",30,10.7m,10.7m,11.7m,4.7m,[0,0,80]),
        new("sd26flash","dreamina-seedance-2-6-flash-261215","Seedance 2.6 Flash",30,5.2m,4.7m,4.2m,null,[90,90,0]),
        new("sd26","dreamina-seedance-2-6-261215","Seedance 2.6",30,null,11.7m,12.8m,5.2m,[0,0,90]),
        new("sand","magi-2","MAGI-2",30,null,null,.08m,null,[0,100,70])
    ];

    // Keep retired adapters available only for polling already-submitted receipts.
    public static readonly MovieOutputProfile[] All = ReceiptProfiles
        .Where(p => p.Key is "sd26flash" or "sd26" or "sand").ToArray();

    internal static bool CanSubmit(IMovieVideoProvider provider) => provider switch
    {
        SeedanceMovieVideoProvider => Find(provider.Key) is { } profile && profile.Model == provider.SceneClipPricingModelKey,
        RunwayMovieVideoProvider or ManusMovieVideoProvider => false,
        _ => true
    };

    public static MovieOutputProfile? Find(string? key) => All.FirstOrDefault(p=>p.Key == key);
    public static MovieOutputProfile? ByRoute(string? route) => All.FirstOrDefault(p=>p.Route == route);
    public decimal? PerSecond(string resolution) => resolution switch
    {
        "480p" => Sd * .009608m,
        "720p" => Hd * .0216m,
        "1080p" => Sand ? FullHd : FullHd * .0486m,
        "2160p" => Uhd * .1944m,
        _ => null
    };
    public bool Supports(int seconds, string ratio, string resolution) =>
        seconds >= 4 && seconds <= MaximumSeconds && ratio is "16:9" or "9:16" && PerSecond(resolution) > 0;

    public MovieGenerationCostEstimate Price(MovieGenerationCostRequest intent, decimal cap)
    {
        if (!Supports(intent.DurationSeconds,"16:9",intent.TargetResolution) ||
            !Levels.Contains(intent.QualityTier) || intent.SourceResolution != intent.TargetResolution ||
            intent.ProcessingPath != "native" || intent.RetryAttempts != 0 || intent.UpscalePasses != 0 || intent.UpscalingRequested)
            return MovieGenerationCostEstimate.Unknown(MovieGenerationCostEstimateReasons.RequestInvalid);
        var cost = decimal.Ceiling(PerSecond(intent.TargetResolution)!.Value * intent.DurationSeconds * 1000000m) / 1000000m;
        if (cost > cap) return MovieGenerationCostEstimate.Unknown(MovieGenerationCostEstimateReasons.EstimateCapExceeded);
        return new(MovieGenerationCostEstimateStates.Estimated,cost,cost,UsageCurrencies.Usd,"movie-native-20261222",
            new DateTime(2026,12,22,0,0,0,DateTimeKind.Utc),"online-list",
            [new("generation",intent.DurationSeconds,"seconds",cost,cost)]);
    }

    public static int Priority(RouteChoice choice, string tier)
    {
        var i = Array.IndexOf(Levels, tier == "Studio" ? "Cinematic" : tier);
        return choice is { Enabled:true, MoviePriorities.Length:3 } && i >= 0 ? choice.MoviePriorities[i] : 0;
    }
}
