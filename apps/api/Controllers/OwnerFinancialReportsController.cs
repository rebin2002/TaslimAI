using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;

namespace Taslim.Api.Controllers;

[ApiController]
[Authorize(Policy = FinancePolicies.ManageAccess)]
[Route("api/admin/finance/reports")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OwnerFinancialReportsController(ErpNextDraftClient erp, TimeProvider clock) : ControllerBase
{
    [HttpGet("profit-and-loss")]
    public Task<IActionResult> ProfitAndLoss([FromQuery] string? from, [FromQuery] string? to, CancellationToken ct) =>
        ReadAsync(from, to, async (start, end) =>
        {
            var report = await erp.ReadProfitAndLossAsync(start, end, ct);
            return new
            {
                from = start, to = end, currency = "USD", checkedAt = clock.GetUtcNow(),
                reportUrl = erp.GetProfitAndLossUrl(start, end),
                report.Company, report.SnapshotAt, report.HasActivity, report.IncomeUsd, report.ExpenseUsd, report.NetProfitUsd, report.Months,
            };
        });

    [HttpGet("owner-capital")]
    public Task<IActionResult> OwnerCapital([FromQuery] string? from, [FromQuery] string? to, CancellationToken ct) =>
        ReadAsync(from, to, async (start, end) =>
        {
            var report = await erp.ReadOwnerCapitalAsync(start, end, ct);
            return new
            {
                from = start, to = end, currency = "USD", checkedAt = clock.GetUtcNow(),
                reportUrl = erp.GetOwnerCapitalUrl(start, end),
                report.Company, report.SnapshotAt, report.HasEntries, report.OpeningUsd, report.CreditsUsd, report.DebitsUsd,
                report.AdjustmentsUsd, report.NetMovementUsd, report.ClosingUsd, report.ExcludedFutureOpeningEntries, report.Accounts,
            };
        });

    private async Task<IActionResult> ReadAsync<T>(string? from, string? to, Func<DateOnly, DateOnly, Task<T>> load)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        if (!TryDate(from, out var start) || !TryDate(to, out var end) ||
            start.Year < 1000 || start > end || end > today || end.DayNumber - start.DayNumber >= 366)
            return BadRequest(Error("invalid_report_period", "Choose up to 366 days ending on or before today in UTC."));
        try
        {
            return Ok(await load(start, end));
        }
        catch (ErpNextDraftException ex)
        {
            var (code, message) = ex.Code switch
            {
                "erpnext_disabled" => (ex.Code, "The TaslimAI ERPNext connection is turned off."),
                "erpnext_configuration" => (ex.Code, "Check the ERPNext connection and the TaslimAI company’s USD base currency."),
                "erpnext_capital_accounts" => (ex.Code, "Check the configured USD owner equity posting accounts for the TaslimAI company."),
                "erpnext_capital_history_limit" => (ex.Code, "The full capital ledger exceeds the report size limit. Review the accounts in ERPNext."),
                "erpnext_report_permission" => (ex.Code, "The integration user needs permission to read the TaslimAI report."),
                "erpnext_report_invalid" => (ex.Code, "The ERPNext statement could not be verified for this period."),
                _ => ("erpnext_unavailable", "ERPNext could not return the statement. Try again."),
            };
            return StatusCode(StatusCodes.Status503ServiceUnavailable, Error(code, message));
        }
    }

    private static bool TryDate(string? value, out DateOnly result) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out result);

    private static object Error(string code, string message) => new { error = new { code, message } };
}
