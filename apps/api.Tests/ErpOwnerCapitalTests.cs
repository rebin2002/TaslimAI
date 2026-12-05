using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Taslim.Api.Finance;
using Xunit;

namespace Taslim.Api.Tests;

internal static class CapitalLedgerFixture
{
    public static JsonObject Entry(string id, string account, string date, decimal debit, decimal credit,
        bool opening = false, string voucherType = "Journal Entry") => new()
    {
        ["gl_entry"] = id, ["account"] = account, ["posting_date"] = date, ["debit"] = debit, ["credit"] = credit,
        ["is_opening"] = opening ? "Yes" : "No", ["voucher_type"] = voucherType,
        ["presentation_currency"] = "USD", ["account_currency"] = "USD",
    };

    public static JsonObject Report(params JsonObject[] entries)
    {
        decimal debit = entries.Sum(x => (decimal)x["debit"]!);
        decimal credit = entries.Sum(x => (decimal)x["credit"]!);
        static JsonObject Marker(string name, decimal dr, decimal cr) => new()
        {
            ["account"] = name, ["debit"] = dr, ["credit"] = cr,
            ["presentation_currency"] = "USD", ["account_currency"] = "USD",
        };
        var rows = new JsonArray(Marker("'Opening'", 0, 0));
        foreach (var entry in entries) rows.Add(entry.DeepClone());
        rows.Add(Marker("'Total'", debit, credit));
        rows.Add(Marker("'Closing (Opening + Total)'", debit, credit));
        var columns = new JsonArray();
        foreach (var (name, type) in new[] { ("gl_entry", "Link"), ("posting_date", "Date"),
            ("account", "Link"), ("debit", "Currency"), ("credit", "Currency") })
            columns.Add(new JsonObject { ["fieldname"] = name, ["fieldtype"] = type });
        columns.Add(new JsonObject { ["fieldname"] = "voucher_type" });
        return new JsonObject { ["message"] = new JsonObject { ["columns"] = columns, ["result"] = rows } };
    }
}

public sealed class ErpOwnerCapitalTests
{
    private const string Company = "Taslim AI", Capital = "Owner Capital - TAI", Drawings = "Drawings - TAI";
    private static readonly DateOnly From = new(2026, 11, 1), To = new(2026, 11, 30);

    private sealed class Site(JsonObject ledger) : HttpMessageHandler
    {
        public string Root { get; set; } = "Equity";
        public string AccountCurrency { get; set; } = "USD";
        public string AccountCompany { get; set; } = Company;
        public string CompanyCurrency { get; set; } = "USD";
        public int Group { get; set; }
        public bool Oversized { get; set; }
        public int Reports { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("taslimai.frappe.cloud", uri.Host);
            Assert.Equal("token", request.Headers.Authorization?.Scheme);
            JsonObject response;
            if (uri.AbsolutePath.StartsWith("/api/v2/document/Company/"))
                response = new() { ["data"] = new JsonObject { ["name"] = Company, ["default_currency"] = CompanyCurrency } };
            else if (uri.AbsolutePath.StartsWith("/api/v2/document/Account/"))
                response = new() { ["data"] = new JsonObject
                {
                    ["name"] = Uri.UnescapeDataString(uri.Segments[^1]), ["company"] = AccountCompany,
                    ["account_currency"] = AccountCurrency, ["root_type"] = Root, ["report_type"] = "Balance Sheet",
                    ["is_group"] = Group, ["disabled"] = 1,
                }};
            else
            {
                Reports++;
                Assert.Equal("/api/method/frappe.desk.query_report.run", uri.AbsolutePath);
                var query = QueryHelpers.ParseQuery(uri.Query);
                Assert.Equal("General Ledger", query["report_name"].ToString());
                Assert.Equal("0", query["are_default_filters"].ToString());
                Assert.Equal("1", query["ignore_prepared_report"].ToString());
                var filters = JsonNode.Parse(query["filters"].ToString())!.AsObject();
                Assert.Equal(Company, (string?)filters["company"]);
                Assert.Equal(new[]{ Capital, Drawings }, filters["account"]!.AsArray().Select(n => (string?)n));
                Assert.Equal("1000-01-01", (string?)filters["from_date"]);
                Assert.Equal("2026-11-30", (string?)filters["to_date"]);
                Assert.Equal(1, (int)filters["show_opening_entries"]!);
                Assert.Equal(0, (int)filters["show_cancelled_entries"]!);
                Assert.Equal(1, (int)filters["include_default_book_entries"]!);
                Assert.Equal("", (string?)filters["categorize_by"]);
                response = ledger;
            }
            var content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json");
            if (Oversized && Reports > 0) content.Headers.ContentLength = 9 * 1024 * 1024;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static ErpNextDraftClient Client(Site site, string[]? accounts = null) =>
        new(new HttpClient(site), Options.Create(new ErpNextFinanceOptions
        {
            Enabled = true, Company = Company, ApiKey = "test-key", ApiSecret = "test-secret",
            OwnerCapitalAccounts = accounts ?? [Capital, Drawings],
        }));

    [Fact]
    public async Task Reconciles_the_full_scoped_ledger_once_to_get_period_and_as_of_balances()
    {
        var response = CapitalLedgerFixture.Report(
            CapitalLedgerFixture.Entry("1", Capital, "2026-10-15", 0, 200, true),
            CapitalLedgerFixture.Entry("2", Drawings, "2026-10-20", 50, 0),
            CapitalLedgerFixture.Entry("3", Capital, "2026-11-01", 0, 300),
            CapitalLedgerFixture.Entry("4", Drawings, "2026-11-30", 70.75m, 0),
            CapitalLedgerFixture.Entry("5", Drawings, "2026-11-29", -10, 0),
            CapitalLedgerFixture.Entry("6", Capital, "2026-11-05", 0, 15, true),
            CapitalLedgerFixture.Entry("7", Drawings, "2026-11-15", 5, 0, voucherType: "Period Closing Voucher"),
            CapitalLedgerFixture.Entry("8", Capital, "2026-12-15", 0, 4000, true));
        var source = new Site(response);
        var client = Client(source);
        var result = await client.ReadOwnerCapitalAsync(From, To, default);
        Assert.Equal(1, source.Reports);
        Assert.True(result.HasEntries);
        Assert.Equal(1, result.ExcludedFutureOpeningEntries);
        Assert.Equal(("150.00", "300.00", "60.75", "10.00", "249.25", "399.25"),
            (result.OpeningUsd, result.CreditsUsd, result.DebitsUsd, result.AdjustmentsUsd, result.NetMovementUsd, result.ClosingUsd));
        Assert.Equal("515.00", result.Accounts.Single(x => x.Account == Capital).ClosingUsd);
        Assert.Equal("-115.75", result.Accounts.Single(x => x.Account == Drawings).ClosingUsd);
        var link = new Uri(client.GetOwnerCapitalUrl(From, To)!);
        var query = QueryHelpers.ParseQuery(link.Query);
        Assert.Equal("taslimai.frappe.cloud", link.Host);
        Assert.Equal("2026-11-01", query["from_date"].ToString());
        Assert.Equal(new[]{Capital, Drawings}, JsonNode.Parse(query["account"].ToString())!.AsArray().Select(n => (string?)n));
    }

    [Fact]
    public async Task Confirmed_empty_and_future_openings_only_show_verified_zero_balances()
    {
        foreach (var data in new[] { CapitalLedgerFixture.Report(), CapitalLedgerFixture.Report(
            CapitalLedgerFixture.Entry("future", Capital, "2027-01-01", 0, 15, true)) })
        {
            data["message"]!["snapshot_report"] = true;
            data["message"]!["snapshot_at"] = "2026-12-01 15:02:00";
            var result = await Client(new(data)).ReadOwnerCapitalAsync(From, To, default);
            Assert.False(result.HasEntries);
            Assert.Equal("2026-12-01 15:02:00", result.SnapshotAt);
            Assert.Equal("0.00", result.ClosingUsd);
            Assert.All(result.Accounts, row => { Assert.False(row.HasEntries); Assert.Equal("0.00", row.ClosingUsd); });
        }
    }

    [Fact]
    public async Task Keeps_signed_zero_net_activity_and_handles_native_float_residue()
    {
        var data = CapitalLedgerFixture.Report(
            CapitalLedgerFixture.Entry("A", Capital, "2026-11-11", 0, .1m),
            CapitalLedgerFixture.Entry("B", Capital, "2026-11-11", 0, .2m),
            CapitalLedgerFixture.Entry("C", Capital, "2026-11-11", 0, -.3m));
        var rows = data["message"]!["result"]!.AsArray();
        rows[^1]!["credit"] = 5.551115123125783E-17;
        rows[^2]!["credit"] = 5.551115123125783E-17;
        var report = await Client(new(data)).ReadOwnerCapitalAsync(From, To, default);
        Assert.True(report.HasEntries);
        Assert.Equal("0.00", report.ClosingUsd);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unmapped")]
    [InlineData("mixed_currency")]
    [InlineData("missing_flag")]
    [InlineData("empty_rows")]
    [InlineData("foreign_filter")]
    [InlineData("future")]
    [InlineData("bad_close")]
    [InlineData("lost_entry")]
    [InlineData("missing_amount")]
    public async Task Invalid_ledger_never_yields_owner_balances(string problem)
    {
        var data = CapitalLedgerFixture.Report(CapitalLedgerFixture.Entry("A", Capital, "2026-11-07", 1, 0));
        var rows = data["message"]!["result"]!.AsArray();
        switch (problem)
        {
            case "duplicate": rows.Insert(1, rows[1]!.DeepClone()); break;
            case "unmapped": rows[1]!["account"] = "Other"; break;
            case "mixed_currency": rows[1]!["presentation_currency"] = "IQD"; break;
            case "missing_flag": rows[1]!.AsObject().Remove("is_opening"); break;
            case "empty_rows": rows.Clear(); break;
            case "foreign_filter": data["message"]!["custom_filters"] = new JsonObject(); break;
            case "future": rows[1]!["posting_date"] = "2026-12-31"; break;
            case "bad_close": rows[^1]!["debit"] = 1.05m; break;
            case "lost_entry": rows.RemoveAt(1); break;
            case "missing_amount": rows[1]!["debit"] = null; break;
        }
        var ex = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(new(data)).ReadOwnerCapitalAsync(From, To, default));
        Assert.Equal("erpnext_report_invalid", ex.Code);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("foreign")]
    [InlineData("group")]
    [InlineData("liability")]
    [InlineData("currency")]
    [InlineData("base_currency")]
    public async Task Validates_scoped_company_and_accounts_before_reading_any_ledger(string problem)
    {
        var site = new Site(CapitalLedgerFixture.Report());
        string[] accounts = [Capital, Drawings];
        switch (problem)
        {
            case "missing": accounts = []; break;
            case "duplicate": accounts = [Capital, Capital]; break;
            case "foreign": site.AccountCompany = "Other"; break;
            case "group": site.Group = 1; break;
            case "liability": site.Root = "Liability"; break;
            case "currency": site.AccountCurrency = "IQD"; break;
            case "base_currency": site.CompanyCurrency = "IQD"; break;
        }
        var ex = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site, accounts).ReadOwnerCapitalAsync(From, To, default));
        Assert.Equal(problem == "base_currency" ? "erpnext_configuration" : "erpnext_capital_accounts", ex.Code);
        Assert.Equal(0, site.Reports);
    }

    [Fact]
    public async Task Oversized_source_returns_explicit_limit_error()
    {
        var site = new Site(CapitalLedgerFixture.Report()) { Oversized = true };
        var ex = await Assert.ThrowsAsync<ErpNextDraftException>(() => Client(site).ReadOwnerCapitalAsync(From, To, default));
        Assert.Equal("erpnext_capital_history_limit", ex.Code);
    }
}
