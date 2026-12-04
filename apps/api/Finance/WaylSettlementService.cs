using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Persistence;

namespace Taslim.Api.Finance;

public sealed record WaylSettlementCreateRequest(Guid RequestId, string StatementReference, DateOnly PayoutDate,
    string StatementNetIqd, IReadOnlyList<Guid>? CollectionIds, IReadOnlyList<Guid>? RefundIds);
public sealed record WaylSettlementBankRequest(Guid Revision, string BankReference, DateOnly BankDate, string BankNetIqd);
public sealed record WaylSettlementVoidRequest(Guid Revision, string Reason, string EvidenceReference);
public sealed record WaylSettlementRow(Guid Id, Guid Revision, string StatementReference, DateOnly PayoutDate,
    string StatementNetIqd, string GrossIqd, string FeeIqd, string RefundIqd, string ExpectedNetIqd,
    string StatementDifferenceIqd, string? BankReference, DateOnly? BankDate, string? BankNetIqd,
    string? BankDifferenceIqd, string Status, DateTime CreatedAt, Guid CreatedBy, DateTime? BankMatchedAt,
    Guid? BankMatchedBy, DateTime? VoidedAt, Guid? VoidedBy, string? VoidReason, string? VoidEvidence);
public sealed record WaylSettlementLineRow(string Kind, Guid SourceId, Guid PaymentId, string PaymentReference,
    string SourceReference, DateOnly Date, string AmountIqd, string FeeIqd);
public sealed record WaylSettlementDetail(WaylSettlementRow Batch, IReadOnlyList<WaylSettlementLineRow> Lines);
public sealed record WaylSettlementPage<T>(IReadOnlyList<T> Items, int TotalCount);

public sealed class WaylSettlementService(TaslimDbContext db)
{
    private const int MaxLines = 100;

    public async Task<WaylSettlementPage<WaylSettlementRow>> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        var skip = PageOffset(page, pageSize);
        var query = db.WaylSettlements.AsNoTracking();
        var count = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.PayoutDate).ThenByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id).Skip(skip).Take(pageSize).ToListAsync(ct);
        return new(items.Select(ToRow).ToList(), count);
    }

    public async Task<WaylSettlementDetail> GetAsync(Guid id, CancellationToken ct) =>
        Detail(await FindAsync(id, false, ct));

    public async Task<WaylSettlementPage<WaylSettlementLineRow>> CandidatesAsync(
        string kind, DateOnly payoutDate, int page, int pageSize, CancellationToken ct)
    {
        ValidateDate(payoutDate);
        var skip = PageOffset(page, pageSize);
        if (kind == "collection")
        {
            var query = Collections(payoutDate);
            var count = await query.CountAsync(ct);
            var rows = await query.OrderBy(x => x.PayoutReference).ThenBy(x => x.PaymentId)
                .Skip(skip).Take(pageSize).ToListAsync(ct);
            return new(rows.Select(x => ToLineRow(CollectionLine(x))).ToList(), count);
        }
        if (kind == "refund")
        {
            var query = Refunds(payoutDate);
            var count = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(x => x.VerifiedAt).ThenBy(x => x.RefundId)
                .Skip(skip).Take(pageSize).ToListAsync(ct);
            return new(rows.Select(x => ToLineRow(RefundLine(x))).ToList(), count);
        }
        throw Invalid("invalid_source_kind", "Choose collection or refund.");
    }

    public async Task<WaylSettlementDetail> CreateAsync(WaylSettlementCreateRequest request, Guid actor, CancellationToken ct)
    {
        ValidateDate(request.PayoutDate);
        var reference = Text(request.StatementReference, 160, "statement reference");
        var key = reference.ToUpperInvariant();
        var net = ParseIqd(request.StatementNetIqd);
        var collections = request.CollectionIds ?? [];
        var refunds = request.RefundIds ?? [];
        if (request.RequestId == Guid.Empty || collections.Count > MaxLines || refunds.Count > MaxLines ||
            collections.Count + refunds.Count is < 1 or > MaxLines ||
            collections.Contains(Guid.Empty) || refunds.Contains(Guid.Empty) ||
            collections.Distinct().Count() != collections.Count || refunds.Distinct().Count() != refunds.Count)
            throw Invalid("invalid_settlement_sources", "Provide a request ID and between one and 100 distinct source lines.");

        async Task<WaylSettlementDetail?> ReplayAsync()
        {
            var prior = await db.WaylSettlements.AsNoTracking().Include(x => x.Lines)
                .SingleOrDefaultAsync(x => x.RequestId == request.RequestId, ct);
            if (prior is null) return null;
            if (prior.StatementKey == key && prior.PayoutDate == request.PayoutDate && prior.StatementNetIqd == net &&
                collections.ToHashSet().SetEquals(prior.Lines.Where(x => x.CollectionId.HasValue).Select(x => x.CollectionId!.Value)) &&
                refunds.ToHashSet().SetEquals(prior.Lines.Where(x => x.RefundId.HasValue).Select(x => x.RefundId!.Value)))
                return Detail(prior);
            throw Conflict("settlement_request_conflict", "This request ID already identifies a different statement.");
        }

        var replay = await ReplayAsync();
        if (replay is not null) return replay;

        var paymentIds = collections.ToArray();
        var refundIds = refunds.ToArray();
        var payments = await Collections(request.PayoutDate).Where(x => paymentIds.Contains(x.PaymentId)).ToListAsync(ct);
        var receipts = await Refunds(request.PayoutDate).Where(x => refundIds.Contains(x.RefundId)).ToListAsync(ct);
        if (payments.Count != collections.Count || receipts.Count != refunds.Count)
            return await ReplayAsync() ?? throw Conflict("settlement_source_unavailable",
                "A selected source is missing, already claimed or ineligible for this payout date. Refresh the available lines.");
        if (payments.Any(p => p.GrossIqd < 0 || p.FeeIqd < 0 || p.NetIqd < 0 || p.NetIqd != p.GrossIqd - p.FeeIqd)
            || receipts.Any(r => r.AmountIqd <= 0))
            throw Conflict("settlement_source_invalid", "A selected source has inconsistent amounts.");

        var batch = new WaylSettlement
        {
            Id = Guid.NewGuid(), RequestId = request.RequestId, Revision = Guid.NewGuid(),
            StatementReference = reference, StatementKey = key, PayoutDate = request.PayoutDate, StatementNetIqd = net,
            GrossIqd = payments.Sum(x => x.GrossIqd), FeeIqd = payments.Sum(x => x.FeeIqd!.Value),
            RefundIqd = receipts.Sum(x => x.AmountIqd), CreatedAt = DateTime.UtcNow, CreatedBy = actor,
            Lines = payments.Select(CollectionLine).Concat(receipts.Select(RefundLine)).ToList()
        };
        db.WaylSettlements.Add(batch);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            Detach(batch);
            replay = await ReplayAsync();
            if (replay is not null) return replay;
            if (await db.WaylSettlements.AnyAsync(x => x.VoidedAt == null && x.StatementKey == key, ct))
                throw Conflict("settlement_reference_used", "This provider statement reference is already in use.");
            if (await db.WaylSettlementLines.AnyAsync(x => x.ReleasedAt == null &&
                (x.CollectionId.HasValue && paymentIds.Contains(x.CollectionId.Value) ||
                 x.RefundId.HasValue && refundIds.Contains(x.RefundId.Value)), ct))
                throw Conflict("settlement_source_unavailable", "Another statement already claimed a selected source.");
            // Overlapping sets can reach PostgreSQL's unique indexes in a different order.
            // A deadlock victim is rolled back before its competitor necessarily becomes visible.
            if (ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
                throw Conflict("settlement_change_conflict", "Another reconciliation is in progress. Refresh and retry the same request.");
            throw;
        }
        return Detail(batch);
    }

    public async Task<WaylSettlementDetail> BankAsync(Guid id, WaylSettlementBankRequest request, Guid actor, CancellationToken ct)
    {
        var reference = Text(request.BankReference, 160, "bank entry reference");
        var bankKey = reference.ToUpperInvariant();
        var net = ParseIqd(request.BankNetIqd);
        ValidateDate(request.BankDate);
        var batch = await FindAsync(id, true, ct);
        if (request.BankDate < batch.PayoutDate)
            throw Invalid("invalid_bank_date", "The bank date must be on or after the payout date.");

        bool AlreadyRecorded(WaylSettlement value) => value.VoidedAt == null && value.BankKey == bankKey &&
            value.BankDate == request.BankDate && value.BankNetIqd == net;
        if (AlreadyRecorded(batch)) return Detail(batch);
        if (batch.VoidedAt != null || batch.BankKey != null || request.Revision != batch.Revision)
            throw Conflict("settlement_change_conflict", "This statement was voided, changed or already has different bank evidence.");

        batch.BankReference = reference;
        batch.BankKey = bankKey;
        batch.BankDate = request.BankDate;
        batch.BankNetIqd = net;
        batch.BankMatchedAt = DateTime.UtcNow;
        batch.BankMatchedBy = actor;
        batch.Revision = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            Detach(batch);
            var current = await FindAsync(id, false, ct);
            if (AlreadyRecorded(current)) return Detail(current);
            if (current.Revision != request.Revision)
                throw Conflict("settlement_change_conflict", "Another user changed this statement. Refresh before continuing.");
            if (await db.WaylSettlements.AnyAsync(x => x.Id != id && x.VoidedAt == null && x.BankKey == bankKey, ct))
                throw Conflict("settlement_bank_reference_used", "This bank entry is already matched to a different statement.");
            throw;
        }
        return Detail(batch);
    }

    public async Task<WaylSettlementDetail> VoidAsync(Guid id, WaylSettlementVoidRequest request, Guid actor, CancellationToken ct)
    {
        var reason = Text(request.Reason, 500, "void reason");
        var evidence = Text(request.EvidenceReference, 240, "supporting evidence reference");
        var batch = await FindAsync(id, true, ct);
        bool AlreadyVoided(WaylSettlement value) => value.VoidedAt != null && value.VoidReason == reason && value.VoidEvidence == evidence;
        if (AlreadyVoided(batch)) return Detail(batch);
        if (batch.VoidedAt != null || batch.Revision != request.Revision)
            throw Conflict("settlement_change_conflict", "This statement has already changed. Refresh before continuing.");
        batch.VoidedAt = DateTime.UtcNow;
        batch.VoidedBy = actor;
        batch.VoidReason = reason;
        batch.VoidEvidence = evidence;
        batch.Revision = Guid.NewGuid();
        foreach (var line in batch.Lines) line.ReleasedAt = batch.VoidedAt;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            Detach(batch);
            var current = await FindAsync(id, false, ct);
            if (AlreadyVoided(current)) return Detail(current);
            throw Conflict("settlement_change_conflict", "Another user changed this statement. Refresh before continuing.");
        }
        return Detail(batch);
    }

    private IQueryable<FinancePayment> Collections(DateOnly payoutDate) =>
        db.FinancePayments.AsNoTracking().Where(x => x.PayoutDate == payoutDate && x.PayoutReference != null &&
            x.PayoutMatchedAt != null && x.FeeIqd != null && x.NetIqd != null &&
            !db.WaylSettlementLines.Any(l => l.CollectionId == x.PaymentId && l.ReleasedAt == null));

    private IQueryable<FinanceRefund> Refunds(DateOnly payoutDate)
    {
        var end = payoutDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        // VerifiedAt is when we observed the refund, which may be later than the provider's statement.
        // Only the original collection (or, for legacy collections, the attempt's creation) is a lower bound.
        return from refund in db.FinanceRefunds.AsNoTracking()
               join attempt in db.PaymentAttempts on refund.PaymentId equals attempt.Id
               join payment in db.FinancePayments on refund.PaymentId equals payment.PaymentId into matched
               from receipt in matched.DefaultIfEmpty()
               where (receipt == null ? attempt.CreatedAt : receipt.VerifiedAt) < end &&
                   !db.WaylSettlementLines.Any(l => l.RefundId == refund.RefundId && l.ReleasedAt == null)
               select refund;
    }

    private async Task<WaylSettlement> FindAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = db.WaylSettlements.Include(x => x.Lines);
        return await (tracking ? query : query.AsNoTracking()).SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new FinanceWorkflowException(404, "settlement_not_found", "The settlement could not be found.");
    }

    private void Detach(WaylSettlement batch)
    {
        foreach (var line in batch.Lines.ToArray()) db.Entry(line).State = EntityState.Detached;
        db.Entry(batch).State = EntityState.Detached;
    }

    private static WaylSettlementLine CollectionLine(FinancePayment payment) => new()
    {
        CollectionId = payment.PaymentId, PaymentId = payment.PaymentId, PaymentReference = payment.PaymentReference,
        SourceReference = payment.PayoutReference!, Date = payment.PayoutDate!.Value, AmountIqd = payment.GrossIqd, FeeIqd = payment.FeeIqd!.Value
    };

    private static WaylSettlementLine RefundLine(FinanceRefund refund) => new()
    {
        RefundId = refund.RefundId, PaymentId = refund.PaymentId, PaymentReference = refund.PaymentReference,
        SourceReference = refund.RefundReference, Date = DateOnly.FromDateTime(refund.VerifiedAt), AmountIqd = refund.AmountIqd
    };

    private static WaylSettlementDetail Detail(WaylSettlement batch) => new(ToRow(batch),
        batch.Lines.OrderBy(x => x.RefundId.HasValue).ThenBy(x => x.SourceReference, StringComparer.Ordinal)
            .Select(ToLineRow).ToList());

    private static WaylSettlementLineRow ToLineRow(WaylSettlementLine line) => new(
        line.CollectionId.HasValue ? "collection" : "refund", line.CollectionId ?? line.RefundId!.Value,
        line.PaymentId, line.PaymentReference, line.SourceReference, line.Date, Iqd(line.AmountIqd), Iqd(line.FeeIqd));

    private static WaylSettlementRow ToRow(WaylSettlement batch)
    {
        var expected = batch.GrossIqd - batch.FeeIqd - batch.RefundIqd;
        var statementDifference = batch.StatementNetIqd - expected;
        var bankDifference = batch.BankNetIqd - batch.StatementNetIqd;
        var status = batch.VoidedAt.HasValue ? "void" : statementDifference != 0 || bankDifference is not (null or 0)
            ? "difference" : batch.BankNetIqd.HasValue ? "reconciled" : "awaitingBank";
        return new(batch.Id, batch.Revision, batch.StatementReference, batch.PayoutDate, Iqd(batch.StatementNetIqd),
            Iqd(batch.GrossIqd), Iqd(batch.FeeIqd), Iqd(batch.RefundIqd), Iqd(expected), Iqd(statementDifference), batch.BankReference,
            batch.BankDate, batch.BankNetIqd.HasValue ? Iqd(batch.BankNetIqd.Value) : null,
            bankDifference.HasValue ? Iqd(bankDifference.Value) : null, status, batch.CreatedAt, batch.CreatedBy,
            batch.BankMatchedAt, batch.BankMatchedBy, batch.VoidedAt, batch.VoidedBy, batch.VoidReason, batch.VoidEvidence);
    }

    private static string Iqd(decimal value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static decimal ParseIqd(string? text)
    {
        var digits = text.AsSpan();
        if (!digits.IsEmpty && digits[0] is '+' or '-') digits = digits[1..];
        if (digits.Length is < 1 or > 18 || digits.ContainsAnyExceptInRange('0', '9'))
            throw Invalid("invalid_settlement_amount", "Enter a signed amount in whole IQD, with up to 18 digits.");
        return decimal.Parse(text!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    private static string Text(string? value, int max, string field)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > max || text.Any(char.IsControl))
            throw Invalid("invalid_settlement_reference", $"Enter a valid {field} (up to {max} characters).");
        return text;
    }

    private static int PageOffset(int page, int pageSize)
    {
        if (page < 1 || pageSize is < 1 or > MaxLines || (long)(page - 1) * pageSize > int.MaxValue)
            throw Invalid("invalid_page", "Choose a positive page and a page size between 1 and 100.");
        return (page - 1) * pageSize;
    }

    private static void ValidateDate(DateOnly date)
    {
        if (date == default || date > DateOnly.FromDateTime(DateTime.UtcNow))
            throw Invalid("invalid_settlement_date", "Use a valid date no later than today (UTC).");
    }

    private static FinanceWorkflowException Invalid(string code, string message) => new(400, code, message);
    private static FinanceWorkflowException Conflict(string code, string message) => new(409, code, message);
}
