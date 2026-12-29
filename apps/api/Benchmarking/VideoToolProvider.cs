using System.Net.Http.Headers;
using System.Text.Json;
using Taslim.Api.Movies;

namespace Taslim.Api.Benchmarking;

internal sealed record VideoToolOrder(string Tool, string Value, string? Prompt, int ExtraSeconds)
{
    internal bool Generation => Tool is "edit" or "extend";
    internal bool Alpha => Tool == "remove";
    internal TestVideoModel? Model => Generation && Value is "standard" or "pro"
        ? ModelTestProvider.Catalog.Single(x => x.Id == MovieOutputProfile.Find(Value == "pro" ? "sd26" : "sd26flash")!.Model)
        : null;
    internal string Key => Model?.Id ?? (Alpha ? "matte-portrait-video" : "video-depth");

    internal TestVideoCharge Price(ClipFacts source)
    {
        if (source.Seconds > 30 || source.Transfer is "smpte2084" or "arib-std-b67") throw new InvalidDataException();
        decimal cost, reserve;
        if (Generation)
        {
            if (Model == null || !source.Widescreen || source.Short < 480 || source.Seconds < 4 ||
                (Tool == "extend" ? ExtraSeconds is not (5 or 10 or 15) : ExtraSeconds != 0) ||
                string.IsNullOrWhiteSpace(Prompt) || Prompt.Length > 2000 || Prompt.Contains("--"))
                throw new InvalidDataException();
            // 720p reference-video rates, billed on input + output, without temporary promotions.
            var rate = (Value == "pro" ? 7m : 2.8m) * .0216m;
            var seconds = decimal.Ceiling(source.Seconds);
            cost = rate * (seconds + (Tool == "extend" ? ExtraSeconds : seconds));
            // The model infers the task from text. Reserve for the full adaptive duration.
            reserve = rate * (seconds + 30m) * 1.1m;
        }
        else
        {
            if (!((Tool == "remove" && Value == "person") || (Tool == "depth" && Value == "relative")) ||
                ExtraSeconds != 0 || !string.IsNullOrEmpty(Prompt)) throw new InvalidDataException();
            var perMinute = Alpha ? (source.Short <= 720 ? .30m : .45m) : .05m;
            cost = perMinute * source.Seconds / 60;
            reserve = perMinute * decimal.Ceiling(source.Seconds) / 60 * 1.1m;
        }
        return new(Key, decimal.Ceiling(cost * 1000000m) / 1000000m, decimal.Ceiling(reserve * 100m) / 100m);
    }
}

public sealed partial class ModelTestProvider
{
    private const string KitBase = "https://mediakit.ap-southeast-1.bytepluses.com/api/v1/";
    internal bool KitReady => !string.IsNullOrWhiteSpace(config["MovieVideoTools:MediaKitKey"]);

    private async Task<JsonElement> MediaKit(HttpRequestMessage request, CancellationToken ct)
    {
        if (!KitReady) throw new InvalidOperationException();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config["MovieVideoTools:MediaKitKey"]!.Trim());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(256 * 1024).WaitAsync(ct);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
    }

    internal async Task<string> SubmitTool(VideoToolOrder order, string privateUrl, CancellationToken ct)
    {
        string? ticket;
        if (order.Model is { } model)
        {
            var extend = order.Tool == "extend";
            var intent = extend ? "Extend video 1 forward. Show only the continuation after the last frame."
                : "Edit video 1. Preserve the original motion, composition and timing outside the requested change.";
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(model))
            {
                Content = JsonContent.Create(new
                {
                    model = model.Id,
                    ratio = "adaptive",
                    resolution = "720p",
                    duration = extend ? order.ExtraSeconds : -1,
                    generate_audio = false,
                    content = new object[] { new { type="text", text=intent+"\n"+order.Prompt },
                        new { type="video_url", role="reference_video", video_url = new { url=privateUrl } } }
                })
            };
            var (code, body) = await CallAsync(model, request, ct);
            if (code is < 200 or >= 300) throw new InvalidDataException();
            ticket = Field(body, "id");
        }
        else
        {
            if (order.Generation) throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Post, KitBase + "tools/" + order.Key)
            {
                Content = JsonContent.Create(new { video_url = privateUrl })
            };
            ticket = Field(await MediaKit(request, ct), "task_id");
        }
        if (ticket is not { Length: > 0 and <= 200 } || !ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException();
        return ticket;
    }

    internal async Task<TestProgress> ToolStatus(string modelId, string ticket, CancellationToken ct)
    {
        if (modelId is not ("video-depth" or "matte-portrait-video"))
            return await PollAsync(Catalog.Single(m => m.Id == modelId), ticket, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, KitBase + "tasks/" + Uri.EscapeDataString(ticket));
        var body = await MediaKit(request, ct);
        if (Field(body, "task_id") != ticket) throw new InvalidDataException();
        return Field(body, "status") switch
        {
            "completed" => new("saving", Field(body.GetProperty("result"), "video_url") ?? throw new InvalidDataException()),
            "failed" or "cancelled" or "canceled" or "expired" => new("failed", Error: "generation"),
            _ => new("rendering")
        };
    }

    // Neither signed source URLs nor result URLs or raw supplier errors go to the browser or the ledger.
    internal async Task FetchTool(string url, string path, bool alpha, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port != 443 ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) throw new InvalidDataException();
        await policy.EnsureSafeAsync(uri, ct);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)response.StatusCode != 200 || response.Content.Headers.ContentLength > MovieVideoTools.OutputLimit)
            throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var file = File.Create(path);
        var buffer = new byte[65536];
        await input.ReadExactlyAsync(buffer.AsMemory(0, 12), ct);
        if (alpha ? !buffer.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 })
            : !buffer.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new InvalidDataException();
        await file.WriteAsync(buffer.AsMemory(0, 12), ct);
        while (await input.ReadAsync(buffer, ct) is var n && n > 0)
        {
            if (file.Length + n > MovieVideoTools.OutputLimit) throw new InvalidDataException();
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
        }
    }
}
