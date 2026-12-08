using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public sealed class MovieAccountVoice
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = "";
    public byte[] Sample { get; set; } = [];
    public Guid? ProviderVoiceId { get; set; }
    public bool Submitted { get; set; }
    public bool Ready { get; set; }
    public Guid? JobId { get; set; }
    public GenerationJob? Job { get; set; }
    public DateTime CreatedAt { get; set; }
}

public static class MoviePrivateVoices
{
    public const string Prefix = "private:";
    public const int Rate = 16000;
    public const int MaxBytes = 44 + 90 * Rate * 2;

    // The browser decodes MP3 and microphone input into canonical mono 16-bit PCM.
    public static bool ValidSample(byte[] wav)
    {
        var bytes = wav.AsSpan();
        if (bytes.Length < 44 + 10 * Rate * 2 || bytes.Length > MaxBytes || bytes.Length % 2 != 0) return false;
        return bytes.StartsWith("RIFF"u8) && BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) == bytes.Length - 8
            && bytes[8..].StartsWith("WAVEfmt "u8) && BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]) == 16
            && BinaryPrimitives.ReadInt16LittleEndian(bytes[20..]) == 1 && BinaryPrimitives.ReadInt16LittleEndian(bytes[22..]) == 1
            && BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]) == Rate && BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]) == Rate * 2
            && BinaryPrimitives.ReadInt16LittleEndian(bytes[32..]) == 2 && BinaryPrimitives.ReadInt16LittleEndian(bytes[34..]) == 16
            && bytes[36..].StartsWith("data"u8) && BinaryPrimitives.ReadInt32LittleEndian(bytes[40..]) == bytes.Length - 44;
    }

    public static bool IsPrivate(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    public static async Task<MovieCastVoice?> ResolveAsync(TaslimDbContext db, Guid userId, string? id, CancellationToken token)
    {
        if (!IsPrivate(id)) return MovieCastVoices.Find(id);
        if (!Guid.TryParseExact(id![Prefix.Length..], "D", out var key)) return null;
        var row = await db.Set<MovieAccountVoice>().AsNoTracking().Where(v => v.Id == key && v.UserId == userId && v.Ready && v.ProviderVoiceId != null
                && v.Job != null && v.Job.Status == GenerationJobStatus.Succeeded)
            .Select(v => new { v.Name, v.ProviderVoiceId }).SingleOrDefaultAsync(token);
        return row is null ? null : new MovieCastVoice(Prefix + key, "runway", row.ProviderVoiceId!.Value.ToString(), row.Name);
    }

    public static async Task<string?> ValidateAssignmentAsync(TaslimDbContext db, Guid userId, string? id, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return (await ResolveAsync(db, userId, id.Trim(), token))?.Id
            ?? throw new MovieStudioValidationException("Choose an available voice from your cast voice library.");
    }
}

public sealed class MovieVoiceEnrollmentHandler(TaslimDbContext db, RunwayMovieVideoProvider runway,
    IOptions<MovieVideoOptions> video, IOptions<MovieDialogueVoiceOptions> dialogue) : IGenerationJobHandler
{
    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.MovieVoiceEnroll, StringComparison.OrdinalIgnoreCase);
    public string? ProviderKeyForAttempt(GenerationJob job) => "runway";
    public string? ProviderModelForAttempt(GenerationJob job) => "voice-clone";
    public GenerationCostEstimate Estimate()
    {
        if (!dialogue.Value.Enabled || dialogue.Value.ProviderKey != "runway" || !runway.IsAvailable || video.Value.CreditUsd <= 0)
            return GenerationCostEstimate.Unknown("private_voice_unavailable");
        var usd = 50m * video.Value.CreditUsd;
        return new(true, usd, UsageCurrencies.Usd, "runway-voice-clone-50-credits", null, "runway", [
            new(GenerationCostDimension.ProviderFixed, 50, "credits", video.Value.CreditUsd, usd, "voice-clone")]);
    }
    public GenerationCostEstimate EstimateProviderCostForAttempt(GenerationJob job) => Estimate();

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        if (Estimate().AmountUsd is not decimal amount || job.EstimatedProviderCostUsd is not decimal approved || amount > approved)
            throw new MovieDialogueVoiceProviderUnavailableException();
        var records = db.Set<MovieAccountVoice>().Where(v => v.UserId == job.CreatedByUserId && v.JobId == job.Id);
        var row = await records.AsNoTracking().SingleAsync(cancellationToken);
        if (!row.Ready)
        {
            var remote = row.ProviderVoiceId;
            if (remote is null)
            {
                // Runway does not support replaying a billable voice-create request. Atomically claim it before transmission.
                var claimed = await records.Where(v => !v.Submitted).ExecuteUpdateAsync(u => u.SetProperty(v => v.Submitted, true), cancellationToken);
                if (claimed != 1) throw new InvalidOperationException("The earlier voice creation request could not be confirmed.");
                remote = await runway.CreatePrivateVoiceAsync(row.Id, row.Sample, cancellationToken);
                await records.ExecuteUpdateAsync(u => u.SetProperty(v => v.ProviderVoiceId, remote), CancellationToken.None);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            progress.Report(30);
            while (true)
            {
                var status = await runway.PrivateVoiceStatusAsync(remote.Value, timeout.Token);
                if (status == "READY") break;
                if (status != "PROCESSING") throw new InvalidOperationException("The voice provider could not prepare this voice.");
                await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            }
            await records.ExecuteUpdateAsync(u => u.SetProperty(v => v.Ready, true), CancellationToken.None);
        }
        return new GenerationHandlerResult("{}", [], new Taslim.Api.Ai.AiUsageMetadata("runway", "voice-clone", null, null, null, amount, null, 0,
            "succeeded", true, Currency: UsageCurrencies.Usd, CostBasis: UsageCostBasis.Estimated));
    }
}
