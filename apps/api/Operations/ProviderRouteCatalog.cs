using Microsoft.Extensions.Options;
using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Images;
using Taslim.Api.Movies;
using Taslim.Api.Music;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Usage;
using Taslim.Api.Voice;

namespace Taslim.Api.Operations;

public sealed record RouteCandidate(string Key, bool Ready, int Quality, string Unit, decimal? Rate, decimal? OutputRate = null);
public sealed record RoutingDepartment(string Name, RouteCandidate[] Candidates);

// This inventory is derived from server configuration. Neither clients nor owner settings
// can introduce a host, a credential, an unsupported adapter or a rate.
public sealed class ProviderRouteCatalog(ProviderRouting routing, IConfiguration config, AiModelCatalog catalog,
    IOptions<AiOptions> ai, IOptions<VoiceGenerationOptions> voice, IOptions<MusicGenerationOptions> music,
    IOptions<MovieVideoOptions> movie, IOptions<MovieDialogueVoiceOptions> dialogue,
    IOptions<MovieSoundOptions> sound, IOptions<ImageGenerationOptions> image,
    IOptions<ResearchGenerationOptions> research, IGenerationCostEstimator estimator, IMovieVideoProviderRegistry registry,
    IImagePromptBuilder imagePrompts, TaslimDbContext policyDb, MovieRoutingAccess movieAccess)
{
    public static readonly string[] TextTasks = ["chat", "documents", "presentations", "research", "academy", "social", "movie-writing"];
    private string SearchModel => string.IsNullOrWhiteSpace(research.Value.SearchModel) ? "gpt-5.5" : research.Value.SearchModel.Trim();
    private bool OpenAi => ai.Value.OpenAI.Enabled && !string.IsNullOrWhiteSpace(ai.Value.OpenAI.ApiKey);
    private readonly Dictionary<string, RouteDecision> profiles = new();
    private readonly Dictionary<Guid, RouteDecision> admittedProfiles = new();

    private IEnumerable<ImageGenerationOptions> Images()
    {
        var current = image.Value;
        if (current.ProviderKey != "openai") yield break;
        yield return current;
        foreach (var profile in config.GetSection("ProviderRouting:ImageProfiles").GetChildren())
        {
            if (profile["Model"] is not { Length: > 0 } model || profile["PricingVersion"] is not { Length: > 0 } version ||
                profile["PricingSource"] is not { Length: > 0 } source ||
                profile.GetValue<DateTime?>("PricingEffectiveDateUtc") is not { } effective ||
                profile.GetSection("Pricing").Get<ImagePricingOptions>() is not { } rates) continue;
            yield return current.ForModel(model,rates,version,effective,source);
        }
    }

    private bool Ready(ImageGenerationOptions profile) => profile.Enabled && OpenAi && profile.Currency == "USD"
        && profile.Pricing.TextInputUsdPerMillion is > 0 && profile.Pricing.ImageOutputUsdPerMillion is > 0
        && !string.IsNullOrWhiteSpace(profile.PricingVersion) && !string.IsNullOrWhiteSpace(profile.PricingSource)
        && profile.PricingEffectiveDateUtc <= DateTime.UtcNow;

    public ImageGenerationOptions Image(ImageGenerationInput request, GenerationJob? job = null) =>
        Select("images", image.Value, Images().Where(Ready).Select(x => (Key(x.ProviderKey,x.Model),
            ImageGenerationCostEstimator.Estimate(imagePrompts.Build(request),x.Pricing,
                request.ReferenceFileId.HasValue ? x.EstimatedReferenceImageTokens : 0), x)),job);

    private IEnumerable<VoiceGenerationOptions> Voices()
    {
        var current = voice.Value;
        if (current.ProviderKey is "openai" or "azure-speech") yield return current;
        foreach (var profile in config.GetSection("ProviderRouting:VoiceProfiles").GetChildren())
        {
            if (string.IsNullOrWhiteSpace(profile["Model"]) || string.IsNullOrWhiteSpace(profile["ProviderKey"])
                || string.IsNullOrWhiteSpace(profile["PricingVersion"]) || profile["PricingUsdPerMillionCharacters"] == null)
                continue;
            var value = current.CopyForRouting();
            profile.Bind(value);
            if (current.Enabled && value.Enabled && value.ProviderKey is "openai" or "azure-speech"
                && value.ResponseFormat == current.ResponseFormat && value.Model != "unconfigured")
                yield return value;
        }
    }

    private IEnumerable<MusicGenerationOptions> Music()
    {
        var current = music.Value;
        if (current.ProviderKey is "mubert" or "stable-audio") yield return current;
        foreach (var profile in config.GetSection("ProviderRouting:MusicProfiles").GetChildren())
        {
            if (string.IsNullOrWhiteSpace(profile["Model"]) || string.IsNullOrWhiteSpace(profile["ProviderKey"])) continue;
            var value = current.CopyForRouting();
            profile.Bind(value);
            if (current.Enabled && value.Enabled && value.ProviderKey is "mubert" or "stable-audio"
                && value.Model != "unconfigured") yield return value;
        }
    }

    private bool Ready(VoiceGenerationOptions v) => v.Enabled && v.Currency == "USD" && v.SupportedLanguages.Length > 0 && v.PricingUsdPerMillionCharacters is > 0 &&
        !string.IsNullOrWhiteSpace(v.PricingVersion) && (v.ProviderKey == "openai" ? OpenAi :
            v.AzureSpeech.Enabled && v.Model == v.AzureSpeech.ModelKey && !string.IsNullOrWhiteSpace(v.AzureSpeech.ApiKey)
            && (!string.IsNullOrWhiteSpace(v.AzureSpeech.Region) || !string.IsNullOrWhiteSpace(v.AzureSpeech.Endpoint)));
    private static bool Ready(MusicGenerationOptions m) => m.Enabled && (m.ProviderKey == "mubert"
        ? !string.IsNullOrWhiteSpace(m.MubertAccessToken) && !string.IsNullOrWhiteSpace(m.MubertCustomerId)
        : !string.IsNullOrWhiteSpace(m.StableAudioApiKey) && m.Model == m.StableAudioModel);

    private static string Key(string provider, string model) => provider + "/" + model;
    private GenerationCostEstimate MusicPrice(MusicGenerationOptions m, int seconds) =>
        estimator.Estimate(new GenerationCostEstimationRequest(m.ProviderKey, m.Model, MusicDurationSeconds: seconds));

    public IEnumerable<RoutingDepartment> Departments()
    {
        yield return new("all", []);
        foreach (var task in TextTasks)
            yield return new(task, catalog.All.Where(m => m.ProviderKey is "openai" or "gemini" or "deepseek")
                .Where(m => m.ProviderKey != "deepseek" || task == "chat")
                .Select(m => new RouteCandidate(Key(m.ProviderKey,m.ModelKey), m.Enabled &&
                    (m.ProviderKey == "openai" ? OpenAi : RoutedTextProvider.Ready(m.ProviderKey, config)) &&
                    (task == "chat" ? m.SupportsStreaming : m.SupportsStructuredOutput) &&
                    m.InputPricePerMillion is > 0 && m.OutputPricePerMillion is > 0 && m.CachedInputPricePerMillion is >= 0 &&
                    m.PricingEffectiveDateUtc <= DateTime.UtcNow && !string.IsNullOrWhiteSpace(m.PricingVersion)
                    && !string.IsNullOrWhiteSpace(m.PricingSource),
                    m.CapabilityTier switch { "Advanced" => 95, "Fast" => 65, _ => 80 }, "tokens",
                    m.InputPricePerMillion, m.OutputPricePerMillion)).ToArray());
        yield return new("voice", Voices().Select(v => new RouteCandidate(Key(v.ProviderKey, v.Model), Ready(v),
            80, "characters", v.PricingUsdPerMillionCharacters)).DistinctBy(c => c.Key).ToArray());
        yield return new("music", Music().Select(m => new RouteCandidate(Key(m.ProviderKey,m.Model),
            Ready(m) && MusicPrice(m,30).AmountUsd is > 0, 80, "track", MusicPrice(m,30).AmountUsd)).DistinctBy(c => c.Key).ToArray());
        yield return new("images", Images().Select(x => new RouteCandidate(Key(x.ProviderKey,x.Model),Ready(x),80,"job",null))
            .DistinctBy(c => c.Key).ToArray());
        yield return new("web-search", [new(Key("openai",SearchModel),
            research.Value.Enabled && research.Value.WebSourcesEnabled && OpenAi, 80, "job", null)]);
        var video = movie.Value;
        var runway = video.Enabled && video.ProviderKey == "runway" && !string.IsNullOrWhiteSpace(video.ApiKey);
        yield return new("movie-video", [
            .. MovieOutputProfile.All.Select(p => new RouteCandidate(p.Route, registry.Resolve(p.Key).IsAvailable, 90, "job", null)),
            new(Key(MovieEconomyRender.ProviderKey, MovieEconomyRender.Model),
                registry.Resolve(MovieEconomyRender.ProviderKey) is
                    { IsAvailable: true, SupportsApprovedProductionFrame: true, SupportsProductionShotPrompt: true },
                0, "job", null),
            new(Key("byteplus", SeedanceMovieVideoProvider.Model), registry.Resolve("byteplus").IsAvailable, 90, "job", null),
            new(Key("runway", video.Model), runway && registry.Resolve("runway").IsAvailable, 90, "job", null),
            .. (video.Model == "gen4.5" ? new [] { new RouteCandidate("runway/wan3", runway, 65, "job", null) } : Array.Empty<RouteCandidate>())]);
        yield return new("movie-dialogue", [new(Key(dialogue.Value.ProviderKey,"dialogue"), dialogue.Value.Enabled, 80, "job", null),
            new("elevenlabs/eleven_v4", dialogue.Value.Enabled && !string.IsNullOrWhiteSpace(config["ELEVENLABS_API_KEY"]), 95, "characters", .00008m)]);
        yield return new("movie-sound", [new(Key(sound.Value.ProviderKey,sound.Value.Model), sound.Value.Enabled, 80, "job", null)]);
        yield return new("voice-enrollment", [new("runway/voice-clone", runway, 80, "job", null)]);
    }

    // A controller and queue admission share a scoped catalog. Pin its first decision,
    // then resolve only that exact profile in the worker, even if rankings later change.
    private T Select<T>(string task, T original, IEnumerable<(string Key, decimal? Price, T Profile)> options,
        GenerationJob? job) where T : class
    {
        var state = ProviderRouting.Read(policyDb, task);
        if (state == null)
        {
            if (job?.ProviderRoutingRevision != null || profiles.ContainsKey(task)) throw new RouteBlockedException();
            return original;
        }
        if (job != null && state.Revision != job.ProviderRoutingRevision) throw new RouteBlockedException();
        var pin = job == null ? profiles.GetValueOrDefault(task)?.Key : job.Provider + "/" + job.ProviderModel;
        var available = options.Where(p => p.Price is > 0 && (pin == null || pin == p.Key)).ToArray();
        // The worker already holds the full cost for this job. Do not count its own
        // reservation twice when the adapter revalidates its price and profile.
        if (job != null && admittedProfiles.TryGetValue(job.Id, out var held))
        {
            if (held.Department != task || held.Key != pin || held.Revision != state.Revision ||
                available.Length != 1 || available[0].Price > held.CostUsd) throw new RouteBlockedException();
            return available[0].Profile;
        }
        var picked = RouteRanking.Choose(state, available.Select(p => new RouteOption(p.Key,p.Price!.Value)));
        if (profiles.TryGetValue(task, out var existing) && existing != picked) throw new RouteBlockedException();
        if (available.Count(p => p.Key == picked.Key) != 1) throw new RouteBlockedException();
        profiles[task] = picked;
        return available.Single(p => p.Key == picked.Key).Profile;
    }

    public VoiceGenerationOptions Voice(VoiceGenerationInput input, GenerationJob? job = null) =>
        Select("voice", voice.Value, Voices().Where(v => Ready(v) && v.SupportedLanguages.Contains(input.Language, StringComparer.OrdinalIgnoreCase)
            && input.Text.Length <= v.MaxProviderTextCharacters)
            .Select(v => (Key(v.ProviderKey,v.Model), VoiceGenerationCostEstimator.Estimate(input,v).AmountUsd,v)), job);

    public MusicGenerationOptions Track(MusicGenerationInput input, GenerationJob? job = null) =>
        Select("music", music.Value, Music().Where(m => Ready(m) && input.DurationSeconds >= m.MinDurationSeconds && input.DurationSeconds <= m.MaxDurationSeconds)
            .Select(m => (Key(m.ProviderKey,m.Model), MusicPrice(m,input.DurationSeconds).AmountUsd,m)), job);

    private static string? JobTask(string type) => type.ToLowerInvariant() switch
    {
        GenerationJobTypes.ImageGenerate => "images",
        GenerationJobTypes.VoiceGenerate => "voice",
        GenerationJobTypes.MusicGenerate => "music",
        GenerationJobTypes.MovieVoiceEnroll => "voice-enrollment",
        GenerationJobTypes.MovieClipGenerate or GenerationJobTypes.MovieQuickGenerate => "movie-video",
        GenerationJobTypes.ResearchGenerate => "web-search",
        _ when GenerationJobTypes.MovieDialogueVoiceTypes.Contains(type) => "movie-dialogue",
        _ when GenerationJobTypes.MovieSoundTypes.Contains(type) => "movie-sound",
        _ => null
    };

    private static bool NeedsSearch(GenerationJob job)
    {
        try { return JsonSerializer.Deserialize<ResearchGenerationInput>(job.InputJson)?.UseWebSources != false; }
        catch (JsonException) { return true; }
    }

    private static string? WritingTask(GenerationJob job) => job.JobType.ToLowerInvariant() switch
    {
        GenerationJobTypes.DocumentGenerate => "documents",
        GenerationJobTypes.PresentationGenerate => "presentations",
        GenerationJobTypes.SocialGenerate => "social",
        GenerationJobTypes.ResearchGenerate => "research",
        _ => null
    };

    // A research job can have both web retrieval and writing. Freeze both rule revisions
    // without exposing either to public generation payloads.
    private Guid? Revision(GenerationJob job, RoutingSnapshot? primary)
    {
        if (WritingTask(job) is not { } task) return primary?.Revision;
        var writing = ProviderRouting.Read(policyDb, task);
        if (writing?.Rule.Mode == "Paused") throw new RouteBlockedException();
        if (primary == null) return writing?.Revision;
        if (writing == null) return primary.Revision;
        var combined = primary.Revision.ToByteArray().Concat(writing.Revision.ToByteArray()).ToArray();
        return new Guid(System.Security.Cryptography.SHA256.HashData(combined).AsSpan(0, 16));
    }

    public void Pin(GenerationJob job)
    {
        var task = JobTask(job.JobType);
        if (task == "web-search" && !NeedsSearch(job)) task = null;
        var policy = task == null ? null : ProviderRouting.Read(policyDb, task);
        try
        {
            job.ProviderRoutingRevision = Revision(job,policy);
            if (task == null) return;
            if (task == "movie-video" && (job.JobType == GenerationJobTypes.MovieClipGenerate || job.JobType == GenerationJobTypes.MovieQuickGenerate))
            {
                var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson);
                if (input?.RoutingRevision != policy?.Revision && (input?.SourceProductionVersionId != null || input?.RoutingRevision != null))
                    throw new RouteBlockedException();
            }
            if (policy == null && !profiles.ContainsKey(task)) return;
            if (policy == null || policy.Rule.Mode == "Paused") throw new RouteBlockedException();
            if (task == "voice" && VoiceGenerationContractMapper.TryDeserializeInput(job.InputJson,out var request) && request != null)
                Voice(request);
            if (task == "images") Image(JsonSerializer.Deserialize<ImageGenerationInput>(job.InputJson) ?? throw new RouteBlockedException());
            if (task == "music") Track(JsonSerializer.Deserialize<MusicGenerationInput>(job.InputJson) ?? throw new RouteBlockedException());
            if (task is "voice" or "music" or "images")
            {
                if (!profiles.TryGetValue(task, out var selected) || selected.Revision != policy.Revision
                    || job.EstimatedProviderCostUsd is not { } estimate || estimate < selected.CostUsd)
                    throw new RouteBlockedException();
                var ids = selected.Key.Split('/', 2);
                job.Provider = ids[0];
                job.ProviderModel = ids[1];
            }
        }
        catch (Exception ex) when (ex is RouteBlockedException or JsonException)
        {
            throw new GenerationJobValidationException("ROUTE_UNAVAILABLE", "No approved route is available for this request.");
        }
    }

    public async Task<DispatchLease?> AdmitJobAsync(TaslimDbContext db, GenerationJob job,
        GenerationCostEstimate quote, CancellationToken ct)
    {
        var task = JobTask(job.JobType);
        if (task == "web-search" && !NeedsSearch(job)) task = null;
        var state = task == null ? null : ProviderRouting.Read(policyDb, task);
        if (task != "movie-video" && job.ProviderRoutingRevision != Revision(job,state)) throw new RouteBlockedException();
        if (task == null || (state == null && (task != "movie-video" || job.ProviderRoutingRevision == null))) return null;
        string? key = null;
        if (task == "movie-video")
        {
            if (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(db.MovieVideoProviderExecutions,
                x => x.GenerationJobId == job.Id && x.ProviderJobId != null && x.ProviderJobId != "", ct)) return null;
            state = await movieAccess.ForActorAsync(state, job.CreatedByUserId);
            var input = JsonSerializer.Deserialize<MovieGenerationInput>(job.InputJson) ?? throw new RouteBlockedException();
            // Re-check consent before any new submission. Already-submitted
            // jobs above must still be recoverable if the user later opts out.
            if (MovieEconomyRender.IsBatch(input.SelectedProviderKey)
                && (job.JobType != GenerationJobTypes.MovieClipGenerate || input.SourceProductionVersionId == null
                    || input.RoutingRevision == null || input.SelectedProviderModelKey != MovieEconomyRender.Model
                    || !await MovieEconomyRender.AllowedAsync(db, job.CreatedByUserId, ct)))
                throw new RouteBlockedException();
            key = input.SelectedProviderKey + "/" + input.SelectedProviderModelKey;
            if (MovieOutputProfile.Find(input.SelectedProviderKey) is { } profile &&
                (input.SyncDialogue != null && (!profile.Sand || state?.Rule.MovieVoiceSync != true) ||
                 input.RoutingRevision == null || profile.Route != key || state?.Rule.Choices.SingleOrDefault(c => c.Key == key) is not { } allowed ||
                 MovieOutputProfile.Priority(allowed,input.QualityTier ?? "") == 0 ||
                 !profile.Supports(input.DurationSeconds,input.AspectRatio,input.TargetResolution ?? "")))
                throw new RouteBlockedException();
            if (input.RoutingRevision.HasValue && (input.RoutingRevision != job.ProviderRoutingRevision ||
                state?.Rule.Choices.SingleOrDefault(c => c.Key == key)?.MarkupPercent != input.RoutingMarkup))
                throw new RouteBlockedException();
        }
        if (state == null || job.ProviderRoutingRevision != Revision(job,state) || !quote.IsKnown || quote.Currency != "USD"
            || quote.AmountUsd is not > 0 || job.EstimatedProviderCostUsd is not { } cap || quote.AmountUsd > cap)
            throw new RouteBlockedException();
        if (task is "voice" or "music" or "images") key = job.Provider + "/" + job.ProviderModel;
        if (task == "movie-dialogue")
        {
            var voice = JsonSerializer.Deserialize<MovieDialogueVoiceInput>(job.InputJson)?.CastVoiceId;
            key = ElevenMovieVoice.Provider(voice, dialogue.Value.ProviderKey) == "elevenlabs"
                ? "elevenlabs/eleven_v4" : Key(dialogue.Value.ProviderKey, "dialogue");
        }
        if (task == "web-search")
        {
            var researchQuote = JsonSerializer.Deserialize<GenerationCostEstimate>(job.CostEstimateJson ?? "null");
            if (researchQuote is not { IsKnown: true, Currency: "USD" }) throw new RouteBlockedException();
            var prefix = "openai:" + SearchModel + ":";
            var search = researchQuote.Components.Where(c => c.RateKey?.StartsWith(prefix,StringComparison.Ordinal) == true
                || c.RateKey?.StartsWith("openai:web_search:",StringComparison.Ordinal) == true).ToArray();
            var searchCost = search.Sum(c => c.AmountUsd ?? 0m);
            if (search.Length != 3 || searchCost <= 0 || searchCost > cap) throw new RouteBlockedException();
            cap = searchCost;
        }
        var candidates = Departments().Single(d => d.Name == task).Candidates;
        var pick = RouteRanking.Choose(state,candidates.Where(c => c.Ready && (key == null || c.Key == key))
            .Select(c => new RouteOption(c.Key,cap)));
        var lease = await routing.ReserveAsync(pick,ct,job.Id);
        if (task is "voice" or "music" or "images") admittedProfiles[job.Id] = pick;
        return lease;
    }
}
