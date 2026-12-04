using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Taslim.Api.Finance;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ErpNextDraftClientTests
{
    private static readonly ErpNextPaymentDraft Payment = new(
        "2e3723ab67c34ed68157502892edab48", new DateOnly(2026, 12, 4), 13100, 1310, 10,
        "WAYL-001", "Bank rate notice 2026-12-04");
    private static ErpNextFinanceOptions Settings() => new()
    {
        Enabled = true, ApiKey = "test-key", ApiSecret = "test-secret", Company = "TaslimAI",
        ClearingAccount = "Wayl Clearing - TAI", CustomerCreditsAccount = "Customer Credits - TAI"
    };
    private static ErpNextDraftClient Client(FakeErpNextSite site, ErpNextFinanceOptions? options = null) =>
        new(new HttpClient(site), Options.Create(options ?? Settings()));

    [Fact]
    public async Task Recovers_committed_draft_when_create_response_is_lost()
    {
        var site = new FakeErpNextSite { LoseCreateResponse = true };
        var client = Client(site);
        var result = await client.EnsureDraftAsync(Payment);
        Assert.Equal(result, await client.EnsureDraftAsync(Payment));
        Assert.Equal(1, site.PostCalls);
        Assert.Equal(1, site.DraftCount);
        Assert.Equal(0, site.Journal!["docstatus"]!.GetValue<int>());
        Assert.Equal(1, site.Journal["custom_remark"]!.GetValue<int>());
        var memo = site.Journal["remark"]!.GetValue<string>();
        Assert.Contains("Wayl payment: WAYL-001", memo);
        Assert.Contains("Rate source: Bank rate notice 2026-12-04", memo);
    }

    [Fact]
    public void Produces_a_Desk_link_only_for_a_canonical_document_in_the_dedicated_site()
    {
        var site = new FakeErpNextSite();
        var settings = Settings();
        var name = $"TASLIM-WAYL-{Payment.SourceId}";
        var client = Client(site, settings);
        Assert.Equal($"https://taslimai.frappe.cloud/desk/journal-entry/{name}", client.GetDraftUrl(name));
        Assert.Null(client.GetDraftUrl(null));
        Assert.Null(client.GetDraftUrl(name + "/other"));
        settings.SiteUrl = "https://other.frappe.cloud";
        Assert.Null(client.GetDraftUrl(name));
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task Concurrent_creates_share_one_journal_even_when_both_readers_saw_no_draft()
    {
        var site = new FakeErpNextSite { WaitForTwoPosts = true };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await Task.WhenAll(
            Client(site).EnsureDraftAsync(Payment, timeout.Token), Client(site).EnsureDraftAsync(Payment, timeout.Token));
        Assert.Equal(result[0], result[1]);
        Assert.Equal(2, site.PostCalls);
        Assert.Equal(1, site.DraftCount);
    }

    [Theory]
    [InlineData("docstatus")]
    [InlineData("company")]
    [InlineData("remark")]
    [InlineData("custom_remark")]
    [InlineData("posting_date")]
    [InlineData("account")]
    [InlineData("credit_in_account_currency")]
    [InlineData("debit")]
    [InlineData("account_currency")]
    [InlineData("exchange_rate")]
    public async Task A_modified_or_submitted_journal_is_never_replaced(string field)
    {
        var site = new FakeErpNextSite();
        var client = Client(site);
        await client.EnsureDraftAsync(Payment);
        var journal = site.Journal!;
        switch (field)
        {
            case "docstatus": journal[field] = 1; break;
            case "custom_remark": journal[field] = 0; break;
            case "company" or "remark" or "posting_date": journal[field] = "Different"; break;
            case "account" or "account_currency": journal["accounts"]![0]![field] = "Different"; break;
            default: journal["accounts"]![0]![field] = 9; break;
        }
        var error = await Assert.ThrowsAsync<ErpNextDraftException>(() => client.EnsureDraftAsync(Payment));
        Assert.Equal("erpnext_draft_conflict", error.Code);
        Assert.Equal(1, site.PostCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refuses_a_replay_with_different_payment_reference_or_rate_evidence(bool changeReference)
    {
        var site = new FakeErpNextSite();
        var client = Client(site);
        await client.EnsureDraftAsync(Payment);
        var changed = changeReference ? Payment with { ProviderReference = "OTHER" } : Payment with { RateSource = "Other source" };
        var error = await Assert.ThrowsAsync<ErpNextDraftException>(() => client.EnsureDraftAsync(changed));
        Assert.Equal("erpnext_draft_conflict", error.Code);
        Assert.Equal(1, site.PostCalls);
    }

    [Fact]
    public async Task Rejects_control_characters_in_evidence_before_any_external_contact()
    {
        var site = new FakeErpNextSite();
        var client = Client(site);
        foreach (var invalid in new[] { Payment with { ProviderReference = "A\tB" }, Payment with { RateSource = "A\rB" } })
        {
            var error = await Assert.ThrowsAsync<ErpNextDraftException>(() => client.EnsureDraftAsync(invalid));
            Assert.Equal("erpnext_invalid_payment", error.Code);
        }
        Assert.Equal(0, site.RequestCount);
    }

    [Theory]
    [InlineData("company currency")]
    [InlineData("ledger currency")]
    [InlineData("ledger company")]
    [InlineData("ledger root")]
    [InlineData("ledger group")]
    [InlineData("ledger disabled")]
    public async Task Validates_remote_company_and_posting_accounts_before_creating(string problem)
    {
        var site = new FakeErpNextSite { Problem = problem };
        var error = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site).EnsureDraftAsync(Payment));
        Assert.Equal("erpnext_configuration", error.Code);
        Assert.Equal(0, site.PostCalls);
    }

    [Fact]
    public async Task Preserves_uncertainty_when_neither_create_nor_readback_proves_a_draft()
    {
        var site = new FakeErpNextSite { RejectCreate = true };
        var client = Client(site);
        var error = await Assert.ThrowsAsync<ErpNextDraftException>(() => client.EnsureDraftAsync(Payment));
        Assert.Equal("erpnext_unavailable", error.Code);
        Assert.Equal(1, site.PostCalls);
        Assert.Equal(0, site.DraftCount);
        site.RejectCreate = false;
        await client.EnsureDraftAsync(Payment);
        Assert.Equal(1, site.DraftCount);
    }

    [Fact]
    public async Task Invalid_payment_disabled_integration_or_other_site_never_receives_a_request()
    {
        var site = new FakeErpNextSite();
        var settings = Settings();
        settings.Enabled = false;
        var err = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site, settings).EnsureDraftAsync(Payment));
        Assert.Equal("erpnext_disabled", err.Code);
        settings.Enabled = true;
        settings.SiteUrl = "https://other.frappe.cloud";
        err = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site, settings).EnsureDraftAsync(Payment));
        Assert.Equal("erpnext_configuration", err.Code);
        err = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site).EnsureDraftAsync(Payment with { UsdAmount = 2 }));
        Assert.Equal("erpnext_invalid_payment", err.Code);
        Assert.Equal(0, site.RequestCount);
    }
}

internal sealed class FakeErpNextSite : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, JsonObject> drafts = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource bothPosting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int postCalls;
    private int requests;
    public int PostCalls => postCalls;
    public int RequestCount => requests;
    public int DraftCount => drafts.Count;
    public JsonObject? Journal => drafts.Values.SingleOrDefault();
    public bool LoseCreateResponse { get; init; }
    public bool WaitForTwoPosts { get; init; }
    public bool RejectCreate { get; set; }
    public string? Problem { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref requests);
        Assert.Equal("taslimai.frappe.cloud", request.RequestUri!.Host);
        Assert.Equal("token", request.Headers.Authorization?.Scheme);
        var parts = request.RequestUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        Assert.Equal(new[] { "api", "v2", "document" }, parts.Take(3));
        if (request.Method == HttpMethod.Get)
        {
            string name = parts[4];
            switch (parts[3])
            {
                case "Journal Entry":
                    return drafts.TryGetValue(name, out var doc) ? Data(doc) : new(HttpStatusCode.NotFound);
                case "Company":
                    return Data(new { name, default_currency = Problem == "company currency" ? "IQD" : "USD" });
                case "Account":
                    bool isClearing = name == "Wayl Clearing - TAI";
                    return Data(new {
                        name, company = Problem == "ledger company" ? "Other Company" : "TaslimAI",
                        account_currency = Problem == "ledger currency" ? "IQD" : "USD",
                        root_type = Problem == "ledger root" ? "Equity" : isClearing ? "Asset" : "Liability",
                        disabled = Problem == "ledger disabled" ? 1 : 0, is_group = Problem == "ledger group" ? 1 : 0
                    });
                default: throw new InvalidOperationException("Unexpected document lookup");
            }
        }
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("Journal Entry", parts[3]);
        Assert.Equal(4, parts.Length);
        int call = Interlocked.Increment(ref postCalls);
        var draft = (await request.Content!.ReadFromJsonAsync<JsonObject>(ct))!;
        if (WaitForTwoPosts)
        {
            if (call == 2) bothPosting.TrySetResult();
            await bothPosting.Task.WaitAsync(ct);
        }
        if (RejectCreate) return new(HttpStatusCode.ServiceUnavailable);
        if (!drafts.TryAdd(draft["name"]!.GetValue<string>(), draft)) return new(HttpStatusCode.Conflict);
        if (LoseCreateResponse) throw new HttpRequestException("Connection closed after saving");
        return Data(draft);
    }

    private static HttpResponseMessage Data<T>(T data) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { data })
    };
}
