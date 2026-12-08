using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed class RunwayMovieDialogueProvider(RunwayMovieVideoProvider runway, TaslimDbContext db,
    IOptions<MovieDialogueVoiceOptions> options, IOptions<MovieVideoOptions> runwayOptions) : IMovieDialogueVoiceProvider
{
    public string Key => "runway";
    public static readonly string[] Languages = ["ar", "en", "zh"];
    private const string Model = "eleven_v4";

    public GenerationCostEstimate EstimateCost(int textCharacters)
    {
        if (!runway.IsAvailable || !options.Value.Enabled || options.Value.ProviderKey != Key || runwayOptions.Value.CreditUsd <= 0
            || textCharacters is <= 0 or > 5000)
            return GenerationCostEstimate.Unknown("movie_dialogue_price_unavailable");
        // Published Runway rate from 2026-10-12, five credits per thousand characters, one-credit minimum.
        var credits = Math.Max(1m, decimal.Ceiling(textCharacters * 5m / 1000m));
        var usd = credits * runwayOptions.Value.CreditUsd;
        return new(true, usd, UsageCurrencies.Usd, "runway-eleven-v4-2026-10-12", null, "runway-audio",
            [new(GenerationCostDimension.VoiceCharacters, credits, "credits", runwayOptions.Value.CreditUsd, usd, Model)]);
    }

    public async Task<MovieDialogueVoiceProviderResult> GenerateAsync(MovieDialogueVoiceProviderRequest request, CancellationToken cancellationToken = default)
    {
        var voice = await MoviePrivateVoices.ResolveAsync(db, request.UserId ?? Guid.Empty, request.CastVoiceId, cancellationToken);
        var estimate = EstimateCost(request.Text.Length);
        if (voice?.Provider != Key || !Languages.Contains(request.Language) || estimate.AmountUsd is not decimal usd || request.TakeId is not Guid id)
            throw new MovieDialogueVoiceProviderUnavailableException();

        var clock = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(8));
        var token = budget.Token;
        var takes = db.MovieDialogueTakes.Where(t => t.Id == id && t.MovieDialogueLineId == request.MovieDialogueLineId);
        // Claim the single billable submit. A lost response must never cause a second POST on worker recovery.
        var claimed = await takes.Where(t => t.ProviderTaskId == null).ExecuteUpdateAsync(s => s.SetProperty(t => t.ProviderTaskId, Guid.Empty), token);
        Guid taskId;
        if (claimed == 1)
        {
            var seed = BinaryPrimitives.ReadUInt32LittleEndian((request.MovieCharacterId ?? request.MovieDialogueLineId).ToByteArray()) & int.MaxValue;
            object identity = MoviePrivateVoices.IsPrivate(voice.Id) ? new { type = "custom", id = voice.Voice } : new { type = "runway-preset", presetId = voice.Voice };
            taskId = await runway.SubmitSpeechAsync(new { model = Model, promptText = request.Text, languageCode = request.Language,
                voice = identity, seed }, token);
            await takes.Where(t => t.ProviderTaskId == Guid.Empty).ExecuteUpdateAsync(s => s.SetProperty(t => t.ProviderTaskId, taskId), CancellationToken.None);
        }
        else
        {
            taskId = await takes.Select(t => t.ProviderTaskId).SingleOrDefaultAsync(token) ?? Guid.Empty;
            if (taskId == Guid.Empty) throw new MovieDialogueVoiceProviderUnavailableException();
        }
        while (true)
        {
            var status = await runway.GetStatusAsync(taskId.ToString(), token);
            if (status.Status == MovieVideoProviderJobStatus.Succeeded)
            {
                var audio = await runway.ReadSpeechAsync(taskId, status, Math.Clamp(options.Value.MaxOutputBytes, 1, 10 * 1024 * 1024), token);
                var usage = new MovieDialogueVoiceProviderUsage(Model, request.Text.Length, audio.Content.Length, (int)clock.ElapsedMilliseconds,
                    usd, status.ActualCostUsd, UsageCurrencies.Usd, status.ActualCostUsd.HasValue ? UsageCostBasis.Actual : UsageCostBasis.Estimated);
                if (audio.DurationMs > request.EndMilliseconds - request.StartMilliseconds)
                    throw new MovieDialogueVoiceOutputInvalidException(new(Key, Model, request.Text.Length, null, audio.Content.Length, usd,
                        status.ActualCostUsd, (int)clock.ElapsedMilliseconds, "duration_exceeded", false, Currency: UsageCurrencies.Usd, CostBasis: usage.CostBasis));
                return new(audio.Content, audio.Format == "wav" ? "audio/wav" : "audio/mpeg", audio.Format, audio.DurationMs, usage);
            }
            if (status.Status is MovieVideoProviderJobStatus.Failed or MovieVideoProviderJobStatus.Cancelled)
                throw new MovieDialogueVoiceProviderUnavailableException();
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(runwayOptions.Value.StatusPollIntervalSeconds, 1, 15)), token);
        }
    }
}
