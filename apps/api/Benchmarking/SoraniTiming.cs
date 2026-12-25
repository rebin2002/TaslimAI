using System.Diagnostics;
using Taslim.Api.Files;

namespace Taslim.Api.Benchmarking;

// Only called with a measurement from the owner ledger. No provider client, user
// paths, prompt text or credentials enter the media process.
public static class SoraniTiming
{
    private const int MaxVideoBytes = 64 * 1024 * 1024;
    private static readonly SemaphoreSlim Slot = new(1, 1);
    public static string Output(Guid id) => $"private/owner-model-tests/{id:N}-method2-v1.mp4";
    // Keep previews distinct, including on retries after a crash between storage and ledger updates.
    public static string PartialOutput(Guid id) => $"private/owner-model-tests/{id:N}-method2-partial-v1.mp4";

    public static async Task<string> PrepareAsync(IFileStorageService storage, Guid id, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        try
        {
            await Slot.WaitAsync(token);
            try
            {
                if (await storage.ExistsAsync(Output(id), token)) return "ready";
                if (await storage.ExistsAsync(PartialOutput(id), token)) return "partial";
                var dir = Directory.CreateTempSubdirectory("taslim-timing-");
                try
                {
                    await StageAsync(storage, ModelTestLedger.PathFor(id), Path.Combine(dir.FullName, "source.mp4"),
                        MaxVideoBytes, token);
                    await StageAsync(storage, ModelTestLedger.VoicePath(id), Path.Combine(dir.FullName, "voice.wav"),
                        SoraniTrack.MaxBytes, token);
                    var code = await RunAsync(dir.FullName, token);
                    if (code is not (0 or 3)) return code == 2 ? "review" : "unavailable";
                    await using var result = File.OpenRead(Path.Combine(dir.FullName, "timed.mp4"));
                    if (result.Length is < 1024 or > MaxVideoBytes + 1024 * 1024) return "unavailable";
                    await storage.StoreAsync(code == 3 ? PartialOutput(id) : Output(id), result, token);
                    return code == 3 ? "partial" : "ready";
                }
                finally { dir.Delete(recursive: true); }
            }
            finally { Slot.Release(); }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The owner can retry using the private files without another render.
            return "unavailable";
        }
    }

    private static async Task StageAsync(IFileStorageService storage, string key, string path, int limit, CancellationToken ct)
    {
        await using var source = await storage.OpenReadAsync(key, ct) ?? throw new FileNotFoundException();
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var block = new byte[65536];
        int count;
        while ((count = await source.ReadAsync(block.AsMemory(), ct)) > 0)
        {
            if ((limit -= count) < 0) throw new InvalidDataException();
            await destination.WriteAsync(block.AsMemory(0, count), ct);
        }
    }

    private static async Task<int> RunAsync(string directory, CancellationToken ct)
    {
        var info = new ProcessStartInfo("/usr/bin/python3") {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-I", "-B", Path.Combine(AppContext.BaseDirectory, "Benchmarking", "sorani_timing.py") }
        };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["OPENBLAS_NUM_THREADS"] = "1";
        info.Environment["OMP_NUM_THREADS"] = "1";
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return process.ExitCode;
    }
}
