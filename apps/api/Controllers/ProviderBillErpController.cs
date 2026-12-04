using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Authorization;
using Taslim.Api.Finance;
using Taslim.Api.Infrastructure;
using Taslim.Api.Persistence;

namespace Taslim.Api.Controllers;

public sealed record VerifyProviderBillErpRequest([Required, StringLength(140)] string DocumentName);

[ApiController]
[Authorize(Policy = FinancePolicies.Reconcile)]
[Route("api/admin/finance/provider-bills")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProviderBillErpController(TaslimDbContext db, ErpNextDraftClient erp) : ControllerBase
{
    [HttpPost("{id:guid}/erpnext")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.AccountSecurity)]
    public async Task<IActionResult> Verify(Guid id, [FromBody] VerifyProviderBillErpRequest request, CancellationToken ct)
    {
        var bill = await db.Set<ProviderBill>().AsNoTracking().SingleOrDefaultAsync(b => b.Id == id, ct);
        if (bill is null) return ProblemResult(404, "PROVIDER_BILL_NOT_FOUND", "The provider bill could not be found.");
        if (bill.VoidedAt != null || bill.ResolvedAt == null)
            return ProblemResult(409, "ERP_INVOICE_BILL_NOT_RESOLVED", "Resolve the bill before linking its accounting document.");
        if (bill.ErpInvoiceName != null && bill.ErpInvoiceName != request.DocumentName)
            return LinkConflict();

        ProviderBillErpBalance balance;
        try
        {
            balance = await erp.ReadPurchaseInvoiceAsync(request.DocumentName,
                new(bill.Provider, bill.InvoiceReference, bill.InvoiceDate, bill.InvoiceTotalUsd), ct);
        }
        catch (ErpNextDraftException ex)
        {
            return ex.Code switch
            {
                "erp_invoice_name_invalid" => ProblemResult(400, "ERP_INVOICE_NAME_INVALID", "Enter the ERPNext Purchase Invoice document ID."),
                "erp_invoice_not_found" => ProblemResult(404, "ERP_INVOICE_NOT_FOUND", "This Purchase Invoice could not be found in ERPNext."),
                "erp_invoice_not_submitted" => ProblemResult(409, "ERP_INVOICE_NOT_SUBMITTED", "ERPNext has not confirmed an active, submitted Purchase Invoice."),
                "erp_invoice_mismatch" => ProblemResult(409, "ERP_INVOICE_MISMATCH", "The ERPNext invoice details do not match this provider bill."),
                "erpnext_configuration" => ProblemResult(503, "ERP_INVOICE_CONFIGURATION", "Check ERPNext company, supplier mapping and read permissions."),
                "erpnext_disabled" => ProblemResult(503, "ERP_INVOICE_DISABLED", "The ERPNext connector is disabled."),
                _ => ProblemResult(503, "ERP_INVOICE_UNAVAILABLE", "ERPNext could not verify the invoice. Retry later."),
            };
        }

        // A slow read must not overwrite a newer refresh, or link a bill voided while ERPNext was reading it.
        var checkedAt = DateTime.UtcNow;
        var actor = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var query = db.Set<ProviderBill>().Where(b => b.Id == id && b.VoidedAt == null && b.ResolvedAt != null
            && b.ErpInvoiceName == bill.ErpInvoiceName && b.ErpCheckedAt == bill.ErpCheckedAt);
        try
        {
            var changed = await query.ExecuteUpdateAsync(set => set
                .SetProperty(b => b.ErpInvoiceName, balance.DocumentName)
                .SetProperty(b => b.ErpLinkedAt, b => b.ErpLinkedAt ?? checkedAt)
                .SetProperty(b => b.ErpLinkedBy, b => b.ErpLinkedBy ?? actor)
                .SetProperty(b => b.ErpCheckedAt, checkedAt)
                .SetProperty(b => b.ErpPaymentStatus, balance.PaymentStatus)
                .SetProperty(b => b.ErpOutstandingUsd, balance.OutstandingUsd), ct);
            if (changed == 0)
                return ProblemResult(409, "ERP_INVOICE_REFRESH_CONFLICT", "The bill changed during verification. Reload it and retry.");
        }
        catch (DbException)
        {
            if (await db.Set<ProviderBill>().AnyAsync(b => b.Id != id && b.ErpInvoiceName == balance.DocumentName, ct))
                return LinkConflict();
            throw;
        }
        return Ok(new
        {
            ErpInvoiceName = balance.DocumentName, ErpUrl = ErpNextDraftClient.GetProviderBillUrl(balance.DocumentName),
            ErpOutstandingUsd = balance.OutstandingUsd, ErpPaymentStatus = balance.PaymentStatus, ErpCheckedAt = checkedAt,
        });
    }

    private IActionResult LinkConflict() =>
        ProblemResult(409, "ERP_INVOICE_LINK_CONFLICT", "A different link already exists for this bill or ERPNext document.");

    private IActionResult ProblemResult(int status, string code, string message) =>
        StatusCode(status, new { error = new { code, message } });
}
