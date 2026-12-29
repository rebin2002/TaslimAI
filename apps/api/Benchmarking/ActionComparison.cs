using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Assets;
using Taslim.Api.Authorization;
using Taslim.Api.Files;
using Taslim.Api.Movies;
using Taslim.Api.Persistence;

namespace Taslim.Api.Benchmarking;

public sealed record ActionTrack(Guid MovieId, string Revision);

// Client input identifies a selection, never an asset path, WAV payload or supplier URL.
public sealed class ActionComparison(TaslimDbContext db, WorkspaceAccessService access, IAssetService assets,
    IFileStorageService storage, IOptions<MovieFinalAssemblyOptions> assembly)
{
    public const string Scenario = "action-voices-v1";
    public const string ReviewError = "Select a 10-second Quick Movie with current, approved character recordings.";
    public static string Output(Guid id) => $"private/owner-model-tests/{id:N}-action-v1.mp4";

    private IQueryable<MovieProject> Owned(Guid actor) => db.MovieProjects.AsNoTracking().Where(m =>
        m.CreatedByUserId == actor && m.Mode == MovieProjectModes.Quick && m.DurationSeconds == 10 && m.ArchivedAt == null);

    public async Task<object[]> Options(Guid actor, CancellationToken ct)
    {
        var movies = await Owned(actor).Where(m => m.Scenes.Any(s => s.Shots.Any()))
            .OrderByDescending(m => m.UpdatedAt).Take(20).ToListAsync(ct);
        var list = new List<object>();
        foreach (var movie in movies)
        {
            if (!await access.IsMemberAsync(actor, movie.WorkspaceId, ct)) continue;
            var review = await QuickMovieSpeech.ReviewAsync(db, movie.Id, 10, ct);
            if (review is { Recorded: true, Error: null, Revision: not null })
                list.Add(new { movie.Id, movie.Title, review.Revision, review.Direction });
        }
        return list.ToArray();
    }

    internal async Task<(TestVideoInput Input, byte[]? Voice)?> Prepare(Guid actor, TestVideoInput input,
        bool renderTrack, CancellationToken ct)
    {
        if (input.Action is not { } track) return (input, null);
        var movie = await Owned(actor).SingleOrDefaultAsync(m => m.Id == track.MovieId, ct);
        if (movie == null || !await access.IsMemberAsync(actor, movie.WorkspaceId, ct)) return null;
        var review = await QuickMovieSpeech.ReviewAsync(db, movie.Id, 10, ct);
        if (review.Error != null || review.Revision != track.Revision || review.Cues is not { Length: > 0 }) return null;
        var directed = input with { Prompt = input.Prompt + "\n" + review.Direction };
        if (!ModelTestProvider.Valid(directed)) return null;
        if (!renderTrack) return (directed, null);
        try
        {
            var voice = await MovieVoiceTiming.ReferenceAsync(actor, movie, 10, review.Cues, assets, storage, assembly.Value, ct);
            return (directed, voice);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    // Preserve the raw provider receipt and never repeat generation if local processing fails.
    internal async Task<string> Mix(Guid id, long bytes, CancellationToken ct)
    {
        const int maxBytes = 64 * 1024 * 1024;
        if (bytes is <= 0 or > maxBytes) return "unavailable";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("taslim-action-");
        try
        {
            var picture = Path.Combine(directory.FullName, "source.mp4");
            var wav = Path.Combine(directory.FullName, "voice.wav");
            var output = Path.Combine(directory.FullName, "mixed.mp4");
            await using (var input = await storage.OpenReadAsync(ModelTestLedger.PathFor(id), token) ?? throw new IOException())
                await QuickMovieSpeech.CopyExactAsync(input, picture, bytes, token);
            await using (var input = await storage.OpenReadAsync(ModelTestLedger.VoicePath(id), token) ?? throw new IOException())
            {
                await using var file = File.Create(wav);
                await input.CopyToAsync(file, token);
                if (file.Length is <= 44 or > 1500000) throw new InvalidDataException();
            }
            var video = new MovieVideoProviderOutput("video/mp4", "source.mp4", bytes,
                _ => Task.FromResult<Stream>(File.OpenRead(picture)), 10, null, null, null, null, null, null);
            MovieVideoProviderOutput? aligned = null;
            try
            {
                using var timing = CancellationTokenSource.CreateLinkedTokenSource(token);
                timing.CancelAfter(TimeSpan.FromSeconds(50));
                aligned = await MovieVoiceTiming.AlignAsync(video, await File.ReadAllBytesAsync(wav, token), 10,
                    assembly.Value, maxBytes, timing.Token);
            }
            catch (Exception) when (!token.IsCancellationRequested) { /* Keep original picture timing. */ }
            if (aligned != null)
            {
                picture = Path.Combine(directory.FullName, "aligned.mp4");
                await using var input = await aligned.OpenReadAsync(token);
                await QuickMovieSpeech.CopyExactAsync(input, picture, aligned.SizeBytes, token);
            }
            var command = MovieDialogueDub.Build(picture, false, 10, [new(id, id, 0, 10000)],
                new Dictionary<Guid, string> { [id] = wav }, output, "action");
            await new FfmpegMovieFinalAssemblyExecutor(assembly).RunFfmpegAsync(command, token);
            await using var result = File.OpenRead(output);
            if (result.Length is < 1024 or > maxBytes + 1048576) throw new InvalidDataException();
            await storage.StoreAsync(Output(id), result, token);
            return aligned != null ? "adjusted" : "original";
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return "unavailable"; }
        finally { directory.Delete(true); }
    }
}
