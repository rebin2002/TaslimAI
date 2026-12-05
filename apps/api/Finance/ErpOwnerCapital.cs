using System.Globalization;
using System.Text.Json;

namespace Taslim.Api.Finance;

public sealed record ErpOwnerCapitalAccount(string Account, bool HasEntries, string OpeningUsd, string CreditsUsd,
    string DebitsUsd, string AdjustmentsUsd, string NetMovementUsd, string ClosingUsd);

public sealed record ErpOwnerCapital(string Company, bool HasEntries, string OpeningUsd, string CreditsUsd,
    string DebitsUsd, string AdjustmentsUsd, string NetMovementUsd, string ClosingUsd,
    IReadOnlyList<ErpOwnerCapitalAccount> Accounts, string? SnapshotAt, int ExcludedFutureOpeningEntries);

public sealed partial class ErpNextDraftClient
{
    private const string GeneralLedgerName = "General Ledger";
    // MariaDB's earliest supported DATE. Reading the whole ledger for these designated accounts
    // gives per-account opening balances and a consistent cut of period activity in one ERP report.
    private static readonly DateOnly HistoryStart = new(1000, 1, 1);

    public async Task<ErpOwnerCapital> ReadOwnerCapitalAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var site = ValidateConnection();
        if (!ValidReference(settings.Company, 140)) throw new ErpNextDraftException("erpnext_configuration");
        if (from < HistoryStart || to < from || to.DayNumber - from.DayNumber > 365)
            throw new ErpNextDraftException("erpnext_report_period");
        var accounts = CapitalAccounts();
        var filters = CapitalFilters(HistoryStart, to, accounts);
        var path = "api/method/frappe.desk.query_report.run?report_name=" + Uri.EscapeDataString(GeneralLedgerName)
            + "&_lang=en&are_default_filters=0&ignore_prepared_report=1&filters="
            + Uri.EscapeDataString(JsonSerializer.Serialize(filters));
        if (path.Length > 7900) throw InvalidCapitalAccounts();

        using var company = await GetReportDocument(site, DocumentPath("Company", settings.Company), true, ct);
        var identity = Field(company.RootElement, "data");
        if (Text(identity, "name") != settings.Company || Text(identity, "default_currency") != "USD")
            throw new ErpNextDraftException("erpnext_configuration");

        foreach (var account in accounts)
        {
            try
            {
                using var doc = await GetReportDocument(site, DocumentPath("Account", account), true, ct);
                var data = Field(doc.RootElement, "data");
                // A disabled leaf can still hold historical owner capital.
                if (Text(data, "name") != account || Text(data, "company") != settings.Company
                    || Text(data, "root_type") != "Equity" || Text(data, "report_type") != "Balance Sheet"
                    || Text(data, "account_currency") != "USD" || !IsZeroFlag(Field(data, "is_group")))
                    throw InvalidCapitalAccounts();
            }
            catch (ErpNextDraftException ex) when (ex.Code == "erpnext_configuration")
            {
                throw InvalidCapitalAccounts();
            }
        }

        using var document = await GetReportDocument(site, path, false, ct, capitalHistory: true);
        return ParseOwnerCapital(Field(document.RootElement, "message"), accounts, from, to);
    }

    public string? GetOwnerCapitalUrl(DateOnly from, DateOnly to)
    {
        if (TrustedSite() is not { } site || !ValidReference(settings.Company, 140)) return null;
        var filters = CapitalFilters(from, to, CapitalAccounts());
        var query = string.Join("&", filters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(
            pair.Value is string[] list ? JsonSerializer.Serialize(list) : Convert.ToString(pair.Value, Invariant)!)));
        return new Uri(site, "desk/query-report/" + Uri.EscapeDataString(GeneralLedgerName) + "?" + query).AbsoluteUri;
    }

    private string[] CapitalAccounts()
    {
        var names = settings.OwnerCapitalAccounts;
        if (names is not { Length: > 0 } || names.Any(n => !ValidReference(n, 140) || n.Trim() != n)
            || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw InvalidCapitalAccounts();
        return names;
    }

    private Dictionary<string, object> CapitalFilters(DateOnly from, DateOnly to, string[] accounts) => new()
    {
        ["company"] = settings.Company, ["account"] = accounts,
        ["from_date"] = IsoDate(from), ["to_date"] = IsoDate(to), ["presentation_currency"] = "USD",
        ["categorize_by"] = "", ["show_opening_entries"] = 1, ["show_cancelled_entries"] = 0,
        ["include_default_book_entries"] = 1, ["show_amount_in_company_currency"] = 1,
    };

    private ErpOwnerCapital ParseOwnerCapital(JsonElement report, string[] accounts, DateOnly from, DateOnly to)
    {
        if (Field(report, "custom_filters").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw InvalidReport();
        var columns = ArrayField(report, "columns");
        foreach (var (name, kind) in new[] { ("gl_entry", "Link"), ("account", "Link"), ("posting_date", "Date"),
            ("debit", "Currency"), ("credit", "Currency") })
        {
            if (columns.Count(c => Text(c, "fieldname") == name && Text(c, "fieldtype") == kind) != 1)
                throw InvalidReport();
        }

        if (columns.Count(c => Text(c, "fieldname") == "voucher_type") != 1) throw InvalidReport();
        var rows = ArrayField(report, "result");
        if (rows.Length < 3) throw InvalidReport();
        CheckLedgerMarker(rows[0], "'Opening'", 0, 0);
        var byAccount = accounts.ToDictionary(a => a, _ => new CapitalBalance(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var excludedFutureOpenings = 0;
        decimal grossDebit = 0, grossCredit = 0, absoluteDebit = 0, absoluteCredit = 0;
        for (var i = 1; i < rows.Length - 2; i++)
        {
            var row = rows[i];
            var id = Text(row, "gl_entry");
            var opening = Text(row, "is_opening");
            var voucher = Text(row, "voucher_type");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id) || opening is not ("Yes" or "No")
                || string.IsNullOrWhiteSpace(voucher) || Text(row, "account") is not { } account
                || !byAccount.TryGetValue(account, out var balance) || !IsUsdLedgerRow(row)
                || !DateOnly.TryParseExact(Text(row, "posting_date"), "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date)
                || date < HistoryStart || (date > to && opening != "Yes"))
                throw InvalidReport();

            var debit = LedgerAmount(row, "debit");
            var credit = LedgerAmount(row, "credit");
            grossDebit += debit;
            grossCredit += credit;
            absoluteDebit += Math.Abs(debit);
            absoluteCredit += Math.Abs(credit);
            // ERPNext can include marked opening journals posted after the report's end.
            // Reconcile them to ERP's gross totals, and exclude them from this as-of balance.
            if (date > to)
            {
                excludedFutureOpenings++;
                continue;
            }
            balance.HasEntries = true;
            if (date < from) balance.Opening += credit - debit;
            else if (opening == "Yes" || voucher == "Period Closing Voucher") balance.Adjustments += credit - debit;
            else
            {
                balance.Credits += credit;
                balance.Debits += debit;
            }
        }
        CheckLedgerMarker(rows[^2], "'Total'", grossDebit, grossCredit, absoluteDebit, absoluteCredit);
        CheckLedgerMarker(rows[^1], "'Closing (Opening + Total)'", grossDebit, grossCredit, absoluteDebit, absoluteCredit);

        var result = byAccount.Select(pair => pair.Value.ToRow(pair.Key)).ToList();
        var total = new CapitalBalance
        {
            HasEntries = byAccount.Values.Any(b => b.HasEntries), Opening = byAccount.Values.Sum(b => b.Opening),
            Credits = byAccount.Values.Sum(b => b.Credits), Debits = byAccount.Values.Sum(b => b.Debits),
            Adjustments = byAccount.Values.Sum(b => b.Adjustments),
        }.ToRow("");
        return new(settings.Company, total.HasEntries, total.OpeningUsd, total.CreditsUsd, total.DebitsUsd,
            total.AdjustmentsUsd, total.NetMovementUsd, total.ClosingUsd, result, SnapshotTime(report), excludedFutureOpenings);
    }

    private static bool IsZeroFlag(JsonElement field) => field.ValueKind == JsonValueKind.False ||
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out int value) && value == 0;

    private static bool IsUsdLedgerRow(JsonElement row) =>
        Text(row, "account_currency") == "USD" && Text(row, "presentation_currency") == "USD";

    private static void CheckLedgerMarker(JsonElement row, string name, decimal debit, decimal credit,
        decimal absoluteDebit = 0, decimal absoluteCredit = 0)
    {
        if (Text(row, "account") != name || Text(row, "posting_date") != null || Text(row, "gl_entry") != null
            || !IsUsdLedgerRow(row) || !AgreesWithNativeTotal(row, "debit", debit, absoluteDebit)
            || !AgreesWithNativeTotal(row, "credit", credit, absoluteCredit))
            throw InvalidReport();
    }

    private static bool AgreesWithNativeTotal(JsonElement row, string field, decimal calculated, decimal absoluteTurnover)
    {
        // ERP uses binary floats for summation. Output uses the sum of the actual posting rows.
        var tolerance = Math.Min(0.000001m, absoluteTurnover * 0.00000000000001m);
        return Math.Abs(LedgerNumber(row, field) - calculated) <= tolerance;
    }

    private static decimal LedgerAmount(JsonElement row, string field)
    {
        var amount = LedgerNumber(row, field);
        var rounded = decimal.Round(amount, 9, MidpointRounding.AwayFromZero);
        if (Math.Abs(amount - rounded) > 0.00000000001m) throw InvalidReport();
        return rounded;
    }

    private static decimal LedgerNumber(JsonElement row, string field)
    {
        var value = Field(row, field);
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : Text(row, field);
        if (!decimal.TryParse(text, NumberStyles.Float, Invariant, out var result)
            || result is > 100_000_000_000_000_000m or < -100_000_000_000_000_000m) throw InvalidReport();
        return result;
    }

    private sealed class CapitalBalance
    {
        public bool HasEntries;
        public decimal Opening, Credits, Debits, Adjustments;
        public ErpOwnerCapitalAccount ToRow(string account) => new(account, HasEntries, Format(Opening), Format(Credits),
            Format(Debits), Format(Adjustments), Format(Credits - Debits + Adjustments),
            Format(Opening + Credits - Debits + Adjustments));
        private static string Format(decimal value) => value.ToString("0.00#######", Invariant);
    }

    private static ErpNextDraftException InvalidCapitalAccounts() => new("erpnext_capital_accounts");
}
