using System.Globalization;

namespace Taslim.Api.Finance;

public sealed record ProviderBillErpExpected(string Provider, string SupplierInvoiceNumber, DateOnly InvoiceDate, decimal TotalUsd);
public sealed record ProviderBillErpBalance(string DocumentName, decimal OutstandingUsd, string PaymentStatus);

public sealed partial class ErpNextDraftClient
{
    public static string? GetProviderBillUrl(string? name) =>
        IsInvoiceName(name) ? $"https://taslimai.frappe.cloud/desk/purchase-invoice/{Uri.EscapeDataString(name!)}" : null;

    public async Task<ProviderBillErpBalance> ReadPurchaseInvoiceAsync(
        string documentName, ProviderBillErpExpected expected, CancellationToken ct)
    {
        if (!IsInvoiceName(documentName)) throw new ErpNextDraftException("erp_invoice_name_invalid");
        var site = ValidateConnection();
        if (!settings.ProviderBillSuppliers.TryGetValue(expected.Provider, out var supplier) || string.IsNullOrWhiteSpace(supplier))
            throw new ErpNextDraftException("erpnext_configuration");

        var company = await GetAsync<Company>(site, DocumentPath("Company", settings.Company), ct);
        if (company?.Name != settings.Company || company.DefaultCurrency != "USD")
            throw new ErpNextDraftException("erpnext_configuration");

        var invoice = await GetAsync<PurchaseInvoice>(site, "api/v2/document/Purchase%20Invoice/" + Uri.EscapeDataString(documentName), ct)
            ?? throw new ErpNextDraftException("erp_invoice_not_found");
        if (invoice.Docstatus != 1) throw new ErpNextDraftException("erp_invoice_not_submitted");

        // ERPNext stores outstanding_amount in the payable account currency. Only compare it to
        // the USD invoice after verifying the document, company and party currencies.
        if (invoice.Name != documentName || invoice.Company != settings.Company || invoice.Supplier != supplier
            || invoice.BillNo != expected.SupplierInvoiceNumber || invoice.Currency != "USD" || invoice.PartyAccountCurrency != "USD"
            || invoice.IsReturn != 0 || invoice.GrandTotal is null || invoice.BaseGrandTotal != invoice.GrandTotal
            || invoice.OutstandingAmount is not decimal outstanding || decimal.Round(outstanding, 2) != outstanding
            || outstanding is >= 10_000_000_000_000_000m or <= -10_000_000_000_000_000m
            || (!string.IsNullOrEmpty(invoice.BillDate) && invoice.BillDate != expected.InvoiceDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            throw new ErpNextDraftException("erp_invoice_mismatch");

        var payable = Payable(invoice.GrandTotal, invoice.RoundedTotal, invoice.RoundingAdjustment, invoice.DisableRoundedTotal);
        var basePayable = Payable(invoice.BaseGrandTotal, invoice.BaseRoundedTotal, invoice.BaseRoundingAdjustment, invoice.DisableRoundedTotal);
        if (payable != expected.TotalUsd || basePayable != expected.TotalUsd)
            throw new ErpNextDraftException("erp_invoice_mismatch");

        var status = outstanding switch
        {
            < 0 => "creditBalance",
            0 when invoice.Status == "Debit Note Issued" => "credited",
            0 => "settled",
            _ when outstanding < expected.TotalUsd => "partiallySettled",
            _ => "outstanding",
        };
        return new(documentName, outstanding, status);
    }

    private static decimal? Payable(decimal? gross, decimal? rounded, decimal? adjustment, int? disableRounding) =>
        disableRounding == 0 && rounded is not null and not 0 && adjustment is not null and not 0 ? rounded : gross;

    private static bool IsInvoiceName(string? value) =>
        ValidReference(value, 140) && value == value!.Trim() && !value.Contains('\\')
        && !value.Split('/').Any(segment => segment is "" or "." or "..");

    private sealed record PurchaseInvoice(string? Name, int? Docstatus, string? Company, string? Supplier,
        string? BillNo, string? BillDate, string? Currency, string? PartyAccountCurrency, int? IsReturn,
        decimal? GrandTotal, decimal? BaseGrandTotal, int? DisableRoundedTotal, decimal? RoundingAdjustment, decimal? BaseRoundingAdjustment,
        decimal? RoundedTotal, decimal? BaseRoundedTotal, decimal? OutstandingAmount, string? Status);
}
