using System.Diagnostics;
using System.Text.Json;

namespace Taslim.Api.Music;

// Scoped, self-contained server-side primitive for issue #708 acceptance criterion 3:
// a future Music Studio reference MP4/MOV must be reduced to its private audio track on the
// server and must never be passed whole to an AI model. This file intentionally wires to
// nothing: no route, DI registration, generation admission, provider capability, billing,
// storage or UI change is introduced here. It exposes one injectable seam
// (IMusicReferenceVideoAudioProcessor) so admission logic can later depend on a mockable
// extraction contract, plus a safe ffmpeg/ffprobe implementation that is not yet registered.
//
// Security posture:
// - Only a caller-authorized private source handle is accepted. The handle can be created
//   only from the exact already-opened stream returned by the authorized storage layer;
//   the extractor never resolves or re-opens a source by name. No URL or name-controlled file
//   path ever reaches this API.
// - Type (ISO-BMFF video only), declared size, actual size, container, duration and the
//   presence of at least one decodable audio track are all validated before extraction is
//   attempted, so a silent or malformed video never reaches the encoder.
// - Media work runs through a typed argument list (ProcessStartInfo.ArgumentList with
//   UseShellExecute=false); no command string is ever handed to a shell. Temporary file names
//   are server-generated, never caller data.
// - Processor failures surface only fixed sanitized codes; raw stderr, temp paths and any
//   nested exception content are dropped so content and secrets cannot leak.
// - The private temp workspace is removed on ordinary success/failure. If process-tree
//   termination or pipe draining cannot be confirmed, cleanup fails observably and the
//   workspace is preserved rather than removed while a child may still write to it.

public static class MusicReferenceVideoAudioExtractionCodes
{
    public const string InvalidSource = "reference_video_source_invalid";
    public const string UnsupportedMediaType = "reference_video_media_type_unsupported";
    public const string InputTooLarge = "reference_video_input_too_large";
    public const string MalformedContainer = "reference_video_container_malformed";
    public const string MissingAudioTrack = "reference_video_audio_track_missing";
    public const string InvalidDuration = "reference_video_duration_invalid";
    public const string InputTooLong = "reference_video_input_too_long";
    public const string ProcessorTimeout = "reference_video_processor_timeout";
    public const string ProcessorFailed = "reference_video_processor_failed";
    public const string OutputTooLarge = "reference_video_output_too_large";
    public const string OutputEmpty = "reference_video_output_empty";
    public const string StagingTimeout = "reference_video_staging_timeout";
    public const string ProcessorCleanupFailed = "reference_video_processor_cleanup_failed";
    public const string CleanupFailed = "reference_video_cleanup_failed";
}

/// <summary>Fail-closed extraction failure carrying only a stable public code and a fixed
/// sanitized message; never chains the underlying processor exception.</summary>
public sealed class MusicReferenceVideoAudioExtractionException : Exception
{
    public MusicReferenceVideoAudioExtractionException(string code)
        : this(code, preservePrivateWorkspace: false)
    {
    }

    internal MusicReferenceVideoAudioExtractionException(string code, bool preservePrivateWorkspace)
        : base(code switch
        {
            MusicReferenceVideoAudioExtractionCodes.InvalidSource => "The reference video source is not valid.",
            MusicReferenceVideoAudioExtractionCodes.UnsupportedMediaType => "Only MP4 and MOV reference videos are supported.",
            MusicReferenceVideoAudioExtractionCodes.InputTooLarge => "The reference video is too large.",
            MusicReferenceVideoAudioExtractionCodes.MalformedContainer => "The reference video could not be read as a valid media container.",
            MusicReferenceVideoAudioExtractionCodes.MissingAudioTrack => "The reference video does not contain an audio track.",
            MusicReferenceVideoAudioExtractionCodes.InvalidDuration => "The reference video duration is invalid.",
            MusicReferenceVideoAudioExtractionCodes.InputTooLong => "The reference video is too long.",
            MusicReferenceVideoAudioExtractionCodes.ProcessorTimeout => "The reference video audio extraction timed out.",
            MusicReferenceVideoAudioExtractionCodes.ProcessorFailed => "The reference video audio extraction failed.",
            MusicReferenceVideoAudioExtractionCodes.OutputTooLarge => "The extracted audio exceeds the allowed size.",
            MusicReferenceVideoAudioExtractionCodes.OutputEmpty => "The extracted audio is empty.",
            MusicReferenceVideoAudioExtractionCodes.StagingTimeout => "Staging the reference video timed out.",
            MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed => "The reference video processor could not be safely stopped.",
            MusicReferenceVideoAudioExtractionCodes.CleanupFailed => "The reference video extraction resources could not be cleaned up.",
            _ => "The reference video audio extraction could not be completed."
        })
    {
        Code = code;
        PreservePrivateWorkspace = preservePrivateWorkspace;
    }

    public string Code { get; }
    internal bool PreservePrivateWorkspace { get; }
}

/// <summary>A caller-authorized reference video that already lives in private storage.
/// Deliberately exposes no Url, WorkspaceId, AssetId, original name or host-controllable file
/// path; construction requires an already-opened, authorized stream.</summary>
public sealed class MusicReferenceVideoAudioSource
{
    public const string Mp4MediaType = "video/mp4";
    public const string QuickTimeMediaType = "video/quicktime";

    private Stream? content;

    private MusicReferenceVideoAudioSource(Stream content, string mediaType, long declaredSizeBytes)
    {
        this.content = content;
        MediaContentType = mediaType;
        DeclaredSizeBytes = declaredSizeBytes;
    }

    public string MediaContentType { get; }
    public long DeclaredSizeBytes { get; }

    /// <summary>Wraps a stream the caller has already authorized and opened from private
    /// storage (for example a just-downloaded reference upload). The stream and declared size
    /// must be positive and the media type must be an allowed reference video type.</summary>
    public static MusicReferenceVideoAudioSource FromAuthorizedPrivateStream(Stream content, long declaredSizeBytes, string mediaContentType)
    {
        if (content is null)
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidSource);
        try
        {
            if (!content.CanRead)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidSource);
            if (declaredSizeBytes <= 0)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidSource);
            var normalized = NormalizeMediaType(mediaContentType);
            if (normalized is null)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.UnsupportedMediaType);
            return new MusicReferenceVideoAudioSource(content, normalized, declaredSizeBytes);
        }
        catch (MusicReferenceVideoAudioExtractionException)
        {
            DisposeRejectedStream(content);
            throw;
        }
        catch
        {
            DisposeRejectedStream(content);
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidSource);
        }
    }

    internal Stream OpenStream()
    {
        return Interlocked.Exchange(ref content, null) ?? throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidSource);
    }

    internal void DisposeOwnedStream()
    {
        Interlocked.Exchange(ref content, null)?.Dispose();
    }

    internal async Task<long> CopyToAsync(Stream target, long hardLimitBytes, ProbeHeaderCapture header, CancellationToken cancellationToken)
    {
        var source = OpenStream();
        try
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (read > hardLimitBytes - total)
                    throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InputTooLarge);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
                header.Offer(buffer, read);
            }
            return total;
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void DisposeRejectedStream(Stream content)
    {
        try
        {
            content.Dispose();
        }
        catch
        {
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.CleanupFailed);
        }
    }

    /// <summary>Retains only the first fixed number of bytes of the staged file for the
    /// container magic check; media content itself is never buffered beyond the stream.</summary>
    internal sealed class ProbeHeaderCapture
    {
        private readonly byte[] buffer;
        private int filled;

        public ProbeHeaderCapture(int capacity)
        {
            buffer = new byte[capacity];
        }

        public void Offer(byte[] chunk, int length)
        {
            if (filled >= buffer.Length)
                return;
            var take = Math.Min(length, buffer.Length - filled);
            Array.Copy(chunk, 0, buffer, filled, take);
            filled += take;
        }

        public byte[] Snapshot()
        {
            return buffer.AsSpan(0, filled).ToArray();
        }
    }

    private static string? NormalizeMediaType(string? mediaContentType)
    {
        return mediaContentType?.Trim().ToLowerInvariant() switch
        {
            Mp4MediaType => Mp4MediaType,
            QuickTimeMediaType => QuickTimeMediaType,
            _ => null,
        };
    }
}

/// <summary>Result of a structural probe of a reference video container. Values are
/// media-metadata only; they carry no audio or video content.</summary>
public sealed record MusicReferenceVideoProbeResult(string ContainerName, double DurationSeconds, int DecodableAudioTrackCount);

/// <summary>Immutable, fully validated plan for the audio-only extraction. The command is a
/// typed argument vector, never a shell string; consumers may re-check that no argument is a
/// URL and that video output is disabled before delegating to a processor.</summary>
public sealed record MusicReferenceVideoExtractionPlan(
    string InputFilePath,
    string OutputFilePath,
    IReadOnlyList<string> ArgumentList,
    TimeSpan ProcessTimeout,
    long MaxOutputBytes);

/// <summary>The injectable seam used for media work so admission logic is unit-testable with a
/// fake and no inference, provider or billing dependency is reachable from this primitive.</summary>
public interface IMusicReferenceVideoAudioProcessor
{
    Task<MusicReferenceVideoProbeResult> ProbeAsync(string inputFilePath, CancellationToken cancellationToken);
    Task<int> ExtractAudioAsync(MusicReferenceVideoExtractionPlan plan, CancellationToken cancellationToken);
}

/// <summary>Server-side extraction result: the private audio track as bounded bytes plus the
/// plan metadata that produced it. The temp workspace is already cleaned when this is returned.</summary>
public sealed record MusicReferenceVideoAudioExtractionResult(
    byte[] AudioBytes,
    string AudioContentType,
    TimeSpan SourceDuration,
    MusicReferenceVideoExtractionPlan Plan);

public sealed class MusicReferenceVideoAudioExtractionOptions
{
    internal const long HardMaxInputBytes = 200L * 1024 * 1024;
    internal const long HardMaxOutputBytes = 64L * 1024 * 1024;
    internal const double HardMaxDurationSeconds = 600;
    internal const int HardMaxProcessTimeoutSeconds = 120;
    internal const int HardMaxStagingTimeoutSeconds = 120;
    private const long EncodedAudioOverheadAllowanceBytes = 64 * 1024;

    public long MaxInputBytes { get; init; } = 200L * 1024 * 1024;
    public long MaxOutputBytes { get; init; } = 64L * 1024 * 1024;
    public double MinDurationSeconds { get; init; } = 0.5;
    public double MaxDurationSeconds { get; init; } = 600;
    public int ProcessTimeoutSeconds { get; init; } = 120;
    public int StagingTimeoutSeconds { get; init; } = 30;
    public int AudioBitrateKbps { get; init; } = 192;

    internal void Validate()
    {
        if (MaxInputBytes <= 0 || MaxInputBytes > HardMaxInputBytes
            || MaxOutputBytes <= 0 || MaxOutputBytes > HardMaxOutputBytes
            || !double.IsFinite(MinDurationSeconds) || MinDurationSeconds <= 0
            || !double.IsFinite(MaxDurationSeconds) || MaxDurationSeconds < MinDurationSeconds
            || MaxDurationSeconds > HardMaxDurationSeconds
            || ProcessTimeoutSeconds is <= 0 or > HardMaxProcessTimeoutSeconds
            || StagingTimeoutSeconds is <= 0 or > HardMaxStagingTimeoutSeconds
            || AudioBitrateKbps is < 32 or > 320)
            throw new InvalidOperationException("The reference video audio extraction options are invalid.");

        var encodedAudioBudget = Math.Ceiling(MaxDurationSeconds * AudioBitrateKbps * 1000d / 8d);
        if (!double.IsFinite(encodedAudioBudget)
            || encodedAudioBudget + EncodedAudioOverheadAllowanceBytes > MaxOutputBytes)
            throw new InvalidOperationException("The reference video audio extraction limits are inconsistent.");
    }
}

/// <summary>Validates an authorized private reference video and extracts only its audio track.
/// Deterministic and side-effect free apart from a private temp workspace, removed after normal
/// completion and preserved only if process termination cannot be confirmed.</summary>
public sealed class MusicReferenceVideoAudioExtractor
{
    // ISO base media file format: four size bytes followed by the 'ftyp' box at offset 4.
    // Both MP4 and QuickTime reference videos are required to match before any work.
    private static readonly byte[] FtypMagic = "ftyp"u8.ToArray();
    private static readonly string[] AllowedContainerNames = ["mp4", "mov"];
    private const long ProbeReadBytes = 4096;

    private readonly MusicReferenceVideoAudioExtractionOptions options;
    private readonly IMusicReferenceVideoAudioProcessor processor;

    public MusicReferenceVideoAudioExtractor(MusicReferenceVideoAudioExtractionOptions options, IMusicReferenceVideoAudioProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(processor);
        options.Validate();
        this.options = options;
        this.processor = processor;
    }

    public async Task<MusicReferenceVideoAudioExtractionResult> ExtractAudioFromVideoAsync(
        MusicReferenceVideoAudioSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        string? workspace = null;
        var preservePrivateWorkspace = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Cheap gate first: a declared size beyond the hard limit never touches the disk.
            if (source.DeclaredSizeBytes > options.MaxInputBytes)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InputTooLarge);

            // Atomically allocate a non-shared private directory; Unix creates it owner-only.
            workspace = Directory.CreateTempSubdirectory("taslim-ref-").FullName;
            var extension = source.MediaContentType == MusicReferenceVideoAudioSource.QuickTimeMediaType ? ".mov" : ".mp4";
            var inputPath = Path.Combine(workspace, "reference" + extension);
            var outputPath = Path.Combine(workspace, "audio.mp3");

            // Stage 1: bounded copy of the authorized private source into the temp workspace.
            // Actual byte count is re-checked, so a lying declared size cannot exceed the cap.
            // Also capture the first bytes for the container magic check without buffering the
            // whole file.
            var header = new MusicReferenceVideoAudioSource.ProbeHeaderCapture((int)Math.Min(ProbeReadBytes, Math.Max(16, source.DeclaredSizeBytes)));
            long actualBytes;
            using (var stagingTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                stagingTimeout.CancelAfter(TimeSpan.FromSeconds(options.StagingTimeoutSeconds));
                try
                {
                    await using var file = new FileStream(
                        inputPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        64 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    actualBytes = await source.CopyToAsync(file, options.MaxInputBytes, header, stagingTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.StagingTimeout);
                }
                catch (MusicReferenceVideoAudioExtractionException)
                {
                    throw;
                }
                catch
                {
                    throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
                }
            }
            if (actualBytes <= 0)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);

            // Stage 2: structural sanity of the staged file before any processor work.
            if (!IsIsoBmffVideo(header.Snapshot()))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);

            // Stage 3: probe container metadata (mockable seam).
            MusicReferenceVideoProbeResult probe;
            try
            {
                probe = await processor.ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MusicReferenceVideoAudioExtractionException)
            {
                throw;
            }
            catch
            {
                // Any probe failure is treated as unreadable media; the underlying exception is
                // intentionally dropped so stderr content, paths and secrets never propagate.
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
            }

            var container = (probe.ContainerName ?? string.Empty).Trim().ToLowerInvariant();
            var containers = container.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (containers.Length == 0 || !containers.Any(AllowedContainerNames.Contains))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
            if (double.IsNaN(probe.DurationSeconds) || double.IsNegative(probe.DurationSeconds) || double.IsInfinity(probe.DurationSeconds))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidDuration);
            if (probe.DurationSeconds < options.MinDurationSeconds)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InvalidDuration);
            if (probe.DurationSeconds > options.MaxDurationSeconds)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.InputTooLong);

            // Stage 4: a reference video without a decodable audio track is rejected outright;
            // it must not be passed anywhere else and extraction must never start.
            if (probe.DecodableAudioTrackCount < 1)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MissingAudioTrack);

            // Stage 5: build the audio-only plan as a typed argument vector. No shell string,
            // no caller-controlled names (workspace names are server-generated).
            var plan = BuildExtractionPlan(inputPath, outputPath);

            // Stage 6: run extraction through the injected processor and enforce output bounds.
            int exitCode;
            try
            {
                exitCode = await processor.ExtractAudioAsync(plan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MusicReferenceVideoAudioExtractionException)
            {
                throw;
            }
            catch
            {
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
            }
            if (exitCode != 0)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);

            if (!File.Exists(outputPath))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.OutputEmpty);
            var outputInfo = new FileInfo(outputPath);
            if (outputInfo.Length <= 0)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.OutputEmpty);
            if (outputInfo.Length > plan.MaxOutputBytes)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.OutputTooLarge);

            var audioBytes = await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
            if (audioBytes.Length > plan.MaxOutputBytes)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.OutputTooLarge);

            return new MusicReferenceVideoAudioExtractionResult(audioBytes, "audio/mpeg", TimeSpan.FromSeconds(probe.DurationSeconds), plan);
        }
        catch (MusicReferenceVideoAudioExtractionException error) when (error.PreservePrivateWorkspace)
        {
            preservePrivateWorkspace = true;
            throw;
        }
        finally
        {
            // The source is one-shot and owned from construction, including rejection before
            // staging. Do not remove files while a processor might still be alive writing them.
            MusicReferenceVideoAudioExtractionException? cleanupFailure = null;
            try
            {
                source.DisposeOwnedStream();
            }
            catch
            {
                cleanupFailure = new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.CleanupFailed);
            }

            if (workspace is not null && !preservePrivateWorkspace)
            {
                try
                {
                    DeleteWorkspace(workspace);
                }
                catch
                {
                    cleanupFailure = new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.CleanupFailed);
                }
            }

            if (cleanupFailure is not null)
                throw cleanupFailure;
        }
    }

    internal MusicReferenceVideoExtractionPlan BuildExtractionPlan(string inputPath, string outputPath)
    {
        var arguments = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-xerror",                    // Demux/decode errors are fatal; partial stdout is discarded on failure.
            "-nostdin",
            "-threads", "2",
            "-protocol_whitelist", "file,pipe",
            "-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0",
            "-i", inputPath,
            "-vn",                       // drop video entirely: only the audio track is read
            "-map", "0:a:0",             // first audio stream of the single authorized input
            "-c:a", "libmp3lame",
            "-b:a", options.AudioBitrateKbps.ToString(System.Globalization.CultureInfo.InvariantCulture) + "k",
            "-ar", "44100",
            "-ac", "2",
            "-t", options.MaxDurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f", "mp3",
            "-y",
            "pipe:1",
        };
        foreach (var argument in arguments)
            if (argument.Contains('\0'))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        return new MusicReferenceVideoExtractionPlan(
            inputPath,
            outputPath,
            arguments,
            TimeSpan.FromSeconds(options.ProcessTimeoutSeconds),
            options.MaxOutputBytes);
    }

    private static bool IsIsoBmffVideo(byte[] header)
    {
        if (header.Length < 12)
            return false;
        // Box size must be sane for the first box and the fourcc must be 'ftyp'.
        var boxSize = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
        if (boxSize < 8 || boxSize > header.Length)
            return false;
        return header.AsSpan(4, 4).SequenceEqual(FtypMagic);
    }

    private static void DeleteWorkspace(string workspace)
    {
        if (Directory.Exists(workspace))
            Directory.Delete(workspace, recursive: true);
    }
}

/// <summary>Default local implementation of the processor seam using ffmpeg/ffprobe with a
/// typed argument list (never shell string execution), bounded pipe drains and a hard
/// process timeout. NOT registered in dependency injection by this change; it exists so the
/// contract above has a real, reviewable execution path for a later wiring slice.</summary>
public sealed class FfmpegMusicReferenceVideoAudioProcessor : IMusicReferenceVideoAudioProcessor
{
    internal const int ProbeStandardOutputLimitBytes = 64 * 1024;
    private const int StderrDrainBufferBytes = 8 * 1024;
    private static readonly TimeSpan TerminationGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PipeDrainGracePeriod = TimeSpan.FromSeconds(3);
    private readonly string ffmpegPath;
    private readonly string ffprobePath;

    internal enum StandardOutputMode
    {
        CaptureText,
        WriteBoundedFile,
        Discard,
    }

    public FfmpegMusicReferenceVideoAudioProcessor(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        this.ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath;
        this.ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath;
    }

    public async Task<MusicReferenceVideoProbeResult> ProbeAsync(string inputFilePath, CancellationToken cancellationToken)
    {
        var arguments = new[]
        {
            "-v", "error",
            "-hide_banner",
            "-print_format", "json",
            "-protocol_whitelist", "file",
            "-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0",
            "-show_entries", "format=format_name,duration:stream=codec_type,duration",
            "--", inputFilePath,
        };
        var (exitCode, stdout) = await RunAsync(
            ffprobePath,
            arguments,
            StandardOutputMode.CaptureText,
            outputFilePath: null,
            maxOutputBytes: ProbeStandardOutputLimitBytes,
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
        return ParseProbeJson(stdout);
    }

    public async Task<int> ExtractAudioAsync(MusicReferenceVideoExtractionPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var (exitCode, _) = await RunAsync(
            ffmpegPath,
            plan.ArgumentList,
            StandardOutputMode.WriteBoundedFile,
            plan.OutputFilePath,
            plan.MaxOutputBytes,
            plan.ProcessTimeout,
            cancellationToken).ConfigureAwait(false);
        return exitCode;
    }

    internal static MusicReferenceVideoProbeResult ParseProbeJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12, AllowTrailingCommas = false });
            var formatName = string.Empty;
            var durationSeconds = -1d;
            var audioTracks = 0;
            if (document.RootElement.TryGetProperty("format", out var format))
            {
                if (format.TryGetProperty("format_name", out var name) && name.ValueKind == JsonValueKind.String)
                    formatName = name.GetString() ?? string.Empty;
                if (format.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.String
                    && double.TryParse(duration.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    durationSeconds = parsed;
            }
            if (document.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.TryGetProperty("codec_type", out var type) && type.ValueKind == JsonValueKind.String
                        && string.Equals(type.GetString(), "audio", StringComparison.OrdinalIgnoreCase))
                        audioTracks++;
                    if (durationSeconds < 0 && stream.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.String
                        && double.TryParse(duration.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        durationSeconds = parsed;
                }
            }
            return new MusicReferenceVideoProbeResult(formatName, durationSeconds, audioTracks);
        }
        catch
        {
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
        }
    }

    private sealed record ProcessOutputResult(string StandardOutput, bool Overflowed);

    internal static async Task<(int ExitCode, string StandardOutput)> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        StandardOutputMode standardOutputMode,
        string? outputFilePath,
        long maxOutputBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(MusicReferenceVideoAudioExtractionOptions.HardMaxProcessTimeoutSeconds)
            || maxOutputBytes <= 0 || maxOutputBytes > MusicReferenceVideoAudioExtractionOptions.HardMaxOutputBytes
            || (standardOutputMode == StandardOutputMode.WriteBoundedFile) != (outputFilePath is not null))
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = false,
        };
        foreach (var argument in arguments)
        {
            if (argument.Contains('\0'))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        }
        catch (Exception exception) when (exception is not MusicReferenceVideoAudioExtractionException and not OperationCanceledException)
        {
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        }

        var overflowSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainFailureSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ProcessOutputResult> DrainStandardOutputAsync()
        {
            try
            {
                return await DrainOutputAsync(
                    process.StandardOutput.BaseStream,
                    standardOutputMode,
                    outputFilePath,
                    maxOutputBytes,
                    overflowSignal,
                    drainFailureSignal).ConfigureAwait(false);
            }
            catch
            {
                drainFailureSignal.TrySetResult(true);
                throw;
            }
        }
        async Task DrainStandardErrorAsync()
        {
            try
            {
                await DrainAndDiscardAsync(process.StandardError.BaseStream).ConfigureAwait(false);
            }
            catch
            {
                drainFailureSignal.TrySetResult(true);
                throw;
            }
        }

        var stdoutTask = DrainStandardOutputAsync();
        var stderrTask = DrainStandardErrorAsync();
        var exitTask = process.WaitForExitAsync();
        var timeoutTask = Task.Delay(timeout);
        var cancellationTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var winner = await Task.WhenAny(exitTask, overflowSignal.Task, drainFailureSignal.Task, timeoutTask, cancellationTask).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested || winner == cancellationTask)
        {
            if (!await TerminateReapAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new OperationCanceledException(cancellationToken);
        }

        if (winner == timeoutTask)
        {
            if (!await TerminateReapAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorTimeout);
        }

        if (winner == overflowSignal.Task || overflowSignal.Task.IsCompleted)
        {
            if (!await TerminateReapAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new MusicReferenceVideoAudioExtractionException(
                standardOutputMode == StandardOutputMode.WriteBoundedFile
                    ? MusicReferenceVideoAudioExtractionCodes.OutputTooLarge
                    : MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
        }

        if (winner == drainFailureSignal.Task)
        {
            if (!await TerminateReapAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        }

        try
        {
            await exitTask.ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(PipeDrainGracePeriod).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!await TerminateReapAndDrainAsync(process, stdoutTask, stderrTask).ConfigureAwait(false))
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        }
        catch
        {
            // Task.WhenAll faults only after both drains are complete; the child has exited, so
            // cleanup is safe even though the runner itself failed.
            if (!process.HasExited || !stdoutTask.IsCompleted || !stderrTask.IsCompleted)
                throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorCleanupFailed, preservePrivateWorkspace: true);
            throw new MusicReferenceVideoAudioExtractionException(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        if (stdout.Overflowed)
            throw new MusicReferenceVideoAudioExtractionException(
                standardOutputMode == StandardOutputMode.WriteBoundedFile
                    ? MusicReferenceVideoAudioExtractionCodes.OutputTooLarge
                    : MusicReferenceVideoAudioExtractionCodes.MalformedContainer);
        return (process.ExitCode, stdout.StandardOutput);
    }

    private static async Task<ProcessOutputResult> DrainOutputAsync(
        Stream stream,
        StandardOutputMode mode,
        string? outputFilePath,
        long maxOutputBytes,
        TaskCompletionSource<bool> overflowSignal,
        TaskCompletionSource<bool> drainFailureSignal)
    {
        await using var outputFile = mode == StandardOutputMode.WriteBoundedFile
            ? new FileStream(outputFilePath!, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)
            : null;
        using var captured = mode == StandardOutputMode.CaptureText
            ? new MemoryStream((int)maxOutputBytes)
            : null;
        var buffer = new byte[8 * 1024];
        long total = 0;
        var overflowed = false;
        var outputWriteFailed = false;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            if (mode == StandardOutputMode.Discard)
                continue;

            var remaining = Math.Max(0, maxOutputBytes - total);
            var keep = (int)Math.Min(read, remaining);
            if (keep > 0)
            {
                if (outputFile is not null)
                {
                    if (!outputWriteFailed)
                    {
                        try
                        {
                            await outputFile.WriteAsync(buffer.AsMemory(0, keep), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            outputWriteFailed = true;
                            drainFailureSignal.TrySetResult(true);
                        }
                    }
                }
                else
                    captured!.Write(buffer, 0, keep);
                total += keep;
            }
            if (keep < read && !overflowed)
            {
                overflowed = true;
                overflowSignal.TrySetResult(true);
            }
            // Once capped, keep draining into this fixed buffer while the coordinator stops and
            // reaps the process. No additional bytes are written to disk or retained in memory.
        }

        if (outputWriteFailed)
            throw new IOException("Bounded output sink write failed.");
        var text = mode == StandardOutputMode.CaptureText && !overflowed
            ? System.Text.Encoding.UTF8.GetString(captured!.GetBuffer(), 0, checked((int)captured.Length))
            : string.Empty;
        return new ProcessOutputResult(text, overflowed);
    }

    private static async Task DrainAndDiscardAsync(Stream stream)
    {
        var buffer = new byte[StderrDrainBufferBytes];
        while (await stream.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) > 0)
        {
            // Stderr is deliberately discarded; fixed-size reads keep memory bounded and the
            // pipe is still drained to EOF so the child cannot deadlock on a full pipe.
        }
    }

    private static async Task<bool> TerminateReapAndDrainAsync(Process process, Task stdoutTask, Task stderrTask)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // A failed kill is never silently accepted: the bounded exit wait below must still
            // prove that the process exited before the workspace can be removed.
        }

        try
        {
            await process.WaitForExitAsync().WaitAsync(TerminationGracePeriod).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(PipeDrainGracePeriod).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch
        {
            // Both tasks are terminal when WhenAll faults; process exit and completed readers
            // are sufficient to establish that no task can continue touching the workspace.
            if (!stdoutTask.IsCompleted || !stderrTask.IsCompleted)
                return false;
        }
        return true;
    }
}
