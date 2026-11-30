using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Taslim.PdfExtractionWorker;

/// <summary>
/// Stages one PDF and delegates all PdfPig work to a fresh child process. The child is killed as a
/// process tree on deadline/cancellation, and the bounded slot is not released until it is reaped.
/// </summary>
public sealed class PdfExtractionSupervisor : IAsyncDisposable
{
    private readonly PdfWorkerOptions options;
    private readonly ConcurrencyLimiter capacity;
    private readonly Func<string, ProcessStartInfo> createChildStartInfo;
    private int activeWorkers;
    private bool disposed;

    public PdfExtractionSupervisor(PdfWorkerOptions options)
        : this(options, CreateParserChildStartInfo)
    {
    }

    internal PdfExtractionSupervisor(PdfWorkerOptions options, Func<string, ProcessStartInfo> createChildStartInfo)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.MaxConcurrency is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(options), "Concurrency must be between one and eight.");
        if (options.TimeoutMilliseconds is < 1 or > 600_000) throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be between one and 600,000 milliseconds.");
        if (options.MaxExtractedTextCharacters is < 1_000 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(options), "Output text bound must be between 1,000 and 1,000,000 characters.");
        this.createChildStartInfo = createChildStartInfo ?? throw new ArgumentNullException(nameof(createChildStartInfo));
        capacity = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = options.MaxConcurrency,
            QueueLimit = 7,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    }

    public int ActiveWorkers => Volatile.Read(ref activeWorkers);
    public int MaximumConcurrency => options.MaxConcurrency;
    public long MaximumInputBytes => options.MaxInputBytes;
    public int TimeoutMilliseconds => options.TimeoutMilliseconds;

    public async Task<PdfExtractionResult> ExtractAsync(Stream content, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();

        if (options.RequireFiniteContainerMemoryLimit && ContainerMemoryLimit.ReadFiniteLimitBytes() is null)
            return PdfExtractionResult.Failed();

        // Queue small bursts before reading or staging their bodies. The wait gets a
        // separate budget so a queued valid document still gets its full parser deadline.
        using var lease = await AcquireSlotAsync(cancellationToken);
        if (lease?.IsAcquired != true) return PdfExtractionResult.Busy();

        Interlocked.Increment(ref activeWorkers);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.TimeoutMilliseconds);
        string? stagedPath = null;
        try
        {
            stagedPath = Path.Combine(Path.GetTempPath(), $"taslim-pdf-{Guid.NewGuid():N}.pdf");
            await StageBoundedAsync(content, stagedPath, deadline.Token);
            return await RunChildAsync(stagedPath, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return PdfExtractionResult.Failed();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            return PdfExtractionResult.Failed();
        }
        finally
        {
            if (stagedPath is not null) TryDelete(stagedPath);
            Interlocked.Decrement(ref activeWorkers);
        }
    }

    private async Task<RateLimitLease?> AcquireSlotAsync(CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await capacity.AcquireAsync(1, wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            capacity.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    private async Task StageBoundedAsync(Stream content, string path, CancellationToken cancellationToken)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await content.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            total = checked(total + read);
            if (total > options.MaxInputBytes) throw new InvalidDataException("PDF input exceeds the existing upload limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        await output.FlushAsync(cancellationToken);
    }

    private async Task<PdfExtractionResult> RunChildAsync(string stagedPath, CancellationToken requestCancellation)
    {
        using var process = new Process { StartInfo = createChildStartInfo(stagedPath), EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) return PdfExtractionResult.Failed();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return PdfExtractionResult.Failed();
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(requestCancellation);
        }
        catch (OperationCanceledException)
        {
            await KillProcessTreeAndReapAsync(process);
            await DrainOutputAsync(stdoutTask, stderrTask);
            throw;
        }
        finally
        {
            if (!HasExited(process)) await KillProcessTreeAndReapAsync(process);
        }

        var stdout = await stdoutTask;
        _ = await stderrTask; // Drain, but never surface diagnostics to the API boundary.
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return PdfExtractionResult.Failed();

        try
        {
            return JsonSerializer.Deserialize<PdfExtractionResult>(stdout, PdfWorkerJson.Options) ?? PdfExtractionResult.Failed();
        }
        catch (JsonException)
        {
            return PdfExtractionResult.Failed();
        }
    }

    private static async Task KillProcessTreeAndReapAsync(Process process)
    {
        if (!HasExited(process))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The worker can exit between HasExited and Kill; the wait below is authoritative.
            }
            catch (Win32Exception)
            {
                // Re-check/wait below. Do not release capacity while the root child remains alive.
            }
        }

        if (!HasExited(process))
        {
            try { await process.WaitForExitAsync(CancellationToken.None); }
            catch (InvalidOperationException) { }
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static async Task DrainOutputAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try { await Task.WhenAll(stdoutTask, stderrTask); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static ProcessStartInfo CreateParserChildStartInfo(string stagedPath)
    {
        var workerAssembly = typeof(PdfExtractionSupervisor).Assembly.Location;
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(workerAssembly);
        startInfo.ArgumentList.Add("--pdf-parser-child");
        startInfo.ArgumentList.Add(stagedPath);
        return startInfo;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
