using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Persistence;

namespace Taslim.Api.Finance;

public sealed record ProviderBillRequest(string Provider, string AccountKey, string InvoiceReference,
    DateOnly InvoiceDate, DateOnly PeriodStart, DateOnly PeriodEnd, string EvidenceReference,
    decimal BilledUsageUsd, decimal CreditUsd, IReadOnlyList<ProviderBillInvoiceLine>? InvoiceLines = null, string Currency = "USD",
    decimal TaxUsd = 0m, decimal OtherChargesUsd = 0m);
public sealed record ProviderBillInvoiceLine(DateOnly Day, string Model, decimal AmountUsd);
public sealed record ProviderBillReviewRequest(Guid Revision, string Note, string EvidenceReference);
public sealed record ProviderBillRevision(Guid Revision);
public sealed record ProviderBillRow(Guid Id, string Provider, string AccountKey, string InvoiceReference,
    DateOnly InvoiceDate, DateOnly PeriodStart, DateOnly PeriodEnd, string EvidenceReference,
    decimal BilledUsageUsd, decimal CreditUsd, decimal TaxUsd, decimal OtherChargesUsd, decimal InvoiceTotalUsd, decimal ConfirmedUsd, decimal? VarianceUsd,
    Guid Revision, DateTime CreatedAt, Guid CreatedBy, DateTime? ResolvedAt, Guid? ResolvedBy, string? ResolutionNote,
    string? ResolutionEvidence, DateTime? VoidedAt, Guid? VoidedBy, string? VoidNote, string? VoidEvidence,
    string ReviewStatus, string? ErpInvoiceName, DateTime? ErpLinkedAt, Guid? ErpLinkedBy, DateTime? ErpCheckedAt,
    string? ErpPaymentStatus, decimal? ErpOutstandingUsd, string? ErpUrl);
public sealed record ProviderBillDetail(ProviderBillRow Bill, ProviderBillUsageSummary Usage,
    IReadOnlyList<ProviderBillInvoiceLine> InvoiceLines, IReadOnlyList<ProviderBillLineComparison> ReviewedLineComparisons,
    decimal UnitemizedBilledUsd, decimal? UnallocatedVarianceUsd, ProviderBillUsageSummary? CurrentUsage = null,
    IReadOnlyList<ProviderBillLineComparison>? CurrentLineComparisons = null, string? ReviewedByDisplayName = null,
    string? VoidedByDisplayName = null);

public sealed class ProviderBillService(TaslimDbContext db, ProviderBillUsageService usage)
{
    public async Task<(ProviderBillRow[] Rows, int Total)> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > 100 || (long)(page - 1) * pageSize > int.MaxValue)
            throw new FinanceWorkflowException(400, "invalid_page", "Choose a positive page and a page size between 1 and 100.");
        var total = await db.ProviderBills.CountAsync(ct);
        var bills = await db.ProviderBills.AsNoTracking().OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (bills.Select(bill => Row(bill, Snapshot(bill), ReadList<ProviderBillLineComparison>(bill.ReviewedLinesJson))).ToArray(), total);
    }

    public async Task<ProviderBillDetail> GetAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var bill = await LoadAsync(id, ct);
        var stored = Detail(bill);
        var current = await CurrentUsageAsync(bill, ct);
        var latest = current.EvidenceVersion == stored.Usage.EvidenceVersion ? stored : stored with
        {
            CurrentUsage = current,
            CurrentLineComparisons = await CompareLinesAsync(bill, stored.InvoiceLines, ct),
        };
        var result = await WithActorNamesAsync(latest, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<ProviderBillUsagePage> EvidenceAsync(Guid id, int page, int pageSize, CancellationToken ct)
    {
        var bill = await LoadAsync(id, ct);
        return await usage.ListEvidenceAsync(bill.Provider, bill.AccountKey, bill.PeriodStart, bill.PeriodEnd, page, pageSize, ct);
    }

    public async Task<ProviderBillUsageBreakdownPage> BreakdownAsync(Guid id, int page, int pageSize, CancellationToken ct)
    {
        var bill = await LoadAsync(id, ct);
        return await usage.ListBreakdownAsync(bill.Provider, bill.AccountKey, bill.PeriodStart, bill.PeriodEnd, page, pageSize, ct);
    }

    public async Task<ProviderBillDetail> CreateAsync(ProviderBillRequest request, Guid actor, CancellationToken ct)
    {
        ProviderBillInputs.Period(request.PeriodStart, request.PeriodEnd);
        if (!string.Equals(request.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            throw new FinanceWorkflowException(400, "bill_unsupported_currency", "Enter a provider invoice denominated in USD.");
        if (request.InvoiceDate == default || request.InvoiceDate > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new FinanceWorkflowException(400, "bill_invalid_date", "Enter the invoice date through today.");
        if (!ValidAmount(request.BilledUsageUsd) || request.BilledUsageUsd == 0 || !ValidAmount(request.CreditUsd) ||
            request.CreditUsd > request.BilledUsageUsd || !ValidAmount(request.TaxUsd) || !ValidAmount(request.OtherChargesUsd) ||
            !ValidAmount(request.BilledUsageUsd - request.CreditUsd + request.TaxUsd + request.OtherChargesUsd))
            throw new FinanceWorkflowException(400, "bill_invalid_amount", "Use positive usage charges, nonnegative tax and fees, and credits up to the usage charges. Enter USD amounts in cents.");
        var reference = ProviderBillInputs.Reference(request.InvoiceReference, "invoice reference", 140);
        var invoiceKey = ProviderBillInputs.Reference(reference.ToUpperInvariant(), "invoice reference", 140);
        var evidence = ProviderBillInputs.Reference(request.EvidenceReference, "invoice evidence reference", 240);
        var invoiceLines = NormalizeLines(request);
        var (provider, account) = await ProviderBillInputs.ScopeAsync(usage, request.Provider, request.AccountKey, ct);

        return await WriteAsync(async () =>
        {
            var active = db.ProviderBills.Where(x => x.Provider == provider && x.AccountKey == account && x.VoidedAt == null);
            var existing = await active.AsNoTracking().SingleOrDefaultAsync(x => x.InvoiceKey == invoiceKey, ct);
            if (existing is not null)
            {
                if (existing.InvoiceDate == request.InvoiceDate && existing.PeriodStart == request.PeriodStart &&
                    existing.PeriodEnd == request.PeriodEnd && existing.EvidenceReference == evidence &&
                    existing.BilledUsageUsd == request.BilledUsageUsd && existing.CreditUsd == request.CreditUsd &&
                    existing.TaxUsd == request.TaxUsd && existing.OtherChargesUsd == request.OtherChargesUsd &&
                    ReadList<ProviderBillInvoiceLine>(existing.InvoiceLinesJson).SequenceEqual(invoiceLines))
                    return Detail(existing);
                throw Conflict("bill_reference_conflict", "This account already has a bill with that invoice reference and different details.");
            }
            if (await active.AnyAsync(x => x.PeriodStart <= request.PeriodEnd && x.PeriodEnd >= request.PeriodStart, ct))
                throw Conflict("bill_period_overlap", "An active bill already covers some of these dates for this provider account.");
            var summary = await usage.GetAsync(provider, account, request.PeriodStart, request.PeriodEnd, ct);
            var bill = new ProviderBill
            {
                Id = Guid.NewGuid(), Provider = provider, AccountKey = account, InvoiceReference = reference, InvoiceKey = invoiceKey,
                InvoiceDate = request.InvoiceDate, PeriodStart = request.PeriodStart, PeriodEnd = request.PeriodEnd,
                EvidenceReference = evidence, BilledUsageUsd = request.BilledUsageUsd, CreditUsd = request.CreditUsd,
                TaxUsd = request.TaxUsd, OtherChargesUsd = request.OtherChargesUsd,
                UsageSnapshotJson = JsonSerializer.Serialize(summary), Revision = Guid.NewGuid(), CreatedBy = actor,
                CreatedAt = DateTime.UtcNow
            };
            if (invoiceLines.Length != 0)
            {
                bill.InvoiceLinesJson = JsonSerializer.Serialize(invoiceLines);
                bill.ReviewedLinesJson = JsonSerializer.Serialize(await CompareLinesAsync(bill, invoiceLines, ct));
            }
            db.ProviderBills.Add(bill);
            await db.SaveChangesAsync(ct);
            return Detail(bill);
        }, ct);
    }

    public Task<ProviderBillDetail> RefreshAsync(Guid id, Guid revision, CancellationToken ct) => WriteAsync(async () =>
    {
        var bill = await LoadAsync(id, ct, track: true);
        CheckRevision(bill, revision);
        RequireOpen(bill);
        var summary = await CurrentUsageAsync(bill, ct);
        if (Snapshot(bill).EvidenceVersion != summary.EvidenceVersion)
        {
            bill.UsageSnapshotJson = JsonSerializer.Serialize(summary);
            if (bill.InvoiceLinesJson != null)
                bill.ReviewedLinesJson = JsonSerializer.Serialize(await CompareLinesAsync(bill, ReadList<ProviderBillInvoiceLine>(bill.InvoiceLinesJson), ct));
            await SaveRevisionAsync(bill, ct);
        }
        return Detail(bill);
    }, ct);

    public Task<ProviderBillDetail> ResolveAsync(Guid id, ProviderBillReviewRequest request, Guid actor, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var bill = await LoadAsync(id, ct, track: true);
            var note = ProviderBillInputs.Reference(request.Note, "review note", 500);
            var evidence = ProviderBillInputs.Reference(request.EvidenceReference, "review evidence reference", 240);
            if (bill.VoidedAt == null && bill.ResolvedAt != null && bill.ResolutionNote == note && bill.ResolutionEvidence == evidence)
                return Detail(bill);
            CheckRevision(bill, request.Revision);
            RequireOpen(bill);
            var current = await CurrentUsageAsync(bill, ct);
            if (current.EvidenceVersion != Snapshot(bill).EvidenceVersion)
                throw Conflict("bill_evidence_changed", "Usage evidence changed. Refresh and review the comparison before resolving.");
            bill.ResolvedAt = DateTime.UtcNow;
            bill.ResolvedBy = actor;
            bill.ResolutionNote = note;
            bill.ResolutionEvidence = evidence;
            await SaveRevisionAsync(bill, ct);
            return Detail(bill);
        }, ct);

    public Task<ProviderBillDetail> VoidAsync(Guid id, ProviderBillReviewRequest request, Guid actor, CancellationToken ct) =>
        WriteAsync(async () =>
        {
            var bill = await LoadAsync(id, ct, track: true);
            var note = ProviderBillInputs.Reference(request.Note, "correction reason", 500);
            var evidence = ProviderBillInputs.Reference(request.EvidenceReference, "correction evidence reference", 240);
            if (bill.VoidedAt != null && bill.VoidNote == note && bill.VoidEvidence == evidence) return Detail(bill);
            CheckRevision(bill, request.Revision);
            if (bill.VoidedAt != null || bill.ErpInvoiceName != null)
                throw Conflict("bill_correction_unavailable", "Only a current bill without a linked ERPNext invoice can be voided.");
            bill.VoidedAt = DateTime.UtcNow;
            bill.VoidedBy = actor;
            bill.VoidNote = note;
            bill.VoidEvidence = evidence;
            await SaveRevisionAsync(bill, ct);
            return Detail(bill);
        }, ct);

    // A serializable read of the period range prevents two overlapping bills with different
    // invoice references from both committing. A racing retry sees the winner's durable data.
    private async Task<ProviderBillDetail> WriteAsync(Func<Task<ProviderBillDetail>> work, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var result = await WithActorNamesAsync(await work(), ct);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
                ex.GetBaseException() is PostgresException { SqlState: "40001" or "40P01" or "23505" })
            {
                db.ChangeTracker.Clear();
                if (attempt > 0)
                    throw Conflict("bill_revision_changed", "Another request changed the register. Reload and try again.");
            }
        }
    }

    private async Task<ProviderBill> LoadAsync(Guid id, CancellationToken ct, bool track = false) =>
        await (track ? db.ProviderBills.AsQueryable() : db.ProviderBills.AsNoTracking()).SingleOrDefaultAsync(x => x.Id == id, ct)
        ?? throw new FinanceWorkflowException(404, "bill_not_found", "The provider bill could not be found.");

    private async Task<ProviderBillDetail> WithActorNamesAsync(ProviderBillDetail detail, CancellationToken ct)
    {
        var (reviewed, voided) = (detail.Bill.ResolvedBy, detail.Bill.VoidedBy);
        if (reviewed is null && voided is null) return detail;
        var names = await db.Users.AsNoTracking().Where(user => user.Id == reviewed || user.Id == voided)
            .Select(user => new { user.Id, user.DisplayName }).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return detail with
        {
            ReviewedByDisplayName = reviewed is Guid reviewer ? names.GetValueOrDefault(reviewer) : null,
            VoidedByDisplayName = voided is Guid actor ? names.GetValueOrDefault(actor) : null,
        };
    }

    private Task<ProviderBillUsageSummary> CurrentUsageAsync(ProviderBill bill, CancellationToken ct) =>
        usage.GetAsync(bill.Provider, bill.AccountKey, bill.PeriodStart, bill.PeriodEnd, ct);

    private async Task<IReadOnlyList<ProviderBillLineComparison>> CompareLinesAsync(ProviderBill bill, IReadOnlyList<ProviderBillInvoiceLine> lines, CancellationToken ct) =>
        lines.Count == 0 ? [] : await usage.GetInvoiceLineComparisonsAsync(bill.Provider, bill.AccountKey,
            bill.PeriodStart, bill.PeriodEnd, lines, ct);

    private static ProviderBillInvoiceLine[] NormalizeLines(ProviderBillRequest request)
    {
        if (request.InvoiceLines is null or { Count: 0 }) return [];
        if (request.InvoiceLines.Count > 100)
            throw new FinanceWorkflowException(400, "bill_invalid_lines", "Enter up to 100 invoice lines.");
        var lines = new List<ProviderBillInvoiceLine>(request.InvoiceLines.Count);
        var keys = new HashSet<(DateOnly Day, string Model)>();
        decimal total = 0;
        foreach (var line in request.InvoiceLines)
        {
            if (line is null || line.Day < request.PeriodStart || line.Day > request.PeriodEnd ||
                line.AmountUsd < 0 || line.AmountUsd > request.BilledUsageUsd || decimal.Round(line.AmountUsd, 8) != line.AmountUsd)
                throw new FinanceWorkflowException(400, "bill_invalid_lines", "Each invoice line needs a date in the service period and a valid USD charge.");
            var model = ProviderBillInputs.Reference(line.Model, "invoice line model", 160);
            if (!keys.Add((line.Day, model)) || (total += line.AmountUsd) > request.BilledUsageUsd)
                throw new FinanceWorkflowException(400, "bill_invalid_lines", "Use each day and model once and keep the itemized total within gross service charges.");
            lines.Add(line with { Model = model });
        }
        return lines.OrderBy(x => x.Day).ThenBy(x => x.Model, StringComparer.Ordinal).ToArray();
    }

    private static bool ValidAmount(decimal value) =>
        value >= 0m && value < 10_000_000_000_000_000m && decimal.Round(value, 2) == value;

    private static T[] ReadList<T>(string? json) => json == null ? [] :
        JsonSerializer.Deserialize<T[]>(json) ?? throw new InvalidOperationException("Stored provider bill lines could not be read.");

    private static ProviderBillUsageSummary Snapshot(ProviderBill bill) =>
        JsonSerializer.Deserialize<ProviderBillUsageSummary>(bill.UsageSnapshotJson)
        ?? throw new InvalidOperationException("The stored provider bill comparison could not be read.");

    private static ProviderBillDetail Detail(ProviderBill b)
    {
        var s = Snapshot(b);
        var lines = ReadList<ProviderBillInvoiceLine>(b.InvoiceLinesJson);
        var comparison = ReadList<ProviderBillLineComparison>(b.ReviewedLinesJson);
        var bill = Row(b, s, comparison);
        return new(bill, s, lines, comparison, b.BilledUsageUsd - lines.Sum(x => x.AmountUsd),
            bill.VarianceUsd - comparison.Sum(x => x.VarianceUsd ?? 0m));
    }

    private static ProviderBillRow Row(ProviderBill b, ProviderBillUsageSummary s, IReadOnlyList<ProviderBillLineComparison> lines)
    {
        decimal? difference = s.ConfirmedCount == 0 ? null : b.BilledUsageUsd - s.ConfirmedUsd;
        var status = b.VoidedAt.HasValue ? "void" : !b.ResolvedAt.HasValue ? "open" :
            difference == 0 && s.UnresolvedCount == 0 && s.UnscopedAttemptCount == 0 && s.UnscopedLedgerCount == 0 &&
                lines.All(line => line.VarianceUsd == 0)
                ? "matchedReceipts" : "exceptionReviewed";
        return new(b.Id, b.Provider, b.AccountKey, b.InvoiceReference, b.InvoiceDate, b.PeriodStart, b.PeriodEnd,
            b.EvidenceReference, b.BilledUsageUsd, b.CreditUsd, b.TaxUsd, b.OtherChargesUsd, b.InvoiceTotalUsd, s.ConfirmedUsd, difference, b.Revision,
            b.CreatedAt, b.CreatedBy, b.ResolvedAt, b.ResolvedBy, b.ResolutionNote, b.ResolutionEvidence,
            b.VoidedAt, b.VoidedBy, b.VoidNote, b.VoidEvidence, status, b.ErpInvoiceName, b.ErpLinkedAt, b.ErpLinkedBy,
            b.ErpCheckedAt, b.ErpPaymentStatus, b.ErpOutstandingUsd, ErpNextDraftClient.GetProviderBillUrl(b.ErpInvoiceName));
    }

    private async Task SaveRevisionAsync(ProviderBill bill, CancellationToken ct)
    {
        bill.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    private static void RequireOpen(ProviderBill bill)
    {
        if (bill.ResolvedAt.HasValue || bill.VoidedAt.HasValue)
            throw Conflict("bill_review_closed", "This bill's review is closed.");
    }

    private static void CheckRevision(ProviderBill bill, Guid expected)
    {
        if (bill.Revision != expected) throw Conflict("bill_revision_changed", "Reload the bill before making this change.");
    }

    private static FinanceWorkflowException Conflict(string code, string message) => new(409, code, message);
}
