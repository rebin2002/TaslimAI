using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Taslim.Api.Ai;

// Only server-configured connections. Never accept a URL, API key or model from the owner form.
public sealed class RoutedTextProvider(string key, HttpClient client, IConfiguration configuration) : IAiProvider
{
    public string Key => key;
    private static string Endpoint(string provider) => provider switch
    {
        "gemini" => "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        "deepseek" => "https://api.deepseek.com/chat/completions",
        _ => throw new AiProviderUnavailableException()
    };

    internal static bool Ready(string provider, IConfiguration config) =>
        provider is "gemini" or "deepseek" && config.GetValue<bool>($"ProviderRouting:{provider}:Enabled")
        && !string.IsNullOrWhiteSpace(config[$"ProviderRouting:{provider}:ApiKey"]);

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, AiProviderSelection selection,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!Ready(key, configuration) || selection.ProviderKey != key || request.MaxOutputTokens is not > 0
            || request.Attachments?.Count > 0 || (key == "deepseek" && request.StructuredOutput is not null))
            throw new AiProviderUnavailableException();
        var messages = new[] { new { role = "system", content = request.SystemInstruction } }
            .Concat(request.Messages.Select(m => new { role = m.Role, content = m.Content }));
        var body = new Dictionary<string, object> { ["model"] = selection.ModelKey, ["messages"] = messages,
            ["max_tokens"] = request.MaxOutputTokens.Value, ["stream"] = false };
        if (request.StructuredOutput is { } spec)
            body["response_format"] = new { type = "json_schema", json_schema = new { name = spec.Name, schema = spec.Schema, strict = spec.Strict } };
        else if (request.JsonMode) body["response_format"] = new { type = "json_object" };

        using var msg = new HttpRequestMessage(HttpMethod.Post, Endpoint(key)) { Content = JsonContent.Create(body) };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration[$"ProviderRouting:{key}:ApiKey"]);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        string content;
        int input, output;
        try
        {
            using var response = await client.SendAsync(msg, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new AiGenerationException("The selected provider could not complete the request.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var choice = doc.RootElement.GetProperty("choices")[0];
            content = choice.GetProperty("message").GetProperty("content").GetString() ?? "";
            var usage = doc.RootElement.GetProperty("usage");
            input = usage.GetProperty("prompt_tokens").GetInt32();
            output = usage.GetProperty("completion_tokens").GetInt32();
            if (input < 0 || output < 0 || string.IsNullOrWhiteSpace(content) || choice.GetProperty("finish_reason").GetString() != "stop")
                throw new AiGenerationException("The selected provider returned incomplete output.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new AiProviderTimeoutException(); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException
            or IndexOutOfRangeException or FormatException)
        {
            throw new AiGenerationException("The selected provider returned an invalid response.");
        }
        yield return new AiMessageDelta(content);
        yield return new AiMessageCompleted(new(key, selection.ModelKey, input, 0, output, null, null,
            (int)timer.ElapsedMilliseconds, "stop", false));
    }
}
