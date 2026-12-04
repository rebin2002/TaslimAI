using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class WaylSettlementServiceTests
{
    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
    private static readonly Guid Actor = Guid.NewGuid();

    [Fact]
    public async Task Batch_matches_independent_statement_and_bank_evidence_and_void_preserves_history()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new WaylSettlementService(db);
        var p1 = await PaymentAsync(db, 100_000, 2_000);
        var p2 = await PaymentAsync(db, 200_000, 4_000);
        var refund = await RefundAsync(db, p1, 30_000, true);
        await RefundAsync(db, p1, 4_000, false);
        var knownRefunds = await service.CandidatesAsync("refund", Day, 1, 10, default);
        Assert.Equal(refund, Assert.Single(knownRefunds.Items).SourceId);
        Assert.True(knownRefunds.Items[0].Date > Day); // Authenticated readback arrived after the settlement.
        var request = new WaylSettlementCreateRequest(Guid.NewGuid(), " STMT/1 ", Day, "264001", [p1, p2], [refund]);
        var created = await service.CreateAsync(request, Actor, default);
        Assert.Equal(("300000", "6000", "30000", "264000", "1", "difference"),
            (created.Batch.GrossIqd, created.Batch.FeeIqd, created.Batch.RefundIqd, created.Batch.ExpectedNetIqd,
             created.Batch.StatementDifferenceIqd, created.Batch.Status));
        Assert.Equal(3, created.Lines.Count);
        Assert.Equal(created.Batch.Id, (await service.CreateAsync(request with { CollectionIds = [p2, p1] }, Actor, default)).Batch.Id);
        Assert.Equal("settlement_request_conflict", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateAsync(request with { StatementNetIqd = "264000" }, Actor, default))).Code);
        Assert.Empty((await service.CandidatesAsync("collection", Day, 1, 10, default)).Items);
        Assert.Equal("settlement_source_unavailable", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateAsync(request with { RequestId = Guid.NewGuid(), StatementReference = "another statement" }, Actor, default))).Code);
        var bank = new WaylSettlementBankRequest(created.Batch.Revision, "Bank-100", Day.AddDays(1), "263999");
        var matched = await service.BankAsync(created.Batch.Id, bank, Actor, default);
        Assert.Equal(("-2", "difference"), (matched.Batch.BankDifferenceIqd, matched.Batch.Status));
        Assert.Equal(matched.Batch.Revision, (await service.BankAsync(created.Batch.Id, bank, Actor, default)).Batch.Revision);
        var cancel = new WaylSettlementVoidRequest(matched.Batch.Revision, "Read statement column incorrectly", "Corrected sheet 1");
        var stale = await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.VoidAsync(created.Batch.Id, cancel with { Revision = created.Batch.Revision }, Actor, default));
        Assert.Equal(409, stale.StatusCode);
        var voided = await service.VoidAsync(created.Batch.Id, cancel, Actor, default);
        Assert.Equal("void", voided.Batch.Status);
        Assert.Equal(cancel.EvidenceReference, voided.Batch.VoidEvidence);
        Assert.Equal(Actor, voided.Batch.VoidedBy);
        Assert.Equal("-2", voided.Batch.BankDifferenceIqd);
        Assert.Equal(3, voided.Lines.Count);
        Assert.Equal(voided.Batch.Revision, (await service.VoidAsync(created.Batch.Id, cancel, Actor, default)).Batch.Revision);
        Assert.Equal("void", (await service.CreateAsync(request, Actor, default)).Batch.Status);
        var fixedBatch = await service.CreateAsync(request with { RequestId = Guid.NewGuid(), StatementNetIqd = "264000" }, Actor, default);
        Assert.Equal("awaitingBank", fixedBatch.Batch.Status);
        var corrected = await service.BankAsync(fixedBatch.Batch.Id, bank with { Revision = fixedBatch.Batch.Revision, BankNetIqd = "264000" }, Actor, default);
        Assert.Equal(("reconciled", "0", "0"), (corrected.Batch.Status, corrected.Batch.StatementDifferenceIqd, corrected.Batch.BankDifferenceIqd));
        Assert.Equal(2, (await service.ListAsync(1, 1, default)).TotalCount);
        Assert.Equal("void", (await service.GetAsync(voided.Batch.Id, default)).Batch.Status);
    }

    [Fact]
    public async Task Zero_and_refund_only_movements_are_exact_and_bank_and_statement_references_cannot_be_double_used()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var service = new WaylSettlementService(db);
        const decimal big = 9_007_199_254_740_993m; // Beyond JavaScript's exact Number integer range.
        var p = await PaymentAsync(db, big, 3);
        var full = await RefundAsync(db, p, big - 3, true);
        var other = await PaymentAsync(db, 25, 0);
        var negative = await RefundAsync(db, other, 25, true);
        var request = new WaylSettlementCreateRequest(Guid.NewGuid(), "pair", Day, "0", [p], [full]);
        var zero = await service.CreateAsync(request, Actor, default);
        Assert.Equal("9007199254740993", zero.Batch.GrossIqd);
        Assert.Equal("0", zero.Batch.ExpectedNetIqd);
        var first = await service.BankAsync(zero.Batch.Id, new(zero.Batch.Revision, "B-02", Day, "0"), Actor, default);
        Assert.Equal("reconciled", first.Batch.Status);
        var refundOnly = request with { RequestId = Guid.NewGuid(), CollectionIds = [], RefundIds = [negative], StatementNetIqd = "-25" };
        Assert.Equal("settlement_reference_used", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateAsync(refundOnly with { StatementReference = " PAIR " }, Actor, default))).Code);
        var refund = await service.CreateAsync(refundOnly with { StatementReference = "refund-only" }, Actor, default);
        Assert.Equal("-25", refund.Batch.ExpectedNetIqd);
        Assert.Equal("settlement_bank_reference_used", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.BankAsync(refund.Batch.Id, new(refund.Batch.Revision, " b-02 ", Day, "-25"), Actor, default))).Code);
        var result = await service.BankAsync(refund.Batch.Id, new(refund.Batch.Revision, "B-03", Day, "-25"), Actor, default);
        Assert.Equal("reconciled", result.Batch.Status);
        foreach (var bad in new[] { "", "1.3", "+", "2e4", "14\0", "1000000000000000000" })
            Assert.Equal("invalid_settlement_amount", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
                service.CreateAsync(request with { RequestId = Guid.NewGuid(), StatementNetIqd = bad }, Actor, default))).Code);
        Assert.Equal("invalid_settlement_sources", (await Assert.ThrowsAsync<FinanceWorkflowException>(() =>
            service.CreateAsync(request with { CollectionIds = [p, p] }, Actor, default))).Code);
    }

    [Fact]
    public async Task Legacy_collection_allows_verified_refund_after_its_payment_attempt_began()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var db = new TaslimDbContext(new DbContextOptionsBuilder<TaslimDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var original = await PaymentAsync(db, 2200, 20);
        var refund = await RefundAsync(db, original, 1100, true);
        // Historical verified refunds can reference a payment that predates the collections register.
        db.FinancePayments.Remove(await db.FinancePayments.SingleAsync(p => p.PaymentId == original));
        await db.SaveChangesAsync();
        var service = new WaylSettlementService(db);
        Assert.Equal(refund, Assert.Single((await service.CandidatesAsync("refund", Day, 1, 10, default)).Items).SourceId);
        Assert.Empty((await service.CandidatesAsync("refund", Day.AddDays(-4), 1, 10, default)).Items);
        Assert.Empty((await service.CandidatesAsync("collection", Day, 1, 10, default)).Items);
    }

    [DisposablePostgresFact]
    public async Task Simultaneous_batches_cannot_claim_the_same_collection_or_partially_claim_other_lines()
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!;
        var schema = $"settlement_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false }.ConnectionString;
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(scoped);
            Guid common, left, right;
            await using (var setup = new TaslimDbContext(options.Options))
            {
                await setup.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                common = await PaymentAsync(setup, 200, 2);
                left = await PaymentAsync(setup, 200, 2);
                right = await PaymentAsync(setup, 200, 2);
            }
            options.AddInterceptors(new Race());
            async Task<string> TryClaim(string reference, Guid other)
            {
                await using var db = new TaslimDbContext(options.Options);
                var service = new WaylSettlementService(db);
                try
                {
                    await service.CreateAsync(new(Guid.NewGuid(), reference, Day, "396", [common, other], []), Actor, default);
                    return "created";
                }
                catch (FinanceWorkflowException ex) { return ex.Code; }
            }
            var results = await Task.WhenAll(TryClaim("left", left), TryClaim("right", right));
            Assert.Contains("created", results);
            Assert.Contains("settlement_source_unavailable", results);
            await using var audit = new TaslimDbContext(options.Options);
            Assert.Equal(1, await audit.WaylSettlements.CountAsync());
            Assert.Equal(2, await audit.WaylSettlementLines.CountAsync());
            Assert.Single((await new WaylSettlementService(audit).CandidatesAsync("collection", Day, 1, 10, default)).Items);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class Race : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource bothInserting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref count) == 2) bothInserting.TrySetResult();
            await bothInserting.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private static async Task<Guid> PaymentAsync(TaslimDbContext db, decimal gross, decimal fee)
    {
        var id = Guid.NewGuid();
        var before = Day.AddDays(-3).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var workspace = new Workspace { Id = Guid.NewGuid(), Name = "Settlement test", Slug = id.ToString("N"), CreatedAt = before, UpdatedAt = before };
        var payment = new PaymentAttempt
        {
            Id = id, WorkspaceId = workspace.Id, Provider = "wayl", ProviderPaymentReference = $"payment-{id:N}",
            Currency = "IQD", Amount = gross, IdempotencyKey = id.ToString("N"), Status = PaymentAttemptStatus.Succeeded,
            CreatedAt = before, UpdatedAt = before, SucceededAt = before
        };
        var source = new PaymentEvent { Id = Guid.NewGuid(), Provider = "wayl", ProviderEventReference = $"event-{id:N}",
            Type = PaymentEventType.PaymentSucceeded, Status = PaymentEventStatus.Processed, SignatureVerified = true, PaymentAttemptId = id,
            WorkspaceId = workspace.Id, OccurredAt = before, ReceivedAt = before, ProcessedAt = before };
        db.AddRange(workspace, payment, source, new FinancePayment { PaymentId = id, PaymentEventId = source.Id, PaymentReference = payment.ProviderPaymentReference,
            GrossIqd = gross, VerifiedAt = before, PayoutDate = Day, PayoutReference = $"line-{id:N}", PayoutMatchedAt = before, PayoutMatchedBy = Actor,
            NetIqd = gross - fee, FeeIqd = fee });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> RefundAsync(TaslimDbContext db, Guid paymentId, decimal amount, bool verified)
    {
        var payment = await db.PaymentAttempts.AsNoTracking().SingleAsync(x => x.Id == paymentId);
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var source = new PaymentEvent { Id = Guid.NewGuid(), Provider = "wayl", ProviderEventReference = $"event-{id:N}",
            Type = PaymentEventType.RefundIssued, Status = PaymentEventStatus.Processed, SignatureVerified = true, PaymentAttemptId = paymentId,
            WorkspaceId = payment.WorkspaceId, OccurredAt = now, ReceivedAt = now, ProcessedAt = now };
        var refund = new PaymentRefund { Id = id, WorkspaceId = payment.WorkspaceId, Provider = "wayl", ProviderRefundReference = $"refund-{id:N}",
            Status = PaymentRefundStatus.Succeeded, PaymentAttemptId = paymentId, Currency = "IQD", Amount = amount, IdempotencyKey = id.ToString("N"),
            CreatedAt = now, UpdatedAt = now, CompletedAt = now };
        db.AddRange(source, refund);
        if (verified) db.FinanceRefunds.Add(new FinanceRefund { RefundId = id, PaymentId = paymentId, PaymentEventId = source.Id,
            RefundReference = refund.ProviderRefundReference, PaymentReference = payment.ProviderPaymentReference!, AmountIqd = amount, VerifiedAt = now });
        await db.SaveChangesAsync();
        return id;
    }
}
