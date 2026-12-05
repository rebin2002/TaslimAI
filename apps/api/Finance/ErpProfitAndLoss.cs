using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Taslim.Api.Finance;

public sealed record ErpProfitAndLossMonth(string Month, string IncomeUsd, string ExpenseUsd, string NetProfitUsd);
public sealed record ErpProfitAndLoss(string Company, bool HasActivity, string? IncomeUsd, string? ExpenseUsd,
    string? NetProfitUsd, IReadOnlyList<ErpProfitAndLossMonth> Months, string? SnapshotAt = null);

public sealed partial class ErpNextDraftClient
{
    private const string ProfitAndLossName = "Profit and Loss Statement";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public string? GetProfitAndLossUrl(DateOnly from, DateOnly to)
    {
        if (TrustedSite() is not { } site || !ValidReference(settings.Company, 140)) return null;
        var filters = ReportFilters(from, to);
        return new Uri(site, "desk/query-report/" + Uri.EscapeDataString(ProfitAndLossName) + "?" +
            string.Join("&", filters.Select(pair => pair.Key + "=" +
                Uri.EscapeDataString(Convert.ToString(pair.Value, Invariant)!)))).AbsoluteUri;
    }

    public async Task<ErpProfitAndLoss> ReadProfitAndLossAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var site = ValidateConnection();
        if (!ValidReference(settings.Company, 140)) throw new ErpNextDraftException("erpnext_configuration");
        if (from == default || to < from || to.DayNumber - from.DayNumber > 365)
            throw new ErpNextDraftException("erpnext_report_period");

        using var company = await GetReportDocument(site, DocumentPath("Company", settings.Company), true, ct);
        var identity = Field(company.RootElement, "data");
        if (Text(identity, "name") != settings.Company || Text(identity, "default_currency") != "USD")
            throw new ErpNextDraftException("erpnext_configuration");

        var path = "api/method/frappe.desk.query_report.run?report_name=" + Uri.EscapeDataString(ProfitAndLossName)
            + "&_lang=en&are_default_filters=0&ignore_prepared_report=1&filters="
            + Uri.EscapeDataString(JsonSerializer.Serialize(ReportFilters(from, to)));
        using var report = await GetReportDocument(site, path, false, ct);
        return ParseProfitAndLoss(Field(report.RootElement, "message"), from, to);
    }

    // Use the same date range, finance book and display options as ERPNext's native report.
    private Dictionary<string, object> ReportFilters(DateOnly from, DateOnly to) => new()
    {
        ["company"] = settings.Company, ["filter_based_on"] = "Date Range", ["periodicity"] = "Monthly",
        ["period_start_date"] = IsoDate(from), ["period_end_date"] = IsoDate(to), ["presentation_currency"] = "USD",
        ["selected_view"] = "Report", ["accumulated_values"] = 0, ["include_default_book_entries"] = 1,
        ["show_zero_values"] = 0,
    };

    private async Task<JsonDocument> GetReportDocument(Uri site, string path, bool companyLookup, CancellationToken ct,
        bool capitalHistory = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        using var request = Request(HttpMethod.Get, site, path);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ErpNextDraftException("erpnext_report_permission");
            if (companyLookup && response.StatusCode == HttpStatusCode.NotFound)
                throw new ErpNextDraftException("erpnext_configuration");
            if (!response.IsSuccessStatusCode) throw new ErpNextDraftException("erpnext_unavailable");

            if (capitalHistory && response.Content.Headers.ContentLength > 8 * 1024 * 1024)
                throw new ErpNextDraftException("erpnext_capital_history_limit");

            // Reports include source rows even though only summaries leave this adapter.
            await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024).WaitAsync(timeout.Token);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        }
        catch (HttpRequestException ex) when (capitalHistory && ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new ErpNextDraftException("erpnext_capital_history_limit");
        }
        catch (JsonException) { throw InvalidReport(); }
        catch (Exception ex) when (IsTransportFailure(ex, ct)) { throw new ErpNextDraftException("erpnext_unavailable"); }
    }

    private ErpProfitAndLoss ParseProfitAndLoss(JsonElement report, DateOnly from, DateOnly to)
    {
        var first = new DateOnly(from.Year, from.Month, 1);
        int monthCount = 1 + (to.Year - from.Year) * 12 + to.Month - from.Month;
        var months = Enumerable.Range(0, monthCount).Select(first.AddMonths).ToArray();
        var expectedKeys = months.Select(m => m.ToString("MMM_yyyy", Invariant).ToLowerInvariant()).ToArray();
        var columns = ArrayField(report, "columns").Where(c => Text(c, "fieldtype") == "Currency").ToArray();
        var keys = columns.Select(c => Text(c, "fieldname"));
        if (!keys.SequenceEqual(expectedKeys.Append("total")) || Field(report, "custom_filters").ValueKind is not
                (JsonValueKind.Undefined or JsonValueKind.Null))
            throw InvalidReport();

        var snapshotAt = SnapshotTime(report);
        var summary = ArrayField(report, "report_summary");
        if (summary.Length != 3) throw InvalidReport();
        var labels = new[] { "Total Income", "Total Expense", "Net Profit" };
        var values = new decimal[3];
        for (int i = 0; i < summary.Length; i++)
        {
            if (Text(summary[i], "label") != labels[i] || Text(summary[i], "currency") != "USD"
                || Text(summary[i], "datatype") != "Currency") throw InvalidReport();
            values[i] = Amount(Field(summary[i], "value"));
        }

        var chart = Field(report, "chart");
        if (Text(chart, "currency") != "USD") throw InvalidReport();
        var chartData = Field(chart, "data");
        var labelsByMonth = columns.Take(monthCount).Select(c => Text(c, "label")).ToArray();
        var chartLabels = ArrayField(chartData, "labels");
        if (labelsByMonth.Any(string.IsNullOrWhiteSpace) || labelsByMonth.Distinct().Count() != monthCount
            || !chartLabels.Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null).SequenceEqual(labelsByMonth))
            throw InvalidReport();
        var series = new Dictionary<string, decimal[]>(StringComparer.Ordinal);
        foreach (var dataset in ArrayField(chartData, "datasets"))
        {
            var name = Text(dataset, "name");
            var numbers = ArrayField(dataset, "values");
            if (name is not ("Income" or "Expense" or "Net Profit/Loss") || numbers.Length != months.Length
                || !series.TryAdd(name, numbers.Select(Amount).ToArray())) throw InvalidReport();
        }

        var rows = ArrayField(report, "result");
        if (rows.Length == 0)
        {
            if (series.Count != 0 || values.Any(v => v != 0)) throw InvalidReport();
            return new(settings.Company, false, null, null, null, [], snapshotAt);
        }

        // Real account rows echo the exact requested start/end (including partial months).
        // A valid break-even report can have nonzero accounts with all three summary values zero.
        var accounts = rows.Where(row => Field(row, "has_value").ValueKind != JsonValueKind.Undefined).ToList();
        if (!accounts.Any(row => IsTrue(Field(row, "has_value")))
            || accounts.Any(row => Text(row, "year_start_date") != IsoDate(from)
                || Text(row, "year_end_date") != IsoDate(to) || Text(row, "currency") != "USD")
            || !series.ContainsKey("Income") && !series.ContainsKey("Expense")) throw InvalidReport();

        var emptySeries = new decimal[months.Length];
        var income = series.GetValueOrDefault("Income", emptySeries);
        var expense = series.GetValueOrDefault("Expense", emptySeries);
        var profit = series.GetValueOrDefault("Net Profit/Loss", emptySeries);
        var result = new List<ErpProfitAndLossMonth>(months.Length);
        for (int i = 0; i < months.Length; i++)
        {
            if (income[i] - expense[i] != profit[i]) throw InvalidReport();
            result.Add(new(months[i].ToString("yyyy-MM", Invariant), Usd(income[i]), Usd(expense[i]), Usd(profit[i])));
        }
        if (income.Sum() != values[0] || expense.Sum() != values[1] || profit.Sum() != values[2]) throw InvalidReport();
        return new(settings.Company, true, Usd(values[0]), Usd(values[1]), Usd(values[2]), result, snapshotAt);
    }

    private static JsonElement Field(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static JsonElement[] ArrayField(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().ToArray() : throw InvalidReport();
    private static bool IsTrue(JsonElement value) => value.ValueKind == JsonValueKind.True ||
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int flag) && flag == 1;

    private static string? SnapshotTime(JsonElement report)
    {
        var flag = Field(report, "snapshot_report");
        var stamp = Field(report, "snapshot_at");
        if (!IsTrue(flag))
        {
            if (flag.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False ||
                (flag.ValueKind == JsonValueKind.Number && flag.TryGetInt32(out int n) && n == 0))
            {
                if (stamp.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
            }
            throw InvalidReport();
        }
        // Frappe serializes this DB datetime in the ERP site timezone, with no UTC offset.
        if (stamp.ValueKind != JsonValueKind.String || !DateTime.TryParseExact(stamp.GetString(),
            ["yyyy-MM-dd HH:mm:ss.FFFFFF", "yyyy-MM-dd'T'HH:mm:ss.FFFFFF"], Invariant, DateTimeStyles.None, out var local))
            throw InvalidReport();
        return local.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", Invariant);
    }

    private static decimal Amount(JsonElement value)
    {
        var raw = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        if (!decimal.TryParse(raw, NumberStyles.Float, Invariant, out var amount) ||
            amount is > 1_000_000_000_000_000m or < -1_000_000_000_000_000m) throw InvalidReport();
        // The native report rounds its data to three decimals. JSON can retain binary-float residue.
        var rounded = decimal.Round(amount, 3, MidpointRounding.AwayFromZero);
        if (Math.Abs(amount - rounded) > 0.000001m) throw InvalidReport();
        return rounded;
    }

    private static string IsoDate(DateOnly value) => value.ToString("yyyy-MM-dd", Invariant);
    private static string Usd(decimal value) => value.ToString("0.00#", Invariant);
    private static ErpNextDraftException InvalidReport() => new("erpnext_report_invalid");
}
