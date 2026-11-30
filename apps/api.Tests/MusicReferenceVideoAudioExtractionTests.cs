using Taslim.Api.Music;
using Xunit;

namespace Taslim.Api.Tests;

// Deterministic unit coverage for the #708 criterion-3 reference-video audio-extraction
// primitive. No ffmpeg binary, network, provider, billing or inference dependency is used:
// all media-process work flows through the injected IMusicReferenceVideoAudioProcessor seam
// with a fake, so the tests also prove the primitive cannot reach anything beyond that seam.
public sealed class MusicReferenceVideoAudioExtractionTests
{
    private const int MaxInputBytes = 1024 * 1024;      // 1 MiB
    private const int MaxOutputBytes = 2 * 1024 * 1024; // 2 MiB
    private const double MaxDurationSeconds = 60;

    private static MusicReferenceVideoAudioExtractionOptions TestOptions(int stagingTimeoutSeconds = 30) => new()
    {
        MaxInputBytes = MaxInputBytes,
        MaxOutputBytes = MaxOutputBytes,
        MinDurationSeconds = 0.5,
        MaxDurationSeconds = MaxDurationSeconds,
        ProcessTimeoutSeconds = 5,
        StagingTimeoutSeconds = stagingTimeoutSeconds,
        AudioBitrateKbps = 128,
    };

    private static byte[] Mp4LikeVideoBytes(int length = 4096)
    {
        var bytes = new byte[length];
        Span<byte> header = stackalloc byte[] { 0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m' };
        header.CopyTo(bytes.AsSpan());
        return bytes;
    }

    private static byte[] TailTruncatedMp4LikeVideoBytes()
    {
        const int ftypSize = 24;
        const int truncatedPayloadSize = 64;
        const int declaredMdatSize = 4096;
        var bytes = new byte[ftypSize + 8 + truncatedPayloadSize];
        Span<byte> ftyp = stackalloc byte[] { 0x00, 0x00, 0x00, ftypSize, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m' };
        ftyp.CopyTo(bytes);
        var mdatOffset = ftypSize;
        bytes[mdatOffset + 2] = (byte)(declaredMdatSize >> 8);
        bytes[mdatOffset + 3] = (byte)(declaredMdatSize & 0xff);
        "mdat"u8.CopyTo(bytes.AsSpan(mdatOffset + 4));
        Array.Fill(bytes, (byte)0xA5, mdatOffset + 8, truncatedPayloadSize);
        return bytes;
    }

    private static MusicReferenceVideoAudioSource AuthorizedMp4Source(int length = 4096)
        => MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(new MemoryStream(Mp4LikeVideoBytes(length)), length, MusicReferenceVideoAudioSource.Mp4MediaType);

    private static void WriteFile(string path, int size)
    {
        var payload = new byte[size];
        new Random(7).NextBytes(payload);
        File.WriteAllBytes(path, payload);
    }

    private static string? WorkspaceOf(FakeProcessor fake)
        => fake.ProbeInputPaths.Count > 0 ? Path.GetDirectoryName(fake.ProbeInputPaths[0]) : fake.Plans.Count > 0 ? Path.GetDirectoryName(fake.Plans[0].InputFilePath) : null;

    [Fact]
    public async Task ValidReferenceVideo_ExtractsAudioThroughTypedPlanAndRemovesPrivateWorkspace()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mov,mp4,m4a,3gp,3g2,mj2", 30, 1),
            OnExtract = plan =>
            {
                WriteFile(plan.OutputFilePath, 2048);
                return Task.FromResult(0);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var result = await extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source());

        Assert.Equal(2048, result.AudioBytes.Length);
        Assert.Equal("audio/mpeg", result.AudioContentType);
        Assert.Equal(TimeSpan.FromSeconds(30), result.SourceDuration);
        Assert.Equal(1, fake.ProbeCallCount);
        Assert.Equal(1, fake.ExtractCallCount);

        // The plan is a typed argument vector that keeps only the audio track:
        var plan = fake.Plans[0];
        Assert.Contains("-vn", plan.ArgumentList);
        Assert.Contains("-map", plan.ArgumentList);
        Assert.Contains("0:a:0", plan.ArgumentList);
        Assert.Contains("-xerror", plan.ArgumentList);
        Assert.Contains("libmp3lame", plan.ArgumentList);
        Assert.Equal(1, plan.ArgumentList.Count(a => a == "-i"));
        Assert.True(plan.ProcessTimeout > TimeSpan.Zero);
        Assert.Equal(MaxOutputBytes, plan.MaxOutputBytes);

        // No shell composition, no network destinations, no caller-controlled names.
        Assert.All(plan.ArgumentList, argument =>
        {
            Assert.DoesNotContain('\0', argument);
            Assert.DoesNotContain("&", argument);
            Assert.DoesNotContain(";", argument);
            Assert.DoesNotContain("|", argument);
            Assert.DoesNotContain("http", argument, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal("reference.mp4", Path.GetFileName(plan.InputFilePath));
        Assert.Equal("audio.mp3", Path.GetFileName(plan.OutputFilePath));
        Assert.StartsWith("taslim-ref-", Path.GetFileName(Path.GetDirectoryName(plan.InputFilePath)!));
        var inputArgs = plan.ArgumentList.TakeWhile(arg => arg != "-i").ToArray();
        Assert.Contains("-protocol_whitelist file,pipe -f mov -enable_drefs 0 -use_absolute_path 0", string.Join(" ", inputArgs));
        Assert.Equal("pipe:1", plan.ArgumentList[^1]);

        // The private workspace (staged source + output) is fully removed on success too.
        Assert.False(File.Exists(plan.InputFilePath));
        Assert.False(File.Exists(plan.OutputFilePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(plan.InputFilePath)!));
    }

    [Fact]
    public async Task SilentReferenceVideo_IsRejectedAndNeverReachesExtraction()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 12, 0),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.MissingAudioTrack, error.Code);
        Assert.Equal(0, fake.ExtractCallCount);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task NonIsoBmffBytes_AreRejectedBeforeAnyProcessorWork()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);
        var ebml = new byte[4096];
        byte[] magic = { 0x1A, 0x45, 0xDF, 0xA3, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };
        magic.CopyTo(ebml, 0);
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            new MemoryStream(ebml), ebml.Length, MusicReferenceVideoAudioSource.Mp4MediaType);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(source));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.MalformedContainer, error.Code);
        Assert.Equal(0, fake.ProbeCallCount);
        Assert.Equal(0, fake.ExtractCallCount);
    }

    [Fact]
    public async Task ProbeFailure_IsSanitizedAndLeaksNoContentOrPaths()
    {
        string? capturedInput = null;
        var fake = new FakeProcessor
        {
            OnProbe = input =>
            {
                capturedInput = input;
                throw new InvalidOperationException("ffprobe exited with SECRET-BUCKET-KEY sk-live-abc for " + input);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.MalformedContainer, error.Code);
        Assert.Null(error.InnerException);
        var fullText = error.Message + error.ToString();
        Assert.DoesNotContain("SECRET-BUCKET-KEY", fullText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-live-abc", fullText, StringComparison.Ordinal);
        Assert.NotNull(capturedInput);
        Assert.DoesNotContain(capturedInput!, fullText, StringComparison.Ordinal);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task OversizedDeclaredInput_IsRejectedWithoutAnyWork()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);
        var stream = new TrackingMemoryStream(Mp4LikeVideoBytes(16));
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            stream, MaxInputBytes + 1, MusicReferenceVideoAudioSource.Mp4MediaType);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(source));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.InputTooLarge, error.Code);
        Assert.Equal(0, fake.ProbeCallCount);
        Assert.Equal(0, fake.ExtractCallCount);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task ActualBytesExceedingHardLimit_AreRejectedDuringBoundedCopy()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);
        var oversized = Mp4LikeVideoBytes(MaxInputBytes + 512 * 1024);
        // A lying declared size below the cap cannot bypass it: the copy enforces the hard limit.
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            new MemoryStream(oversized), 4096, MusicReferenceVideoAudioSource.Mp4MediaType);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(source));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.InputTooLarge, error.Code);
        Assert.Equal(0, fake.ProbeCallCount);
    }

    [Fact]
    public async Task OverlongReferenceVideo_IsRejectedBeforeExtraction()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mov", MaxDurationSeconds + 300, 1),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.InputTooLong, error.Code);
        Assert.Equal(0, fake.ExtractCallCount);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task NonPositiveDuration_IsRejectedBeforeExtraction()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 0.1, 1),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.InvalidDuration, error.Code);
        Assert.Equal(0, fake.ExtractCallCount);
    }

    [Fact]
    public async Task CancellationDuringProbe_PropagatesAndCleansPrivateWorkspace()
    {
        var fake = new FakeProcessor
        {
            OnProbe = _ => throw new TaskCanceledException("canceled while probing"),
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(0, fake.ExtractCallCount);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task CancellationDuringExtraction_CleansStagedInputAndPartialOutput()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = plan =>
            {
                WriteFile(plan.OutputFilePath, 512); // partial audio written before the kill
                throw new OperationCanceledException("canceled mid-encode");
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        var plan = fake.Plans[0];
        Assert.False(File.Exists(plan.InputFilePath));
        Assert.False(File.Exists(plan.OutputFilePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(plan.InputFilePath)!));
    }

    [Fact]
    public async Task NonZeroProcessorExit_IsRejectedAsFailureAndCleansUp()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = plan =>
            {
                WriteFile(plan.OutputFilePath, 128); // partial garbage output
                return Task.FromResult(1);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed, error.Code);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task TailTruncatedInputWithPartialAudioOutput_FailsClosedWhenDecodeErrorsAreFatal()
    {
        var truncatedInput = TailTruncatedMp4LikeVideoBytes();
        var fatalDecodeErrorsEnabled = false;
        var partialAudioWasWritten = false;
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = plan =>
            {
                fatalDecodeErrorsEnabled = plan.ArgumentList.Contains("-xerror", StringComparer.Ordinal);
                var stagedInput = File.ReadAllBytes(plan.InputFilePath);
                Assert.Equal(truncatedInput, stagedInput);
                const int mdatOffset = 24;
                var declaredMdatSize = ((long)stagedInput[mdatOffset] << 24)
                    | ((long)stagedInput[mdatOffset + 1] << 16)
                    | ((long)stagedInput[mdatOffset + 2] << 8)
                    | stagedInput[mdatOffset + 3];
                Assert.True(declaredMdatSize > stagedInput.Length - mdatOffset, "The synthetic MP4 must be truncated inside its declared mdat box.");

                // Model FFmpeg's reported failure after it has already emitted partial audio.
                WriteFile(plan.OutputFilePath, 128);
                partialAudioWasWritten = new FileInfo(plan.OutputFilePath).Length > 0;
                return Task.FromResult(fatalDecodeErrorsEnabled ? 1 : 0);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            new MemoryStream(truncatedInput), truncatedInput.Length, MusicReferenceVideoAudioSource.Mp4MediaType);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(source));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.ProcessorFailed, error.Code);
        Assert.True(fatalDecodeErrorsEnabled);
        Assert.True(partialAudioWasWritten);
        Assert.Equal(1, fake.ExtractCallCount);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public async Task MissingOrEmptyOutput_IsRejected()
    {
        var noOutput = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = _ => Task.FromResult(0),
        };
        var emptyOutput = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = plan =>
            {
                File.WriteAllBytes(plan.OutputFilePath, Array.Empty<byte>());
                return Task.FromResult(0);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), noOutput);

        var missing = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));
        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.OutputEmpty, missing.Code);
        AssertWorkspaceRemoved(noOutput);

        var extractor2 = new MusicReferenceVideoAudioExtractor(TestOptions(), emptyOutput);
        var empty = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor2.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));
        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.OutputEmpty, empty.Code);
        AssertWorkspaceRemoved(emptyOutput);
    }

    [Fact]
    public async Task OversizedExtractionOutput_IsRejectedWithCleanup()
    {
        var fake = new FakeProcessor
        {
            ProbeResult = new MusicReferenceVideoProbeResult("mp4", 30, 1),
            OnExtract = plan =>
            {
                WriteFile(plan.OutputFilePath, MaxOutputBytes + 1);
                return Task.FromResult(0);
            },
        };
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(AuthorizedMp4Source()));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.OutputTooLarge, error.Code);
        AssertWorkspaceRemoved(fake);
    }

    [Fact]
    public void OptionsRejectValuesAboveHardMaximaAndInconsistentOutputBudgets()
    {
        var fake = new FakeProcessor();
        var invalid = new[]
        {
            new MusicReferenceVideoAudioExtractionOptions { MaxInputBytes = MusicReferenceVideoAudioExtractionOptions.HardMaxInputBytes + 1 },
            new MusicReferenceVideoAudioExtractionOptions { MaxOutputBytes = MusicReferenceVideoAudioExtractionOptions.HardMaxOutputBytes + 1 },
            new MusicReferenceVideoAudioExtractionOptions { MaxDurationSeconds = MusicReferenceVideoAudioExtractionOptions.HardMaxDurationSeconds + 1 },
            new MusicReferenceVideoAudioExtractionOptions { ProcessTimeoutSeconds = MusicReferenceVideoAudioExtractionOptions.HardMaxProcessTimeoutSeconds + 1 },
            new MusicReferenceVideoAudioExtractionOptions { StagingTimeoutSeconds = MusicReferenceVideoAudioExtractionOptions.HardMaxStagingTimeoutSeconds + 1 },
            new MusicReferenceVideoAudioExtractionOptions { AudioBitrateKbps = 321 },
            InconsistentOutputBudgetOptions(maxOutputBytes: 900 * 1024),
        };

        Assert.All(invalid, options => Assert.Throws<InvalidOperationException>(() => new MusicReferenceVideoAudioExtractor(options, fake)));

        static MusicReferenceVideoAudioExtractionOptions InconsistentOutputBudgetOptions(long maxOutputBytes) => new()
        {
            MaxInputBytes = MaxInputBytes,
            MaxOutputBytes = maxOutputBytes,
            MinDurationSeconds = 0.5,
            MaxDurationSeconds = 60,
            ProcessTimeoutSeconds = 5,
            StagingTimeoutSeconds = 5,
            AudioBitrateKbps = 128,
        };
    }

    [Fact]
    public void ProbeParserAcceptsBoundedMetadataAndSanitizesMalformedJson()
    {
        var parsed = FfmpegMusicReferenceVideoAudioProcessor.ParseProbeJson(
            "{\"format\":{\"format_name\":\"mov,mp4\",\"duration\":\"12.5\"},\"streams\":[{\"codec_type\":\"video\"},{\"codec_type\":\"audio\"}]} ");

        Assert.Equal("mov,mp4", parsed.ContainerName);
        Assert.Equal(12.5, parsed.DurationSeconds);
        Assert.Equal(1, parsed.DecodableAudioTrackCount);
        var error = Assert.Throws<MusicReferenceVideoAudioExtractionException>(
            () => FfmpegMusicReferenceVideoAudioProcessor.ParseProbeJson("{not-json-secret}"));
        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.MalformedContainer, error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("not-json-secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcreteProcessRunnerCapsOutputBeforeWritingAnyOvershoot()
    {
        var workspace = Directory.CreateTempSubdirectory("taslim-local-process-").FullName;
        var outputPath = Path.Combine(workspace, "bounded.bin");
        const int byteLimit = 32 * 1024;
        try
        {
            var helper = "import os\nchunk = b'x' * 8192\nfor _ in range(512):\n os.write(1, chunk)\n";
            var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(() =>
                FfmpegMusicReferenceVideoAudioProcessor.RunAsync(
                    PythonExecutable(),
                    ["-c", helper],
                    FfmpegMusicReferenceVideoAudioProcessor.StandardOutputMode.WriteBoundedFile,
                    outputPath,
                    byteLimit,
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None));

            Assert.Equal(MusicReferenceVideoAudioExtractionCodes.OutputTooLarge, error.Code);
            Assert.Equal(byteLimit, new FileInfo(outputPath).Length);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ConcreteProcessRunnerCancelsKillsAndReapsTheSyntheticChild()
    {
        var workspace = Directory.CreateTempSubdirectory("taslim-local-process-").FullName;
        var pidPath = Path.Combine(workspace, "pid.txt");
        using var cancellation = new CancellationTokenSource();
        try
        {
            var helper = $"import os, time\nopen({System.Text.Json.JsonSerializer.Serialize(pidPath)}, 'w').write(str(os.getpid()))\ntime.sleep(30)\n";
            var run = FfmpegMusicReferenceVideoAudioProcessor.RunAsync(
                PythonExecutable(),
                ["-c", helper],
                FfmpegMusicReferenceVideoAudioProcessor.StandardOutputMode.CaptureText,
                outputFilePath: null,
                maxOutputBytes: FfmpegMusicReferenceVideoAudioProcessor.ProbeStandardOutputLimitBytes,
                timeout: TimeSpan.FromSeconds(10),
                cancellationToken: cancellation.Token);
            await WaitForFileAsync(pidPath, TimeSpan.FromSeconds(3));
            var processId = int.Parse(await File.ReadAllTextAsync(pidPath));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run).WaitAsync(TimeSpan.FromSeconds(8));
            await AssertProcessStoppedAsync(processId, TimeSpan.FromSeconds(3));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ConcreteProcessRunnerTimeoutKillsAndReapsTheSyntheticChild()
    {
        var workspace = Directory.CreateTempSubdirectory("taslim-local-process-").FullName;
        var pidPath = Path.Combine(workspace, "pid.txt");
        try
        {
            var helper = $"import os, time\nopen({System.Text.Json.JsonSerializer.Serialize(pidPath)}, 'w').write(str(os.getpid()))\ntime.sleep(30)\n";
            var run = FfmpegMusicReferenceVideoAudioProcessor.RunAsync(
                PythonExecutable(),
                ["-c", helper],
                FfmpegMusicReferenceVideoAudioProcessor.StandardOutputMode.CaptureText,
                outputFilePath: null,
                maxOutputBytes: FfmpegMusicReferenceVideoAudioProcessor.ProbeStandardOutputLimitBytes,
                timeout: TimeSpan.FromSeconds(1),
                cancellationToken: CancellationToken.None);
            await WaitForFileAsync(pidPath, TimeSpan.FromSeconds(3));
            var processId = int.Parse(await File.ReadAllTextAsync(pidPath));

            var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(() => run).WaitAsync(TimeSpan.FromSeconds(8));

            Assert.Equal(MusicReferenceVideoAudioExtractionCodes.ProcessorTimeout, error.Code);
            await AssertProcessStoppedAsync(processId, TimeSpan.FromSeconds(3));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ConcreteProcessRunnerDrainsOversizedStdoutAndStderrWithoutDeadlock()
    {
        var helper = "import os\nchunk = b'x' * 8192\nfor _ in range(256):\n os.write(1, chunk)\n os.write(2, chunk)\n";
        var run = FfmpegMusicReferenceVideoAudioProcessor.RunAsync(
            PythonExecutable(),
            ["-c", helper],
            FfmpegMusicReferenceVideoAudioProcessor.StandardOutputMode.Discard,
            outputFilePath: null,
            maxOutputBytes: 1,
            timeout: TimeSpan.FromSeconds(10),
            CancellationToken.None);

        var (exitCode, stdout) = await run.WaitAsync(TimeSpan.FromSeconds(12));

        Assert.Equal(0, exitCode);
        Assert.Empty(stdout);
    }

    [Fact]
    public async Task CancellationDuringAsyncStagingDisposesTheOneShotSource()
    {
        var stream = new BlockingReadStream();
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            stream, 16, MusicReferenceVideoAudioSource.Mp4MediaType);
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), new FakeProcessor());
        using var cancellation = new CancellationTokenSource();
        var extraction = extractor.ExtractAudioFromVideoAsync(source, cancellation.Token);

        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extraction);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public async Task StagingDeadlineIsBoundedAndDisposesTheOneShotSource()
    {
        var stream = new BlockingReadStream();
        var source = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
            stream, 16, MusicReferenceVideoAudioSource.Mp4MediaType);
        var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(stagingTimeoutSeconds: 1), new FakeProcessor());

        var error = await Assert.ThrowsAsync<MusicReferenceVideoAudioExtractionException>(
            () => extractor.ExtractAudioFromVideoAsync(source));

        Assert.Equal(MusicReferenceVideoAudioExtractionCodes.StagingTimeout, error.Code);
        Assert.True(stream.WasDisposed);
    }

    [Fact]
    public void SourceAcceptsOnlyAnAlreadyOpenedAuthorizedStream()
    {
        var factory = Assert.Single(typeof(MusicReferenceVideoAudioSource).GetMethods(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly));
        Assert.Equal(typeof(Stream), factory.GetParameters()[0].ParameterType);
        var unsupportedTypeStream = new TrackingMemoryStream(Mp4LikeVideoBytes());
        Assert.Equal(
            MusicReferenceVideoAudioExtractionCodes.UnsupportedMediaType,
            ThrowsCode(() => MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
                unsupportedTypeStream, 4096, "video/webm")));
        Assert.True(unsupportedTypeStream.WasDisposed);
        var invalidSizeStream = new TrackingMemoryStream(Array.Empty<byte>());
        Assert.Equal(
            MusicReferenceVideoAudioExtractionCodes.InvalidSource,
            ThrowsCode(() => MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
                invalidSizeStream, 0, MusicReferenceVideoAudioSource.Mp4MediaType)));
        Assert.True(invalidSizeStream.WasDisposed);
    }

    [Fact]
    public async Task WholeAuthorizedHandleFlowsThroughExtraction_AndVideoNeverReachesThePlanAsOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "taslim-refroot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var inside = Path.Combine(root, "authorized.mp4");
            var expected = Mp4LikeVideoBytes(8192);
            File.WriteAllBytes(inside, expected);
            using var stream = File.OpenRead(inside);
            var handle = MusicReferenceVideoAudioSource.FromAuthorizedPrivateStream(
                stream, stream.Length, MusicReferenceVideoAudioSource.Mp4MediaType);

            var fake = new FakeProcessor
            {
                ProbeResult = new MusicReferenceVideoProbeResult("mp4", 12, 2),
                OnExtract = plan =>
                {
                    WriteFile(plan.OutputFilePath, 1024);
                    return Task.FromResult(0);
                },
            };
            var extractor = new MusicReferenceVideoAudioExtractor(TestOptions(), fake);

            var result = await extractor.ExtractAudioFromVideoAsync(handle);

            Assert.Equal(1024, result.AudioBytes.Length);
            // The authorized source file itself is untouched (private storage not mutated).
            Assert.Equal(expected, File.ReadAllBytes(inside));
            // Two audio tracks is still a valid reference: extraction proceeds.
            Assert.Equal(1, fake.ExtractCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PrimitiveIsFreeOfInferenceProviderAndBillingDependencies()
    {
        var extractorType = typeof(MusicReferenceVideoAudioExtractor);
        var constructors = extractorType.GetConstructors();
        var constructor = Assert.Single(constructors);
        Assert.Equal(
            new[] { typeof(MusicReferenceVideoAudioExtractionOptions), typeof(IMusicReferenceVideoAudioProcessor) },
            constructor.GetParameters().Select(p => p.ParameterType).ToArray());

        var forbidden = new[] { "Provider", "Billing", "Ledger", "Credit", "Inference", "HttpClient", "Mubert", "StableAudio", "Payment", "Usage" };
        foreach (var field in extractorType.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        {
            var typeName = field.FieldType.Name;
            Assert.All(forbidden, marker => Assert.DoesNotContain(marker, typeName, StringComparison.OrdinalIgnoreCase));
            Assert.True(
                field.FieldType == typeof(MusicReferenceVideoAudioExtractionOptions) || field.FieldType == typeof(IMusicReferenceVideoAudioProcessor),
                $"Unexpected dependency {field.FieldType.Name} on the extraction primitive.");
        }
    }

    private static string ThrowsCode(Action action)
    {
        var error = Assert.Throws<MusicReferenceVideoAudioExtractionException>(action);
        return error.Code;
    }

    private static void AssertWorkspaceRemoved(FakeProcessor fake)
    {
        var workspace = WorkspaceOf(fake);
        Assert.NotNull(workspace);
        Assert.False(Directory.Exists(workspace));
    }

    private static string PythonExecutable()
        => File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : File.Exists("/usr/local/bin/python3") ? "/usr/local/bin/python3" : "python3";

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(path) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(File.Exists(path), "The synthetic process did not publish its PID marker in time.");
    }

    private static async Task AssertProcessStoppedAsync(int processId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(processId);
                if (process.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"Synthetic process {processId} was still alive after bounded cancellation/reap.");
    }

    private sealed class TrackingMemoryStream : MemoryStream
    {
        public TrackingMemoryStream(byte[] content) : base(content) { }
        public bool WasDisposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class BlockingReadStream : Stream
    {
        public TaskCompletionSource<bool> ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Staging must use cancellable async reads.");
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FakeProcessor : IMusicReferenceVideoAudioProcessor
    {
        public MusicReferenceVideoProbeResult? ProbeResult { get; init; }
        public Action<string>? OnProbe { get; init; }
        public Func<string, Task<MusicReferenceVideoProbeResult>>? ProbeFactory { get; init; }
        public Func<MusicReferenceVideoExtractionPlan, Task<int>>? OnExtract { get; init; }
        public List<string> ProbeInputPaths { get; } = new();
        public List<MusicReferenceVideoExtractionPlan> Plans { get; } = new();
        public int ProbeCallCount => ProbeInputPaths.Count;
        public int ExtractCallCount => Plans.Count;

        public Task<MusicReferenceVideoProbeResult> ProbeAsync(string inputFilePath, CancellationToken cancellationToken)
        {
            ProbeInputPaths.Add(inputFilePath);
            cancellationToken.ThrowIfCancellationRequested();
            OnProbe?.Invoke(inputFilePath);
            if (ProbeFactory is not null)
                return ProbeFactory(inputFilePath);
            return Task.FromResult(ProbeResult ?? throw new InvalidOperationException("No probe result configured."));
        }

        public Task<int> ExtractAudioAsync(MusicReferenceVideoExtractionPlan plan, CancellationToken cancellationToken)
        {
            Plans.Add(plan);
            cancellationToken.ThrowIfCancellationRequested();
            if (OnExtract is null)
                throw new InvalidOperationException("No extract behavior configured.");
            return OnExtract(plan);
        }
    }
}
