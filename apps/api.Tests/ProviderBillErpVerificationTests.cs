using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Taslim.Api.Finance;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderBillErpVerificationTests
{
    private static readonly ProviderBillErpExpected Bill = new("sample-provider", "B-104 #A", new DateOnly(2026, 11, 30), 1020);
    private const string DocumentName = "PINV-2026-123";

    private static ErpNextFinanceOptions Settings() => new()
    {
        Enabled = true, Company = "TaslimAI", ApiKey = "fixture", ApiSecret = "test-purchase-read",
        ProviderBillSuppliers = { ["sample-provider"] = "Sample AI LLC" }
    };

    [Theory]
    [InlineData(1020, "Unpaid", "outstanding")]
    [InlineData(120, "Overdue", "partiallySettled")]
    [InlineData(0, "Paid", "settled")]
    [InlineData(0, "Debit Note Issued", "credited")]
    [InlineData(-10, "Paid", "creditBalance")]
    public async Task Reads_the_remaining_payable_in_USD(int outstanding, string erpStatus, string status)
    {
        var site = new PurchaseSite();
        site.Document["outstanding_amount"] = outstanding;
        site.Document["status"] = erpStatus;
        var balance = await site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default);
        Assert.Equal(new ProviderBillErpBalance(DocumentName, outstanding, status), balance);
        Assert.Equal(2, site.Calls);
    }

    [Theory]
    [InlineData("docstatus", "2", "erp_invoice_not_submitted")]
    [InlineData("docstatus", "0", "erp_invoice_not_submitted")]
    [InlineData("supplier", "\"Wrong\"", "erp_invoice_mismatch")]
    [InlineData("company", "\"Wrong\"", "erp_invoice_mismatch")]
    [InlineData("name", "\"Other\"", "erp_invoice_mismatch")]
    [InlineData("bill_no", "\"Other\"", "erp_invoice_mismatch")]
    [InlineData("bill_date", "\"2026-11-29\"", "erp_invoice_mismatch")]
    [InlineData("is_return", "1", "erp_invoice_mismatch")]
    [InlineData("party_account_currency", "\"IQD\"", "erp_invoice_mismatch")]
    [InlineData("currency", "\"IQD\"", "erp_invoice_mismatch")]
    [InlineData("grand_total", "1019", "erp_invoice_mismatch")]
    [InlineData("base_grand_total", "1019", "erp_invoice_mismatch")]
    [InlineData("outstanding_amount", "null", "erp_invoice_mismatch")]
    [InlineData("outstanding_amount", "1011.111", "erp_invoice_mismatch")]
    public async Task Rejects_a_mismatched_or_unposted_invoice(string field, string value, string expectedCode)
    {
        var site = new PurchaseSite();
        site.Document[field] = JsonNode.Parse(value);
        var err = await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        Assert.Equal(expectedCode, err.Code);
    }

    [Fact]
    public async Task Uses_the_rounded_payable_when_ERP_applies_rounding()
    {
        var site = new PurchaseSite();
        site.Document["grand_total"] = 1019.98m;
        site.Document["base_grand_total"] = 1019.98m;
        site.Document["rounded_total"] = 1020;
        site.Document["base_rounded_total"] = 1020;
        site.Document["rounding_adjustment"] = 0.02m;
        site.Document["base_rounding_adjustment"] = 0.02m;
        site.Document["disable_rounded_total"] = 0;
        Assert.Equal("outstanding", (await site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default)).PaymentStatus);
        site.Document["disable_rounded_total"] = 1;
        var err = await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        Assert.Equal("erp_invoice_mismatch", err.Code);
    }

    [Fact]
    public async Task Rejects_foreign_company_currency_an_unmapped_supplier_and_untrusted_sites()
    {
        var site = new PurchaseSite { CompanyCurrency = "IQD" };
        await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        Assert.Equal(1, site.Calls);
        var options = Settings();
        options.ProviderBillSuppliers.Clear();
        await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client(options).ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        options = Settings();
        options.SiteUrl = "https://another-company.frappe.cloud";
        await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client(options).ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        Assert.Equal(1, site.Calls);
    }

    [Fact]
    public async Task Missing_invoice_is_a_read_failure_and_does_not_create_a_document()
    {
        var site = new PurchaseSite { InvoiceStatus = HttpStatusCode.NotFound };
        var err = await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client().ReadPurchaseInvoiceAsync(DocumentName, Bill, default));
        Assert.Equal("erp_invoice_not_found", err.Code);
        Assert.Equal(2, site.Calls);
    }

    [Theory]
    [InlineData("../")]
    [InlineData("/")]
    [InlineData("abc/../Company")]
    [InlineData("malicious\\path")]
    [InlineData("ab\ncd")]
    public async Task Rejects_invalid_document_names_before_contacting_ERP(string name)
    {
        var site = new PurchaseSite();
        var err = await Assert.ThrowsAsync<ErpNextDraftException>(() => site.Client().ReadPurchaseInvoiceAsync(name, Bill, default));
        Assert.Equal("erp_invoice_name_invalid", err.Code);
        Assert.Null(ErpNextDraftClient.GetProviderBillUrl(name));
        Assert.Equal(0, site.Calls);
    }

    [Fact]
    public void Encodes_a_valid_document_name_as_one_Desk_route_parameter() =>
        Assert.Equal("https://taslimai.frappe.cloud/desk/purchase-invoice/BILL%2F2026%20%231",
            ErpNextDraftClient.GetProviderBillUrl("BILL/2026 #1"));

    internal sealed class PurchaseSite : HttpMessageHandler
    {
        public JsonObject Document { get; } = new()
        {
            ["name"] = DocumentName, ["docstatus"] = 1, ["company"] = "TaslimAI", ["supplier"] = "Sample AI LLC",
            ["bill_no"] = Bill.SupplierInvoiceNumber, ["bill_date"] = "2026-11-30", ["currency"] = "USD",
            ["party_account_currency"] = "USD", ["is_return"] = 0, ["grand_total"] = 1020,
            ["base_grand_total"] = 1020, ["outstanding_amount"] = 1020, ["disable_rounded_total"] = 1, ["status"] = "Unpaid"
        };
        public int Calls { get; private set; }
        public string CompanyCurrency { get; init; } = "USD";
        public HttpStatusCode InvoiceStatus { get; init; } = HttpStatusCode.OK;
        public ErpNextDraftClient Client(ErpNextFinanceOptions? options = null) =>
            new(new HttpClient(this), Options.Create(options ?? Settings()));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("taslimai.frappe.cloud", request.RequestUri!.Host);
            Assert.Equal("token", request.Headers.Authorization?.Scheme);
            if (request.RequestUri.AbsolutePath == "/api/v2/document/Company/TaslimAI")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { data = new { name = "TaslimAI", default_currency = CompanyCurrency } })
                });
            Assert.Equal("/api/v2/document/Purchase%20Invoice/" + DocumentName, request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(InvoiceStatus) { Content = JsonContent.Create(new { data = Document }) });
        }
    }
}
