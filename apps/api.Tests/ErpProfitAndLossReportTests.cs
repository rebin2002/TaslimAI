using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Taslim.Api.Finance;
using Xunit;

namespace Taslim.Api.Tests;

internal static class ProfitAndLossErpFixture
{
    public static JsonObject Report(DateOnly from, DateOnly to, decimal[]? income, decimal[]? expenses)
    {
        var first = new DateOnly(from.Year, from.Month, 1);
        var count = 1 + (to.Year - from.Year) * 12 + to.Month - from.Month;
        var monthKeys = Enumerable.Range(0, count).Select(i => first.AddMonths(i)
            .ToString("MMM_yyyy", CultureInfo.InvariantCulture).ToLowerInvariant()).ToArray();
        var columns = new JsonArray(new JsonObject { ["fieldname"] = "account", ["fieldtype"] = "Link" });
        var monthLabels = Enumerable.Range(0, count).Select(i => first.AddMonths(i)
            .ToString("MMM yyyy", CultureInfo.InvariantCulture)).ToArray();
        foreach (var (key, label) in monthKeys.Append("total").Zip(monthLabels.Append("Total")))
            columns.Add(new JsonObject { ["fieldname"] = key, ["label"] = label, ["fieldtype"] = "Currency", ["options"] = "currency" });
        var datasets = new JsonArray();
        var rows = new JsonArray();
        var totals = new JsonArray();
        var profit = Enumerable.Range(0, count).Select(i => (income?[i] ?? 0) - (expenses?[i] ?? 0)).ToArray();
        foreach (var (dataset, label, amounts) in new[]
        {
            ("Income", "Total Income", income), ("Expense", "Total Expense", expenses), ("Net Profit/Loss", "Net Profit", profit),
        })
        {
            totals.Add(new JsonObject { ["label"] = label, ["value"] = amounts?.Sum() ?? 0, ["datatype"] = "Currency", ["currency"] = "USD" });
            if (amounts is null || (dataset == "Net Profit/Loss" && amounts.All(x => x == 0))) continue;
            datasets.Add(new JsonObject { ["name"] = dataset, ["values"] = new JsonArray(amounts.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) });
            var row = new JsonObject
            {
                ["account"] = dataset == "Net Profit/Loss" ? "'Profit for the year'" : dataset + " account",
                ["currency"] = "USD", ["total"] = amounts.Sum()
            };
            foreach (var (key, i) in monthKeys.Select((key, i) => (key, i))) row[key] = amounts[i];
            if (dataset == "Net Profit/Loss") { rows.Add(row); continue; }
            row["has_value"] = true;
            row["year_start_date"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            row["year_end_date"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            rows.Add(row);
            var subtotal = new JsonObject { ["account"] = dataset == "Income" ? "'Total Income (Credit)'" : "'Total Expense (Debit)'", ["currency"] = "USD", ["total"] = amounts.Sum() };
            for (int i = 0; i < count; i++) subtotal[monthKeys[i]] = amounts[i];
            rows.Add(subtotal);
            rows.Add(new JsonObject());
        }
        return new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["columns"] = columns, ["result"] = rows, ["report_summary"] = totals,
                ["chart"] = new JsonObject { ["currency"] = "USD", ["data"] = new JsonObject { ["datasets"] = datasets, ["labels"] = new JsonArray(monthLabels.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) } }
            }
        };
    }
}

public sealed class ErpProfitAndLossReportTests
{
    private static readonly DateOnly Start = new(2026, 11, 15), End = new(2026, 12, 4);
    private const string Company = "Taslim AI & Ops";
    private static ErpNextFinanceOptions Settings() =>
        new() { Enabled = true, ApiKey = "test-key", ApiSecret = "test-secret", Company = Company };

    private sealed class Site(JsonObject report) : HttpMessageHandler
    {
        public int CompanyReads { get; private set; }
        public int ReportReads { get; private set; }
        public string CompanyName { get; set; } = Company;
        public string Currency { get; set; } = "USD";
        public HttpStatusCode CompanyStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ReportStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("taslimai.frappe.cloud", request.RequestUri!.Host);
            Assert.Equal("token", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath;
            if (path.StartsWith("/api/v2/document/Company/", StringComparison.Ordinal))
            {
                CompanyReads++;
                Assert.Equal(Company, Uri.UnescapeDataString(path["/api/v2/document/Company/".Length..]));
                return Task.FromResult(new HttpResponseMessage(CompanyStatus) { Content = JsonContent.Create(new { data = new { name = CompanyName, default_currency = Currency } }) });
            }
            ReportReads++;
            Assert.Equal("/api/method/frappe.desk.query_report.run", path);
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.Equal("Profit and Loss Statement", query["report_name"].ToString());
            Assert.Equal("en", query["_lang"].ToString());
            Assert.Equal("0", query["are_default_filters"].ToString());
            Assert.Equal("1", query["ignore_prepared_report"].ToString());
            var filters = JsonNode.Parse(query["filters"].ToString())!;
            Assert.Equal(Company, filters["company"]!.GetValue<string>());
            Assert.Equal("USD", filters["presentation_currency"]!.GetValue<string>());
            Assert.Equal("Date Range", filters["filter_based_on"]!.GetValue<string>());
            Assert.Equal("2026-11-15", filters["period_start_date"]!.GetValue<string>());
            Assert.Equal("2026-12-04", filters["period_end_date"]!.GetValue<string>());
            Assert.Equal("Monthly", filters["periodicity"]!.GetValue<string>());
            Assert.Equal(1, filters["include_default_book_entries"]!.GetValue<int>());
            Assert.Equal(0, filters["accumulated_values"]!.GetValue<int>());
            return Task.FromResult(new HttpResponseMessage(ReportStatus) { Content = JsonContent.Create(report) });
        }
    }

    private static ErpNextDraftClient Client(Site site, ErpNextFinanceOptions? options = null) =>
        new(new HttpClient(site), Options.Create(options ?? Settings()));

    [Fact]
    public async Task Reads_the_scoped_USD_report_without_posting_ledgers_and_reconciles_signed_months()
    {
        var response = ProfitAndLossErpFixture.Report(Start, End, [100.3m, -4.20m], [90, 48.905m]);
        response["message"]!["report_summary"]![0]!["value"] = "96.10000000000001";
        var site = new Site(response);
        var client = Client(site);
        var report = await client.ReadProfitAndLossAsync(Start, End, default);
        Assert.True(report.HasActivity);
        Assert.Equal(Company, report.Company);
        Assert.Equal("96.10", report.IncomeUsd);
        Assert.Equal("138.905", report.ExpenseUsd);
        Assert.Equal("-42.805", report.NetProfitUsd);
        Assert.Collection(report.Months, november => Assert.Equal(new("2026-11", "100.30", "90.00", "10.30"), november),
            december => Assert.Equal(new("2026-12", "-4.20", "48.905", "-53.105"), december));
        var link = new Uri(client.GetProfitAndLossUrl(Start, End)!);
        Assert.Equal("taslimai.frappe.cloud", link.Host);
        Assert.Equal("/desk/query-report/Profit and Loss Statement", Uri.UnescapeDataString(link.AbsolutePath));
        var query = QueryHelpers.ParseQuery(link.Query);
        Assert.Equal(Company, query["company"].ToString());
        Assert.Equal("2026-11-15", query["period_start_date"].ToString());
        Assert.Equal((1, 1), (site.CompanyReads, site.ReportReads));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_side_can_have_no_reported_accounts(bool incomeOnly)
    {
        var site = new Site(ProfitAndLossErpFixture.Report(Start, End, incomeOnly ? [15, 0] : null, incomeOnly ? null : [15, 0]));
        var report = await Client(site).ReadProfitAndLossAsync(Start, End, default);
        Assert.True(report.HasActivity);
        Assert.Equal(incomeOnly ? "15.00" : "-15.00", report.NetProfitUsd);
        Assert.Equal("0.00", report.Months[1].NetProfitUsd);
    }

    [Fact]
    public async Task Break_even_activity_is_distinct_from_a_valid_empty_report()
    {
        var empty = await Client(new(ProfitAndLossErpFixture.Report(Start, End, null, null))).ReadProfitAndLossAsync(Start, End, default);
        Assert.False(empty.HasActivity);
        Assert.Null(empty.IncomeUsd);
        Assert.Null(empty.ExpenseUsd);
        Assert.Null(empty.NetProfitUsd);
        Assert.Empty(empty.Months);
        var even = await Client(new(ProfitAndLossErpFixture.Report(Start, End, [10, 20], [10, 20]))).ReadProfitAndLossAsync(Start, End, default);
        Assert.True(even.HasActivity);
        Assert.Equal("0.00", even.NetProfitUsd);
        Assert.Equal(2, even.Months.Count);
    }

    [Theory]
    [InlineData("2026-12-04 10:02:11.1358", "2026-12-04 10:02:11.1358")]
    [InlineData("2026-12-04T10:02:11", "2026-12-04 10:02:11")]
    public async Task Preserves_reported_site_time_for_snapshot_books(string stamp, string expected)
    {
        var response = ProfitAndLossErpFixture.Report(Start, End, null, null);
        response["message"]!["snapshot_report"] = true;
        response["message"]!["snapshot_at"] = stamp;
        var report = await Client(new(response)).ReadProfitAndLossAsync(Start, End, default);
        Assert.Equal(expected, report.SnapshotAt);
    }

    [Theory]
    [InlineData("missing_summary")]
    [InlineData("mixed_currency")]
    [InlineData("null_amount")]
    [InlineData("wrong_columns")]
    [InlineData("wrong_axis")]
    [InlineData("wrong_dates")]
    [InlineData("lost_accounts")]
    [InlineData("mismatched_profit")]
    [InlineData("wrong_summary_total")]
    [InlineData("wrong_series_length")]
    [InlineData("silent_custom_filters")]
    [InlineData("undated_snapshot")]
    [InlineData("ambiguous_snapshot")]
    public async Task Incomplete_or_inconsistent_source_never_returns_monetary_totals(string problem)
    {
        var response = ProfitAndLossErpFixture.Report(Start, End, [45, 18], [50, 20]);
        var message = response["message"]!.AsObject();
        switch (problem)
        {
            case "missing_summary": message.Remove("report_summary"); break;
            case "mixed_currency": message["report_summary"]![1]!["currency"] = "IQD"; break;
            case "null_amount": message["report_summary"]![0]!["value"] = null; break;
            case "wrong_columns": message["columns"]![1]!["fieldname"] = "jan_2025"; break;
            case "wrong_axis": message["chart"]!["data"]!["labels"] = new JsonArray("Dec 2026", "Nov 2026"); break;
            case "wrong_dates": message["result"]![0]!["year_end_date"] = "2026-12-31"; break;
            case "lost_accounts": message["result"] = new JsonArray(); break;
            case "mismatched_profit": message["chart"]!["data"]!["datasets"]![2]!["values"]![1] = 5; break;
            case "wrong_summary_total": message["report_summary"]![0]!["value"] = "63.80"; break;
            case "wrong_series_length": message["chart"]!["data"]!["datasets"]![0]!["values"] = new JsonArray(45); break;
            case "undated_snapshot": message["snapshot_report"] = true; break;
            case "ambiguous_snapshot": message["snapshot_at"] = "n/a"; break;
            case "silent_custom_filters": message["custom_filters"] = new JsonObject(); break;
        }
        Assert.Equal("erpnext_report_invalid", (await Assert.ThrowsAsync<ErpNextDraftException>(
            () => Client(new(response)).ReadProfitAndLossAsync(Start, End, default))).Code);
    }

    [Theory]
    [InlineData("disabled", "erpnext_disabled", 0, 0)]
    [InlineData("foreign_site", "erpnext_configuration", 0, 0)]
    [InlineData("unknown_company", "erpnext_configuration", 1, 0)]
    [InlineData("foreign_company", "erpnext_configuration", 1, 0)]
    [InlineData("foreign_currency", "erpnext_configuration", 1, 0)]
    [InlineData("company_forbidden", "erpnext_report_permission", 1, 0)]
    [InlineData("report_forbidden", "erpnext_report_permission", 1, 1)]
    [InlineData("server_error", "erpnext_unavailable", 1, 1)]
    public async Task Distinguishes_access_configuration_and_source_failure(string problem, string code, int companies, int reports)
    {
        var site = new Site(ProfitAndLossErpFixture.Report(Start, End, null, null));
        var options = Settings();
        switch (problem)
        {
            case "disabled": options.Enabled = false; break;
            case "foreign_site": options.SiteUrl = "https://elsewhere.frappe.cloud"; break;
            case "unknown_company": site.CompanyStatus = HttpStatusCode.NotFound; break;
            case "foreign_company": site.CompanyName = "AGORA"; break;
            case "foreign_currency": site.Currency = "IQD"; break;
            case "company_forbidden": site.CompanyStatus = HttpStatusCode.Forbidden; break;
            case "report_forbidden": site.ReportStatus = HttpStatusCode.Forbidden; break;
            case "server_error": site.ReportStatus = HttpStatusCode.ServiceUnavailable; break;
        }
        Assert.Equal(code, (await Assert.ThrowsAsync<ErpNextDraftException>(
            () => Client(site, options).ReadProfitAndLossAsync(Start, End, default))).Code);
        Assert.Equal((companies, reports), (site.CompanyReads, site.ReportReads));
    }
}
