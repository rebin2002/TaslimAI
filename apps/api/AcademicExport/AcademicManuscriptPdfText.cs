using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Taslim.Api.AcademicExport;

/// <summary>Poppler resolves text maps for the Arabic Type 3 fonts produced by QuestPDF.
/// Only the PDF just rendered from the saved manuscript reaches this process.</summary>
internal static class AcademicManuscriptPdfText
{
    internal static async Task<string> ReadAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        var config = new ProcessStartInfo("pdftotext")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-q", "-layout", "-enc", "UTF-8", "-", "-" })
            config.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = config };
        try { if (!process.Start()) return ""; }
        catch (Win32Exception) { return ""; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var kill = timeout.Token.Register(Terminate);
        try
        {
            var input = WriteAsync();
            var output = await ReadLimitedAsync(process.StandardOutput, timeout.Token);
            await input;
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output : "";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ""; }
        catch (IOException) { return ""; }
        finally
        {
            Terminate();
        }

        void Terminate()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already exited.
        }

        async Task WriteAsync()
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes, timeout.Token);
            process.StandardInput.Close();
        }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (text.Length + count > 8 * 1024 * 1024)
                throw new IOException("The manuscript PDF text exceeds the validation limit.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    internal static IReadOnlyList<string> Readings(string text, string title)
    {
        if (text.Length == 0) return [];
        var expectedHeader = Normalize(title);
        var body = new StringBuilder();
        foreach (var page in text.Split('\f'))
        {
            var lines = page.Split('\n').Select(Normalize).Where(line => line.Length > 0).ToArray();
            if (lines.Length == 0) continue;
            var start = lines[0].Equals(expectedHeader, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            var end = lines[^1].All(char.IsDigit) ? lines.Length - 1 : lines.Length;
            for (var i = start; i < end; i++) body.Append(lines[i]);
        }
        return [Normalize(text), body.ToString()];
    }

    // Poppler emits visual spaces between shaped glyphs and bidi controls around runs.
    // Canonicalize these presentation details on both the artifact and the expected text.
    internal static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC)
        .Where(ch => !char.IsWhiteSpace(ch) && char.GetUnicodeCategory(ch) != UnicodeCategory.Format));
}
