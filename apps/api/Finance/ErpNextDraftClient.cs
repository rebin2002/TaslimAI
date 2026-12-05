using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Taslim.Api.Finance;

public sealed class ErpNextFinanceOptions
{
    public const string SectionName = "Finance:ErpNext";
    public bool Enabled { get; set; }
    public string SiteUrl { get; set; } = "https://taslimai.frappe.cloud";
    public string ApiKey { get; set; } = "";
    public string ApiSecret { get; set; } = "";
    public string Company { get; set; } = "";
    public string ClearingAccount { get; set; } = "";
    public string CustomerCreditsAccount { get; set; } = "";
    public string[] OwnerCapitalAccounts { get; set; } = [];
    public Dictionary<string, string> ProviderBillSuppliers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ErpNextPaymentDraft(
    string SourceId, DateOnly PostingDate, decimal IqdAmount, decimal IqdPerUsd, decimal UsdAmount,
    string ProviderReference, string RateSource);

public sealed class ErpNextDraftException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Creates a draft for a verified, prepaid Wayl collection in TaslimAI's USD books.</summary>
public sealed partial class ErpNextDraftClient(HttpClient http, IOptions<ErpNextFinanceOptions> options)
{
    private const string JournalPath = "api/v2/document/Journal%20Entry";
    private const string NamePrefix = "TASLIM-WAYL-";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly ErpNextFinanceOptions settings = options.Value;

    public void ValidateConfiguration() => ValidateSettings();

    public string? GetDraftUrl(string? name)
    {
        if (name is null || !name.StartsWith(NamePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(name[NamePrefix.Length..], "N", out var id)
            || id == Guid.Empty || name != $"{NamePrefix}{id:N}" || TrustedSite() is not { } site)
            return null;
        return new Uri(site, $"desk/journal-entry/{name}").AbsoluteUri;
    }

    public async Task<string> EnsureDraftAsync(ErpNextPaymentDraft draft, CancellationToken ct = default)
    {
        var site = ValidateSettings();
        if (!Guid.TryParseExact(draft.SourceId, "N", out var source) || source == Guid.Empty
            || draft.PostingDate == default || draft.IqdAmount <= 0 || draft.IqdAmount > int.MaxValue
            || draft.IqdAmount != decimal.Truncate(draft.IqdAmount) || !MatchesUsdAmount(draft)
            || !ValidReference(draft.ProviderReference, 240) || !ValidReference(draft.RateSource, 160))
            throw new ErpNextDraftException("erpnext_invalid_payment");

        // Frappe's v2 create endpoint respects the supplied primary key. The underlying
        // uniqueness constraint holds across concurrent requests and lost HTTP responses.
        var name = $"{NamePrefix}{source:N}";
        var date = draft.PostingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var remark = FormattableString.Invariant(
            $"Wayl payment: {draft.ProviderReference}\nTaslimAI payment: {source:N}\nGross: {draft.IqdAmount:G29} IQD\nRate: {draft.IqdPerUsd:G29} IQD per USD\nRate source: {draft.RateSource}");
        // The stock Journal Entry's visible and searchable field is "remark".
        // custom_remark keeps ERPNext from regenerating it when the draft is saved.
        var expected = new Journal(name, settings.Company, date, "Journal Entry", 0, 1, remark, [
            new JournalLine(settings.ClearingAccount, "USD", 1, draft.UsdAmount, 0, draft.UsdAmount, 0),
            new JournalLine(settings.CustomerCreditsAccount, "USD", 1, 0, draft.UsdAmount, 0, draft.UsdAmount)
        ]);
        var existing = await GetDraftAsync(site, name, ct);
        if (existing is not null) return VerifyJournal(existing, expected);

        await VerifyLedgersAsync(site, ct);
        using var create = Request(HttpMethod.Post, site, JournalPath);
        create.Content = JsonContent.Create(expected, options: Json);
        try
        {
            using var response = await http.SendAsync(create, ct);
            if (response.IsSuccessStatusCode)
            {
                var result = await ReadDataAsync<Journal>(response, ct);
                return VerifyJournal(result, expected);
            }
            var failure = Failure(response.StatusCode);
            var raced = await GetDraftAsync(site, name, ct);
            return raced is null ? throw failure : VerifyJournal(raced, expected);
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            // The server may have committed. Only read back on this attempt.
            var recovered = await GetDraftAsync(site, name, ct);
            return recovered is null
                ? throw new ErpNextDraftException("erpnext_unavailable")
                : VerifyJournal(recovered, expected);
        }
    }

    private Uri ValidateSettings()
    {
        var site = ValidateConnection();
        if (string.IsNullOrWhiteSpace(settings.ClearingAccount)
            || string.IsNullOrWhiteSpace(settings.CustomerCreditsAccount)
            || settings.ClearingAccount == settings.CustomerCreditsAccount)
            throw new ErpNextDraftException("erpnext_configuration");
        return site;
    }

    private Uri ValidateConnection()
    {
        if (!settings.Enabled) throw new ErpNextDraftException("erpnext_disabled");
        if (TrustedSite() is not { } site || !IsToken(settings.ApiKey) || !IsToken(settings.ApiSecret)
            || string.IsNullOrWhiteSpace(settings.Company))
            throw new ErpNextDraftException("erpnext_configuration");
        return site;
    }

    private Uri? TrustedSite() =>
        Uri.TryCreate(settings.SiteUrl, UriKind.Absolute, out var site) && site.Scheme == Uri.UriSchemeHttps
        && site.IsDefaultPort && string.Equals(site.Host, "taslimai.frappe.cloud", StringComparison.OrdinalIgnoreCase)
        && site.AbsolutePath == "/" && site.UserInfo.Length == 0 && site.Query.Length == 0 && site.Fragment.Length == 0
            ? site : null;

    private static bool IsToken(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.All(c => c is > ' ' and <= '~' && c != ':');

    private static bool ValidReference(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);

    private static bool MatchesUsdAmount(ErpNextPaymentDraft draft)
    {
        if (draft.IqdPerUsd <= 0 || draft.UsdAmount <= 0) return false;
        try
        {
            return decimal.Round(draft.IqdAmount / draft.IqdPerUsd, 2, MidpointRounding.AwayFromZero) == draft.UsdAmount;
        }
        catch (OverflowException) { return false; }
    }

    private async Task VerifyLedgersAsync(Uri site, CancellationToken ct)
    {
        var company = await GetAsync<Company>(site, DocumentPath("Company", settings.Company), ct);
        if (company?.Name != settings.Company || company.DefaultCurrency != "USD")
            throw new ErpNextDraftException("erpnext_configuration");
        await VerifyAccountAsync(site, settings.ClearingAccount, "Asset", ct);
        await VerifyAccountAsync(site, settings.CustomerCreditsAccount, "Liability", ct);
    }

    private async Task VerifyAccountAsync(Uri site, string name, string rootType, CancellationToken ct)
    {
        var account = await GetAsync<Account>(site, DocumentPath("Account", name), ct);
        if (account?.Name != name || account.Company != settings.Company || account.RootType != rootType
            || account.IsGroup != 0 || account.Disabled != 0 || account.AccountCurrency != "USD"
            || account.AccountType is "Receivable" or "Payable")
            throw new ErpNextDraftException("erpnext_configuration");
    }

    private static string VerifyJournal(Journal actual, Journal expected)
    {
        if (actual.Name != expected.Name || actual.Docstatus != 0 || actual.Company != expected.Company
            || actual.PostingDate != expected.PostingDate || actual.VoucherType != expected.VoucherType
            || actual.CustomRemark != expected.CustomRemark || actual.Remark != expected.Remark
            || actual.Accounts is not { Length: 2 }
            || !expected.Accounts!.All(row => actual.Accounts.Contains(row)))
            throw new ErpNextDraftException("erpnext_draft_conflict");
        return expected.Name!;
    }

    private Task<Journal?> GetDraftAsync(Uri site, string name, CancellationToken ct) =>
        GetAsync<Journal>(site, $"{JournalPath}/{name}", ct);

    private static string DocumentPath(string doctype, string name) =>
        $"api/v2/document/{doctype}/{Uri.EscapeDataString(name)}";

    private async Task<T?> GetAsync<T>(Uri site, string path, CancellationToken ct) where T : class
    {
        using var request = Request(HttpMethod.Get, site, path);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw Failure(response.StatusCode);
            return await ReadDataAsync<T>(response, ct);
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            throw new ErpNextDraftException("erpnext_unavailable");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, Uri site, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(site, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("token", $"{settings.ApiKey}:{settings.ApiSecret}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static async Task<T> ReadDataAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class =>
        (await response.Content.ReadFromJsonAsync<Envelope<T>>(Json, ct))?.Data
        ?? throw new ErpNextDraftException("erpnext_unavailable");

    private static ErpNextDraftException Failure(HttpStatusCode status) =>
        new(status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.ExpectationFailed or HttpStatusCode.UnprocessableEntity
            ? "erpnext_configuration" : "erpnext_unavailable");

    private static bool IsTransportFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or IOException or JsonException
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private sealed record Envelope<T>(T? Data);
    private sealed record Company(string? Name, string? DefaultCurrency);
    private sealed record Account(string? Name, string? Company, string? AccountCurrency, string? RootType,
        int? IsGroup, int? Disabled, string? AccountType);
    private sealed record Journal(string? Name, string? Company, string? PostingDate, string? VoucherType,
        int? Docstatus, int? CustomRemark, string? Remark, JournalLine[]? Accounts);
    private sealed record JournalLine(string? Account, string? AccountCurrency, decimal ExchangeRate,
        decimal DebitInAccountCurrency, decimal CreditInAccountCurrency, decimal Debit, decimal Credit);
}
