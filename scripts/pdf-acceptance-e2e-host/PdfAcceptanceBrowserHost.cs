using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Taslim.Api.Ai;

[assembly: HostingStartup(typeof(PdfAcceptanceE2eHost.PdfAcceptanceStartup))]

namespace PdfAcceptanceE2eHost;

internal static class TestHost
{
    public static async Task Main(string[] args)
    {
        var api = typeof(global::Program).Assembly;
        Environment.SetEnvironmentVariable("ASPNETCORE_APPLICATIONNAME", api.GetName().Name);
        Environment.SetEnvironmentVariable("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", typeof(TestHost).Assembly.GetName().Name);
        var result = api.EntryPoint!.Invoke(null, new object[] { args });
        if (result is Task started) await started;
    }
}

public sealed class PdfAcceptanceStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
    {
        // This host exists only for the dedicated synthetic browser lane. It replaces both real
        // and development providers; no production registration or runtime switch is changed.
        services.RemoveAll<IAiProvider>();
        services.AddSingleton<IAiProvider, DiagramRelationshipProvider>();
    });
}

internal sealed class DiagramRelationshipProvider : IAiProvider
{
    private static readonly Regex DiagramRecord = new(
        @"SOURCE=(?<source>[A-Z0-9_]+)\s+RELATION=(?<relation>[A-Za-z0-9_-]+)\s+TARGET=(?<target>[A-Z0-9_]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string Key => "mock";

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiChatRequest request,
        AiProviderSelection selection,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var attachedTexts = (request.Attachments ?? Array.Empty<AiFileContext>())
            .Select(attachment => attachment.ExtractedText)
            .OfType<string>();
        var extractedText = string.Join("\n", attachedTexts);
        var question = request.Messages.LastOrDefault(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
        var match = DiagramRecord.Match(extractedText);
        var answer = match.Success
            && question.Contains(match.Groups["source"].Value, StringComparison.Ordinal)
            && question.Contains(match.Groups["relation"].Value, StringComparison.Ordinal)
            && !question.Contains(match.Groups["target"].Value, StringComparison.Ordinal)
                ? match.Groups["target"].Value
                : "SYNTHETIC_DIAGRAM_RELATION_NOT_FOUND";

        for (var offset = 0; offset < answer.Length; offset += 18)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new AiMessageDelta(answer[offset..Math.Min(offset + 18, answer.Length)]);
        }

        yield return new AiMessageCompleted(new AiUsageMetadata(
            selection.ProviderKey,
            selection.ModelKey,
            InputTokens: null,
            CachedInputTokens: null,
            OutputTokens: null,
            EstimatedCost: 0m,
            ActualCost: 0m,
            LatencyMs: 0,
            FinishReason: "synthetic-diagram-complete",
            IsTestResponse: true));
    }
}
