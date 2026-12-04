using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Controllers;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderBillErpLinkTests
{
    [Fact]
    public async Task A_posted_purchase_invoice_can_belong_to_only_one_supplier_bill()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var first = Bill("account-one");
        var second = Bill("account-two");
        db.AddRange(first, second);
        await db.SaveChangesAsync();

        var reviewer = Guid.NewGuid();
        var site = new ProviderBillErpVerificationTests.PurchaseSite();
        var controller = new ProviderBillErpController(db, site.Client())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, reviewer.ToString()) }, "test")),
            } },
        };
        var request = new VerifyProviderBillErpRequest("PINV-2026-123");
        Assert.IsType<OkObjectResult>(await controller.Verify(first.Id, request, default));
        var callsAfterLink = site.Calls;
        var replacement = Assert.IsType<ObjectResult>(await controller.Verify(first.Id, new("PINV-2026-124"), default));
        Assert.Equal(StatusCodes.Status409Conflict, replacement.StatusCode);
        Assert.Equal(callsAfterLink, site.Calls);
        var conflict = Assert.IsType<ObjectResult>(await controller.Verify(second.Id, request, default));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var records = await db.Set<ProviderBill>().AsNoTracking().ToListAsync();
        var linked = Assert.Single(records, b => b.ErpInvoiceName == request.DocumentName);
        Assert.Equal(first.Id, linked.Id);
        Assert.Equal(reviewer, linked.ErpLinkedBy);
        Assert.Null(records.Single(b => b.Id == second.Id).ErpOutstandingUsd);
    }

    private static ProviderBill Bill(string accountKey) => new()
    {
        Id = Guid.NewGuid(), Provider = "sample-provider", AccountKey = accountKey,
        InvoiceDate = new DateOnly(2026, 11, 30), InvoiceReference = "B-104 #A", InvoiceKey = "B-104 #A",
        BilledUsageUsd = 1020, PeriodStart = new DateOnly(2026, 11, 1), PeriodEnd = new DateOnly(2026, 11, 30),
        EvidenceReference = "test-statement", ResolvedAt = DateTime.UtcNow, Revision = Guid.NewGuid(),
    };
}
