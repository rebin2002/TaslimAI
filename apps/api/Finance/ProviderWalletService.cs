using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;

namespace Taslim.Api.Finance;

public sealed record ProviderWalletStatementInput(
    string Provider, string AccountKey, string StatementReference, string EvidenceReference, string? TopUpEvidenceReference,
    DateOnly PeriodStart, DateOnly PeriodEnd,
    [property: JsonRequired] decimal OpeningUsd, [property: JsonRequired] decimal CashTopUpsUsd,
    [property: JsonRequired] decimal CreditsUsd, [property: JsonRequired] decimal UsageUsd,
    [property: JsonRequired] decimal OtherDebitsUsd, [property: JsonRequired] decimal ClosingUsd,
    int? ExpectedRevision = null, string? CorrectionReason = null);

public sealed record ProviderWalletStatementRow(ProviderWalletStatement Statement, decimal ExpectedClosingUsd,
    decimal VarianceUsd, decimal? PriorClosingUsd, decimal? OpeningDifferenceUsd);
public sealed record ProviderWalletPage(IReadOnlyList<ProviderWalletStatementRow> Statements, bool HasMore);

public sealed class ProviderWalletService(TaslimDbContext db, ProviderBillUsageService usage)
{
    private const int PageSize = 20;

    public async Task<ProviderWalletPage> ListAsync(string provider, string accountKey, int page, CancellationToken ct)
    {
        if (page < 1 || page > int.MaxValue / PageSize)
            throw Invalid("wallet_page", "Choose a valid page.");
        var scope = await ProviderBillInputs.ScopeAsync(usage, provider, accountKey, ct);
        var rows = await db.ProviderWalletStatements.AsNoTracking()
            .Where(s => s.Provider == scope.Provider && s.AccountKey == scope.AccountKey)
            .OrderByDescending(s => s.PeriodStart).Skip((page - 1) * PageSize).Take(PageSize + 1).ToListAsync(ct);
        var result = rows.Take(PageSize).Select((s, i) => Project(s, rows.ElementAtOrDefault(i + 1))).ToList();
        return new(result, rows.Count > PageSize);
    }

    public async Task<ProviderWalletStatementRow> SaveAsync(Guid? id, ProviderWalletStatementInput request, Guid actor, CancellationToken ct)
    {
        var scope = await ProviderBillInputs.ScopeAsync(usage, request.Provider, request.AccountKey, ct);
        ProviderBillInputs.Period(request.PeriodStart, request.PeriodEnd);
        var reference = ProviderBillInputs.Reference(request.StatementReference, "statement identifier", 160);
        var evidence = ProviderBillInputs.Reference(request.EvidenceReference, "provider statement evidence", 240);
        var topUpEvidence = request.CashTopUpsUsd == 0 && string.IsNullOrWhiteSpace(request.TopUpEvidenceReference)
            ? null : ProviderBillInputs.Reference(request.TopUpEvidenceReference, "top-up payment evidence", 240);
        var amounts = new[] { request.OpeningUsd, request.ClosingUsd, request.CashTopUpsUsd, request.CreditsUsd, request.UsageUsd, request.OtherDebitsUsd };
        if (amounts.Any(n => n <= -1_000_000_000m || n >= 1_000_000_000m || n != decimal.Round(n, 6))
            || amounts.Skip(2).Any(n => n < 0))
            throw Invalid("wallet_amounts", "Enter USD amounts below one billion with up to six decimal places. Statement movements must be nonnegative.");
        var reason = id.HasValue ? ProviderBillInputs.Reference(request.CorrectionReason, "correction reason", 240) : null;
        if (id.HasValue != request.ExpectedRevision.HasValue || request.ExpectedRevision is <= 0)
            throw Invalid("wallet_revision", "Supply the current revision when correcting a statement.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var scoped = db.ProviderWalletStatements.Where(s => s.Provider == scope.Provider && s.AccountKey == scope.AccountKey);
            var statement = id.HasValue
                ? await scoped.SingleOrDefaultAsync(s => s.Id == id.Value, ct) ?? throw new FinanceWorkflowException(404, "wallet_missing", "Statement not found.")
                : new ProviderWalletStatement { Id = Guid.NewGuid(), Provider = scope.Provider, AccountKey = scope.AccountKey };
            if (id.HasValue && request.ExpectedRevision != statement.Revision)
                throw Conflict("wallet_revision_conflict", "Refresh the statement before saving a correction.");

            var other = scoped.Where(s => s.Id != statement.Id);
            var referenceKey = reference.ToUpperInvariant();
            if (await other.AnyAsync(s => s.StatementReference.ToUpper() == referenceKey, ct))
                throw Conflict("wallet_duplicate", "This statement identifier already exists for this account.");
            if (await other.AnyAsync(s => s.PeriodStart <= request.PeriodEnd && s.PeriodEnd >= request.PeriodStart, ct))
                throw Conflict("wallet_overlap", "An existing statement covers some of these dates.");

            var before = id.HasValue ? Snapshot(statement) : null;
            var previousEvidence = statement.EvidenceReference;
            var previousTopUpEvidence = statement.TopUpEvidenceReference;
            var previousReference = statement.StatementReference;
            statement.StatementReference = reference;
            statement.EvidenceReference = evidence;
            statement.TopUpEvidenceReference = topUpEvidence;
            statement.PeriodStart = request.PeriodStart;
            statement.PeriodEnd = request.PeriodEnd;
            statement.OpeningUsd = request.OpeningUsd;
            statement.CashTopUpsUsd = request.CashTopUpsUsd;
            statement.CreditsUsd = request.CreditsUsd;
            statement.UsageUsd = request.UsageUsd;
            statement.OtherDebitsUsd = request.OtherDebitsUsd;
            statement.ClosingUsd = request.ClosingUsd;
            statement.UpdatedBy = actor;
            statement.UpdatedAt = DateTime.UtcNow;
            statement.Revision++;
            if (!id.HasValue) db.ProviderWalletStatements.Add(statement);
            Audit(statement, id.HasValue ? "correct_provider_wallet" : "record_provider_wallet", before, Snapshot(statement));
            if (id.HasValue)
            {
                Audit(statement, "wallet_correction_reason", null, reason);
                if (previousReference != reference) Audit(statement, "wallet_statement_ref", previousReference, reference);
                if (previousEvidence != evidence) Audit(statement, "wallet_statement_evidence", previousEvidence, evidence);
                if (previousTopUpEvidence != topUpEvidence) Audit(statement, "wallet_topup_evidence", previousTopUpEvidence, topUpEvidence);
            }
            await db.SaveChangesAsync(ct);
            var prior = await other.AsNoTracking().Where(s => s.PeriodEnd < statement.PeriodStart).OrderByDescending(s => s.PeriodEnd).FirstOrDefaultAsync(ct);
            await tx.CommitAsync(ct);
            return Project(statement, prior);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException ||
            ex.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation })
        {
            throw Conflict("wallet_revision_conflict", "Another statement changed. Refresh the list before retrying.");
        }
    }

    private void Audit(ProviderWalletStatement s, string action, string? before, string? after) =>
        db.AdminOperationAuditEvents.Add(new AdminOperationAuditEvent
        {
            Id = Guid.NewGuid(), TargetType = "provider_wallet_statement", TargetId = s.Id,
            ActorUserId = s.UpdatedBy, Action = action, Outcome = AdminOperationOutcomes.Succeeded,
            BeforeState = before, AfterState = after, CreatedAt = s.UpdatedAt,
        });

    private static string Snapshot(ProviderWalletStatement s) => FormattableString.Invariant(
        $"rev={s.Revision},from={s.PeriodStart:yyyy-MM-dd},to={s.PeriodEnd:yyyy-MM-dd},opening={s.OpeningUsd},topups={s.CashTopUpsUsd},credits={s.CreditsUsd},usage={s.UsageUsd},other={s.OtherDebitsUsd},closing={s.ClosingUsd}");

    internal static ProviderWalletStatementRow Project(ProviderWalletStatement statement, ProviderWalletStatement? prior)
    {
        var expected = statement.OpeningUsd + statement.CashTopUpsUsd + statement.CreditsUsd - statement.UsageUsd - statement.OtherDebitsUsd;
        var previous = prior is not null && statement.PeriodStart.DayNumber - prior.PeriodEnd.DayNumber == 1 ? (decimal?)prior.ClosingUsd : null;
        return new(statement, expected, statement.ClosingUsd - expected, previous, statement.OpeningUsd - previous);
    }

    private static FinanceWorkflowException Invalid(string code, string message) => new(400, code, message);
    private static FinanceWorkflowException Conflict(string code, string message) => new(409, code, message);
}
