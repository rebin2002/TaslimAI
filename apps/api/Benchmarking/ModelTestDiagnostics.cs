using System.Text.Json;
using System.Text.RegularExpressions;

namespace Taslim.Api.Benchmarking;

// Only this projection crosses the storage/UI boundary. Supplier messages can echo
// signed URLs, prompt text, request IDs and credentials. Translate them locally.
public sealed record ModelTestDiagnostic(string Status, string? Code, string Category, string Explanation,
    string Advice, decimal? BilledUsd, DateTime CheckedAt)
{
    public bool CanRetry => Status is "failed" or "cancelled" or "canceled" or "expired" or "rejected";

    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public static ModelTestDiagnostic Read(JsonElement body, string status, int http = 200, string? ticket = null)
    {
        var obj = body.ValueKind == JsonValueKind.Object;
        var error = obj && body.TryGetProperty("error", out var nested) ? nested : body;
        var code = Text(error, "code");
        if (code is not { Length: > 0 and <= 120 } || code == ticket ||
            !Regex.IsMatch(code, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z") ||
            Regex.IsMatch(code, @"(?i)^(sk[-_]|bearer|cgt-|eyJ)|[a-f0-9]{24}|[0-9]{12}"))
            code = null;
        // A token count, published rate, estimate or reservation is never proof of a debit.
        decimal? billed = null;
        if (obj && (body.TryGetProperty("billed_usd", out var amount) || body.TryGetProperty("billedUsd", out amount))
            && amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var usd) && usd >= 0)
            billed = usd;

        var message = Text(error, "message") ?? (error.ValueKind == JsonValueKind.String ? error.GetString() : null);
        var hint = (code + " " + message).ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => hint.Contains(w, StringComparison.Ordinal));
        ModelTestDiagnostic Info(string category, string explanation, string advice) =>
            new(status, code, category, explanation, advice, billed, DateTime.UtcNow);

        if (status == "succeeded") return Info("Completed", "The provider finished the video.",
            "Use the existing output. Check private storage if the clip is missing.");
        if (status is "queued" or "running" or "pending" or "processing")
            return Info("In progress", "The provider still has the original job.", "Wait and check its status again.");
        if (status is "cancelled" or "canceled" || Has("cancel"))
            return Info("Cancelled", "The provider marked the task as cancelled.", "Check the provider history for the cancellation.");
        if (status == "expired" || Has("expired", "timeout", "timed out"))
            return Info("Time limit", "The provider's time limit elapsed.", "Check the queue and service availability before retrying.");
        if (Has("copyright", "intellectualproperty", "intellectual property", "trademark"))
            return Info("Rights review", "The provider flagged a potential rights issue.", "Review the references and use original or licensed material.");
        if (Has("privacyinformation", "real person", "faceprivacy", "realperson"))
            return Info("Likeness review", "The provider flagged a possible real person's likeness.", "Review consent and the provider's requirements for depicting people.");
        if (Has("sensitive", "moderation", "content_policy", "contentpolicy", "content filter", "riskcontrol", "contentfilter", "safety"))
        {
            var subject = Has("outputaudio", "output audio") ? "generated audio" :
                Has("outputvideo", "output video") ? "generated video" :
                Has("output") ? "generated content" : Has("inputtext", "input text") ? "prompt" :
                Has("input") ? "input material" : "content";
            return Info("Content review", $"The provider flagged the {subject} during its safety review.",
                "Review the prompt and references against the provider's content rules before making a new test.");
        }
        if (http == 402 || Has("insufficient", "balance", "billing", "arrears", "payment", "credit"))
            return Info("Billing", "The provider reported a billing or credit issue.", "Check the provider balance, plan and spending limits.");
        if (http == 429 || Has("rate_limit", "ratelimit", "concurrency", "quota", "too many"))
            return Info("Capacity", "A provider limit was reached.", "Check quota and concurrent tasks before trying again.");
        if (http is 401 or 403 || Has("access", "auth", "permission", "forbidden", "notopen"))
            return Info("Access", "The provider denied access.", "Verify the server key, model activation and region.");
        if (http is 400 or 404 or 422 || Has("invalid", "parameter", "unsupported", "notfound"))
            return Info("Request", "The provider rejected the model, settings or media.", "Review model availability, duration, format and prompt.");
        if (http >= 500 || Has("internal", "unavailable", "overload", "servererror"))
            return Info("Provider service", "The provider reported a service error.", "Check provider availability and the original task before retrying.");
        return Info("Generation", code == null ? "The provider supplied no specific failure code." : "The provider reported a generation failure.",
            "Check the original task in the provider console or ask support about this code.");
    }
}
