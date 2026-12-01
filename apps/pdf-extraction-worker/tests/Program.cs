using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text;
using Taslim.PdfExtractionWorker;

internal static class Program
{
    private const string Marker = "Taslim synthetic parser worker marker";

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] is "--test-block-child" or "--test-block-leaf")
            return await PdfWorkerTestChild.RunAsync(args[0], args[1]);

        var fixtureRoot = Path.Combine(Path.GetTempPath(), $"taslim-pdf-harness-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            if (args.Length == 2 && args[0] == "--verify-http")
            {
                await VerifyContainerAsync(fixtureRoot, new Uri(args[1]));
                return 0;
            }

            await RunAsync("cgroup limit parser distinguishes finite from unlimited", TestCgroupLimitParsingAsync);
            await RunAsync("valid 1.33 MiB PDF extracts through a fresh parser process", () => TestValidPdfAsync(fixtureRoot, 1_394_606));
            await RunAsync("valid PDF near 25 MiB remains supported", () => TestValidPdfAsync(fixtureRoot, PdfWorkerOptions.ExistingUploadLimitBytes - 1_024));
            await RunAsync("positioned PDF glyphs preserve readable word boundaries on the physical page", () => TestPositionedWordsAsync(fixtureRoot));
            await RunAsync("source text resembling a page heading stays within its own page", () => TestPrintedPageLabelAsync(fixtureRoot));
            await RunAsync("long PDF text preserves its normalized prefix at the output limit", () => TestBoundedPdfAsync(fixtureRoot));
            await RunAsync("benign malformed synthetic PDF maps to generic extraction failure", () => TestMalformedPdfAsync(fixtureRoot));
            await RunAsync("slow staging times out and releases capacity", () => TestStagingTimeoutAsync(fixtureRoot));
            await RunAsync("overlapping PDFs queue and saturation remains retryable", () => TestQueueCapacityAsync(fixtureRoot));
            await RunAsync("timeout kills process tree, releases capacity, and permits next success", () => TestTimeoutAndRecoveryAsync(fixtureRoot));
            Console.WriteLine("PASS: all isolated PDF worker process-harness tests passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"FAIL: {exception.Message}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(fixtureRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task VerifyContainerAsync(string fixtureRoot, Uri loopbackEndpoint)
    {
        Assert(loopbackEndpoint.IsLoopback, "The container smoke test requires a loopback endpoint.");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = loopbackEndpoint };
        using var readiness = JsonDocument.Parse(await client.GetStringAsync("/health/ready"));
        Assert(readiness.RootElement.GetProperty("memoryLimitBytes").GetInt64() == 512L * 1024 * 1024, "Worker did not observe its 512 MiB container limit.");

        Assert(readiness.RootElement.GetProperty("timeoutMilliseconds").GetInt32() == 10_000 &&
            readiness.RootElement.GetProperty("maximumConcurrency").GetInt32() == 1 &&
            !readiness.RootElement.GetProperty("timeoutAndConcurrencyAreUncalibratedCandidates").GetBoolean(),
            "Worker defaults must match the staged single-parser profile.");

        long[] sizes = [1_394_606, PdfWorkerOptions.ExistingUploadLimitBytes - 1_024];
        foreach (var length in sizes)
            await SyntheticPdf.WriteAsync(Path.Combine(fixtureRoot, $"http-{length}.pdf"), length, $"{Marker} {length}");

        await Task.WhenAll(sizes.Select(PostValidPdfAsync));
        Console.WriteLine("PASS: overlapping valid HTTP requests both extracted their own PDF under the single-parser cgroup limit.");

        async Task PostValidPdfAsync(long length)
        {
            await using var input = File.OpenRead(Path.Combine(fixtureRoot, $"http-{length}.pdf"));
            using var request = new StreamContent(input);
            request.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            using var response = await client.PostAsync("/v1/extract", request);
            response.EnsureSuccessStatusCode();
            Assert(response.Headers.TryGetValues("X-Taslim-Pdf-Page-Format", out var formats)
                && formats.SequenceEqual(["escaped-v1"], StringComparer.Ordinal),
                "The worker did not identify its page format.");
            using var result = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert(result.RootElement.GetProperty("status").GetString() == "Ready" &&
                result.RootElement.GetProperty("extractedText").GetString()?.Contains($"{Marker} {length}", StringComparison.Ordinal) == true,
                $"The isolated HTTP worker did not extract the {length}-byte test document.");
        }
    }

    private static async Task TestCgroupLimitParsingAsync()
    {
        Assert(!ContainerMemoryLimit.TryParseFiniteLimit("max", v1: false, out _), "cgroup v2 max must not count as memory containment");
        Assert(!ContainerMemoryLimit.TryParseFiniteLimit(null, v1: false, out _), "a missing limit must not count as containment");
        Assert(ContainerMemoryLimit.TryParseFiniteLimit("536870912\n", v1: false, out var v2Bytes) && v2Bytes == 536_870_912, "finite cgroup v2 value was not recognized");
        Assert(ContainerMemoryLimit.TryParseFiniteLimit("536870912", v1: true, out var v1Bytes) && v1Bytes == 536_870_912, "finite cgroup v1 value was not recognized");
        Assert(!ContainerMemoryLimit.TryParseFiniteLimit("9223372036854771712", v1: true, out _), "cgroup v1 unlimited sentinel must not count as containment");
        await Task.CompletedTask;
    }

    private static async Task TestValidPdfAsync(string fixtureRoot, long sizeBytes)
    {
        var path = Path.Combine(fixtureRoot, $"valid-{sizeBytes}.pdf");
        await SyntheticPdf.WriteAsync(path, sizeBytes, Marker);
        Assert(new FileInfo(path).Length == sizeBytes, $"fixture size mismatch for {sizeBytes}");

        var options = new PdfWorkerOptions { RequireFiniteContainerMemoryLimit = false, TimeoutMilliseconds = 30_000, MaxConcurrency = 1 };
        await using var supervisor = new PdfExtractionSupervisor(options);
        await using var input = new ForwardOnlyFileStream(path);
        var result = await supervisor.ExtractAsync(input);

        Assert(result.Status == PdfExtractionStatus.Ready, $"expected Ready, got {result.Status}/{result.FailureCode}");
        Assert(result.FailureCode is null, "successful extraction included a failure code");
        Assert(result.ExtractedText?.Contains(Marker, StringComparison.Ordinal) == true, "synthetic page marker was not extracted");
        Assert(result.ExtractedTextLength == result.ExtractedText?.Length, "reported extracted-text length did not match output");
        Assert(result.MetadataJson?.Contains("\"kind\":\"pdf\"", StringComparison.Ordinal) == true, "PDF metadata kind was not preserved");
        Assert(supervisor.ActiveWorkers == 0, "capacity remained held after successful extraction");
    }

    private static async Task TestPrintedPageLabelAsync(string fixtureRoot)
    {
        var path = Path.Combine(fixtureRoot, "printed-page-label.pdf");
        await SyntheticPdf.WriteAsync(path, 2_048, "[Page 2]");
        var options = new PdfWorkerOptions { RequireFiniteContainerMemoryLimit = false, TimeoutMilliseconds = 30_000, MaxConcurrency = 1 };
        await using var supervisor = new PdfExtractionSupervisor(options);
        await using var input = new ForwardOnlyFileStream(path);
        var result = await supervisor.ExtractAsync(input);
        Assert(result.Status == PdfExtractionStatus.Ready && result.ExtractedText?.TrimEnd() == "[Page 1]\n [Page 2]",
            "The printed page label failed to retain the physical PDF page boundary.");
    }

    private static async Task TestPositionedWordsAsync(string fixtureRoot)
    {
        var path = Path.Combine(fixtureRoot, "positioned-words.pdf");
        // TJ offsets advance the cursor between words without encoding space characters.
        var content = "BT /F1 12 Tf 20 250 Td [(Early) -300 (consultation) -300 (informed) -300 (planning.)] TJ ET\n";
        await SyntheticPdf.WriteContentAsync(path, 2_048, content);
        var result = PdfParser.ExtractFile(path, 1_000);
        Assert(result.Status == PdfExtractionStatus.Ready &&
            result.ExtractedText?.TrimEnd() == "[Page 1]\nEarly consultation informed planning.",
            "Word offsets must yield a readable, contiguous passage within its physical page.");
    }

    private static async Task TestBoundedPdfAsync(string fixtureRoot)
    {
        var path = Path.Combine(fixtureRoot, "field-notes.pdf");
        var fieldNotes = string.Concat(Enumerable.Repeat("The eastern station reported a light wind. ", 30));
        await SyntheticPdf.WriteAsync(path, 4_096, fieldNotes);
        var expected = $"[Page 1]\n{fieldNotes.TrimEnd()}\n";
        var full = PdfParser.ExtractFile(path, expected.Length);
        Assert(full.ExtractedText == expected, "Text exactly at the limit must retain its last newline.");
        var bounded = PdfParser.ExtractFile(path, 1_000);
        Assert(bounded.ExtractedText == expected[..920] + "\n\n[Document content truncated for context safety.]", "Bounded PDF text changed its prefix or truncation marker.");
        Assert(bounded.ExtractedTextLength == bounded.ExtractedText?.Length && bounded.MetadataJson?.Contains("\"bounded\":true", StringComparison.Ordinal) == true, "Bounded PDF result metadata did not match the text.");
    }

    private static async Task TestMalformedPdfAsync(string fixtureRoot)
    {
        var path = Path.Combine(fixtureRoot, "benign-incomplete.pdf");
        await File.WriteAllTextAsync(path, "%PDF-1.7\nThis harmless synthetic document is intentionally incomplete.\n", Encoding.ASCII);

        var options = new PdfWorkerOptions { RequireFiniteContainerMemoryLimit = false, TimeoutMilliseconds = 10_000, MaxConcurrency = 1 };
        await using var supervisor = new PdfExtractionSupervisor(options);
        await using var input = new ForwardOnlyFileStream(path);
        var result = await supervisor.ExtractAsync(input);

        Assert(result.Status == PdfExtractionStatus.Failed, "malformed synthetic input was not failed");
        Assert(result.FailureCode == "EXTRACTION_FAILED", "malformed input did not use the existing generic failure code");
        Assert(result.ExtractedText is null && result.ExtractedTextLength is null, "failure exposed partial parser output");
        Assert(result.MetadataJson is null, "failure exposed parser metadata");
    }

    private static async Task TestStagingTimeoutAsync(string fixtureRoot)
    {
        var options = new PdfWorkerOptions { RequireFiniteContainerMemoryLimit = false, TimeoutMilliseconds = 1500, MaxConcurrency = 1 };
        await using var supervisor = new PdfExtractionSupervisor(options);
        using var blocked = new WaitingInput();
        var result = await supervisor.ExtractAsync(blocked).WaitAsync(TimeSpan.FromSeconds(8));
        Assert(result.FailureCode == "EXTRACTION_FAILED" && supervisor.ActiveWorkers == 0, "A slow upload retained the extraction slot.");

        var validPath = Path.Combine(fixtureRoot, "staging-recovery.pdf");
        await SyntheticPdf.WriteAsync(validPath, 2048, Marker);
        await using var next = new ForwardOnlyFileStream(validPath);
        Assert((await supervisor.ExtractAsync(next)).Status == PdfExtractionStatus.Ready, "New work failed after the staging timeout.");
    }

    private sealed class WaitingInput : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private static async Task TestQueueCapacityAsync(string fixtureRoot)
    {
        var path = Path.Combine(fixtureRoot, "overlapping-field-notes.pdf");
        await SyntheticPdf.WriteAsync(path, 4_096, Marker);
        var bytes = await File.ReadAllBytesAsync(path);
        var options = new PdfWorkerOptions { RequireFiniteContainerMemoryLimit = false, TimeoutMilliseconds = 30_000, MaxConcurrency = 1 };
        await using var supervisor = new PdfExtractionSupervisor(options);
        using var activeInput = new WaitingInput();
        using var cancelActive = new CancellationTokenSource();
        var active = supervisor.ExtractAsync(activeInput, cancelActive.Token);

        var waiting = ReadValidAsync();
        using var cancelQueued = new CancellationTokenSource();
        var queued = Enumerable.Range(0, 6).Select(_ => ReadValidAsync(cancelQueued.Token)).ToArray();
        var overflow = await ReadValidAsync();
        Assert(overflow.Status == PdfExtractionStatus.Busy && supervisor.ActiveWorkers == 1, "A full queue must reject immediately as busy.");
        cancelQueued.Cancel();
        foreach (var item in queued) await AssertCancelledAsync(item);
        Assert((await waiting).Status == PdfExtractionStatus.Busy, "An expired queue wait must remain retryable.");
        cancelActive.Cancel();
        await AssertCancelledAsync(active);

        var results = await Task.WhenAll(ReadValidAsync(), ReadValidAsync());
        Assert(results.All(result => result.Status == PdfExtractionStatus.Ready && result.ExtractedText?.Contains(Marker) == true),
            "Two overlapping valid PDFs must both produce extracted text.");
        Assert(supervisor.ActiveWorkers == 0, "Overlapping requests retained a parser slot.");

        async Task<PdfExtractionResult> ReadValidAsync(CancellationToken token = default)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return await supervisor.ExtractAsync(stream, token);
        }

        static async Task AssertCancelledAsync(Task<PdfExtractionResult> task)
        {
            try { await task; }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("Caller cancellation was lost while processing a PDF.");
        }
    }

    private static async Task TestTimeoutAndRecoveryAsync(string fixtureRoot)
    {
        var smallPdfPath = Path.Combine(fixtureRoot, "timeout-control.pdf");
        await SyntheticPdf.WriteAsync(smallPdfPath, 2_048, Marker);
        var treeMarkerPath = Path.Combine(fixtureRoot, "blocked-tree.pids");
        var options = new PdfWorkerOptions
        {
            RequireFiniteContainerMemoryLimit = false,
            TimeoutMilliseconds = 2_000,
            MaxConcurrency = 1,
        };

        var blockNextChild = true;
        await using var supervisor = new PdfExtractionSupervisor(options, stagedPath =>
            blockNextChild ? CreateBlockedWorkerStartInfo(treeMarkerPath) : CreateParserChildStartInfo(stagedPath));
        await using var blockedInput = new ForwardOnlyFileStream(smallPdfPath);
        var blocked = supervisor.ExtractAsync(blockedInput);
        await WaitUntilAsync(() => File.Exists(treeMarkerPath), TimeSpan.FromSeconds(5), "blocked worker did not publish its process-tree marker");

        var pids = (await File.ReadAllLinesAsync(treeMarkerPath)).Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert(pids.Length == 2, "fake blocked workload did not start a descendant process");
        Assert(supervisor.ActiveWorkers == 1, "active worker count was not bounded to the single permit");

        var timedOut = await blocked;
        Assert(timedOut.Status == PdfExtractionStatus.Failed && timedOut.FailureCode == "EXTRACTION_FAILED", "deadline did not return the existing generic extraction failure");
        Assert(supervisor.ActiveWorkers == 0, "worker capacity was not released after timeout");
        await WaitUntilAsync(() => pids.All(pid => !IsProcessAlive(pid)), TimeSpan.FromSeconds(3), "timed-out worker process tree remained alive");

        // Swap only the test child command after the blocked fake process; the same supervisor and
        // same one-slot capacity now admit a real parser child and finish a successful request.
        blockNextChild = false;
        await using var recoveryInput = new ForwardOnlyFileStream(smallPdfPath);
        var recovered = await supervisor.ExtractAsync(recoveryInput);
        Assert(recovered.Status == PdfExtractionStatus.Ready, "valid request did not recover after the killed process tree");
        Assert(recovered.ExtractedText?.Contains(Marker, StringComparison.Ordinal) == true, "recovery request did not extract the synthetic marker");
        Assert(supervisor.ActiveWorkers == 0, "capacity remained held after recovery request completed");
    }

    private static ProcessStartInfo CreateBlockedWorkerStartInfo(string markerPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(typeof(PdfWorkerTestChild).Assembly.Location);
        startInfo.ArgumentList.Add("--test-block-child");
        startInfo.ArgumentList.Add(markerPath);
        return startInfo;
    }

    private static ProcessStartInfo CreateParserChildStartInfo(string stagedPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(typeof(PdfExtractionSupervisor).Assembly.Location);
        startInfo.ArgumentList.Add("--pdf-parser-child");
        startInfo.ArgumentList.Add(stagedPath);
        return startInfo;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var closingParen = stat.LastIndexOf(')');
                if (closingParen >= 0 && stat.Length > closingParen + 2 && stat[closingParen + 2] == 'Z') return false;
            }
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (IOException) { return false; }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException(failureMessage);
            await Task.Delay(10);
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        await test();
        Console.WriteLine($"PASS: {name}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ForwardOnlyFileStream(string path) : Stream
    {
        private readonly FileStream inner = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private static class SyntheticPdf
    {
        public static Task WriteAsync(string path, long targetSizeBytes, string marker) =>
            WriteContentAsync(path, targetSizeBytes, $"BT /F1 12 Tf 20 250 Td ({marker}) Tj ET\n");

        public static async Task WriteContentAsync(string path, long targetSizeBytes, string content)
        {
            var contentLength = Encoding.ASCII.GetByteCount(content);
            var objects = new[]
            {
                "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
                "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
                "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>\nendobj\n",
                $"4 0 obj\n<< /Length {contentLength} >>\nstream\n{content}endstream\nendobj\n",
                "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
            };

            using var prefixStream = new MemoryStream();
            await WriteAsciiAsync(prefixStream, "%PDF-1.4\n");
            var offsets = new List<long> { 0 };
            foreach (var item in objects)
            {
                offsets.Add(prefixStream.Position);
                await WriteAsciiAsync(prefixStream, item);
            }
            var prefix = prefixStream.ToArray();
            long padding = targetSizeBytes - prefix.Length;
            byte[] suffix = [];
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var xrefOffset = checked(prefix.Length + padding);
                suffix = BuildXrefAndTrailer(xrefOffset, offsets);
                var nextPadding = targetSizeBytes - prefix.Length - suffix.Length;
                if (nextPadding == padding) break;
                padding = nextPadding;
            }
            if (padding < 0) throw new InvalidOperationException("Requested synthetic PDF size is too small.");
            var finalXrefOffset = checked(prefix.Length + padding);
            suffix = BuildXrefAndTrailer(finalXrefOffset, offsets);
            if (prefix.Length + padding + suffix.Length != targetSizeBytes)
                throw new InvalidOperationException("Could not size the synthetic PDF exactly.");

            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await output.WriteAsync(prefix);
            var padBuffer = Enumerable.Repeat((byte)' ', 64 * 1024).ToArray();
            while (padding > 0)
            {
                var write = (int)Math.Min(padBuffer.Length, padding);
                await output.WriteAsync(padBuffer.AsMemory(0, write));
                padding -= write;
            }
            await output.WriteAsync(suffix);
            await output.FlushAsync();
        }

        private static byte[] BuildXrefAndTrailer(long xrefOffset, IReadOnlyList<long> offsets)
        {
            var builder = new StringBuilder();
            builder.Append("xref\n0 6\n0000000000 65535 f \n");
            foreach (var offset in offsets.Skip(1)) builder.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            builder.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n")
                .Append(xrefOffset.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append("\n%%EOF\n");
            return Encoding.ASCII.GetBytes(builder.ToString());
        }

        private static Task WriteAsciiAsync(Stream stream, string value) => stream.WriteAsync(Encoding.ASCII.GetBytes(value)).AsTask();
    }
}

internal static class PdfWorkerTestChild
{
    public static async Task<int> RunAsync(string mode, string markerPath)
    {
        if (mode == "--test-block-leaf")
        {
            await File.WriteAllTextAsync(markerPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return 0;
        }

        var leafMarker = markerPath + ".leaf";
        var leafStartInfo = CreateSelfStartInfo("--test-block-leaf", leafMarker);
        using var leaf = Process.Start(leafStartInfo) ?? throw new InvalidOperationException("Test leaf process did not start.");
        try
        {
            await WaitForFileAsync(leafMarker, TimeSpan.FromSeconds(10));
            // Publish both process IDs together before the waiting harness reads the marker.
            var pendingMarkerPath = markerPath + ".pending";
            await File.WriteAllTextAsync(pendingMarkerPath, $"{Environment.ProcessId}\n{leaf.Id}");
            File.Move(pendingMarkerPath, markerPath);
        }
        catch
        {
            // A failed marker prevents the harness from finding this blocked leaf.
            try { leaf.Kill(); }
            catch (InvalidOperationException) when (leaf.HasExited) { }
            using var reapTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await leaf.WaitForExitAsync(reapTimeout.Token);
            throw;
        }
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The process-tree test child did not start.");
            await Task.Delay(10);
        }
    }

    private static ProcessStartInfo CreateSelfStartInfo(params string[] childArguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(typeof(PdfWorkerTestChild).Assembly.Location);
        foreach (var argument in childArguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }
}
