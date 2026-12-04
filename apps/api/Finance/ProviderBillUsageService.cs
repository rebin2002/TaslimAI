using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Finance;

public sealed record ProviderBillScope(string Provider, string AccountKey);

public sealed record ProviderBillUsageSummary(decimal ConfirmedUsd, decimal EstimatedUsd, decimal ReportedUsd,
    int ConfirmedCount, int EstimatedCount, int UnresolvedCount, int UnscopedAttemptCount, int UnscopedLedgerCount,
    decimal UnallocatedRecordedUsd, string EvidenceVersion);

public sealed record ProviderBillUsageLine(Guid AttemptId, Guid JobId, DateTime StartedAt, string Feature,
    string? Model, Guid WorkspaceId, Guid UserId, string EvidenceKind, decimal? AmountUsd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkspaceName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserDisplayName = null);

public sealed record ProviderBillUsagePage(IReadOnlyList<ProviderBillUsageLine> Items, int TotalCount);

public sealed record ProviderBillDayModelTotal(DateOnly Day, string? Model, decimal ConfirmedUsd, int ConfirmedCount,
    decimal ReportedUsd, decimal EstimatedUsd, int UnresolvedCount);

public sealed record ProviderBillUsageBreakdownPage(IReadOnlyList<ProviderBillDayModelTotal> Items, int TotalCount);

public sealed record ProviderBillLineComparison(DateOnly Day, string Model, decimal InvoicedUsd, decimal? ConfirmedUsd,
    decimal? VarianceUsd, int ConfirmedCount, int UnresolvedCount);

public sealed class ProviderBillUsageService(TaslimDbContext db, IOptions<ProviderAccountScopeOptions> configuration,
    IProviderAccountScopeResolver resolver)
{
    public async Task<IReadOnlyList<ProviderBillScope>> ListScopesAsync(CancellationToken ct)
    {
        var choices = new HashSet<ProviderBillScope>();
        foreach (var name in configuration.Value.AccountScopes.Keys)
        {
            var provider = name.Trim().ToLowerInvariant();
            var key = resolver.ResolveAccountScopeKey(provider, Guid.Empty);
            if (IsDigestScope(provider, key)) choices.Add(new(provider, key!));
        }
        var historic = await db.GenerationProviderAttempts.AsNoTracking().Where(a => a.ProviderAccountKey != null)
            .Select(a => new { a.Provider, AccountKey = a.ProviderAccountKey! })
            .Union(db.ProviderBills.Select(b => new { b.Provider, b.AccountKey }))
            .Union(db.ProviderWalletStatements.Select(w => new { w.Provider, w.AccountKey }))
            .ToListAsync(ct);
        foreach (var row in historic)
        {
            var provider = row.Provider.Trim().ToLowerInvariant();
            if (IsDigestScope(provider, row.AccountKey)) choices.Add(new(provider, row.AccountKey));
        }
        return choices.OrderBy(s => s.Provider, StringComparer.Ordinal).ThenBy(s => s.AccountKey, StringComparer.Ordinal).ToArray();
    }

    public async Task<ProviderBillUsageSummary> GetAsync(string provider, string accountKey, DateOnly periodStart,
        DateOnly periodEnd, CancellationToken ct)
    {
        var (start, end) = Window(provider, accountKey, periodStart, periodEnd);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { provider, accountKey, periodStart, periodEnd }));
        var totals = new CostTotals();
        decimal unallocated = 0;
        int unscopedAttempts = 0, unscopedLedger = 0;
        // Stream the invoice period at full decimal precision, including on SQLite where
        // SQL SUM over decimals requires a floating-point conversion.
        var attempts = Evidence(Attempts(provider, start, end).OrderBy(a => a.Id), accountKey);
        await foreach (var row in attempts.AsAsyncEnumerable().WithCancellation(ct))
        {
            var attempt = row.Attempt;
            if (attempt.ProviderAccountKey != accountKey)
            {
                if (IsDigestScope(provider, attempt.ProviderAccountKey)
                    || ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt)) continue;
                unscopedAttempts++;
                var dollars = attempt.Currency == UsageCurrencies.Usd && attempt.ActualProviderCostKnown
                    && attempt.ActualProviderCostUsd >= 0 ? attempt.ActualProviderCostUsd : null;
                unallocated += dollars ?? 0;
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { unscopedAttempt = attempt.Id, dollars }));
                continue;
            }
            var line = Classify(row);
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { line, attempt.ProviderSpendReceiptId, attempt.ProviderSpendReceiptDigest }));
            totals.Add(line);
        }

        // Usage transactions have no billing-account identity. Job-level costs can roll
        // up multiple attempts or providers. Exclude the entire rollup when a job has
        // attempts, including attempts just outside this invoice period.
        var standalone = db.UsageTransactions.AsNoTracking().Where(t => t.Provider.ToLower() == provider
                && t.CreatedAt >= start && t.CreatedAt < end
                && (t.GenerationJobId == null || !db.GenerationProviderAttempts.Any(a => a.GenerationJobId == t.GenerationJobId)))
            .OrderBy(t => t.Id).Select(t => new { t.Id, t.Currency, t.ProviderCostKnown, t.CostBasis, t.ProviderCostUsd });
        await foreach (var row in standalone.AsAsyncEnumerable().WithCancellation(ct))
        {
            unscopedLedger++;
            var dollars = row.Currency == UsageCurrencies.Usd && row.ProviderCostKnown && row.CostBasis == UsageCostBasis.Actual
                && row.ProviderCostUsd >= 0 ? (decimal?)row.ProviderCostUsd : null;
            unallocated += dollars ?? 0;
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { unscopedTransaction = row.Id, dollars }));
        }
        return new(totals.ConfirmedUsd, totals.EstimatedUsd, totals.ReportedUsd, totals.ConfirmedCount, totals.EstimatedCount,
            totals.UnresolvedCount, unscopedAttempts, unscopedLedger, unallocated, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public async Task<ProviderBillUsagePage> ListEvidenceAsync(string provider, string accountKey, DateOnly periodStart,
        DateOnly periodEnd, int page, int pageSize, CancellationToken ct)
    {
        var (start, end) = Window(provider, accountKey, periodStart, periodEnd);
        var offset = Offset(page, pageSize);
        var scoped = Attempts(provider, start, end).Where(a => a.ProviderAccountKey == accountKey);
        var count = await scoped.CountAsync(ct);
        var rows = await Evidence(scoped.OrderByDescending(a => a.StartedAt).ThenByDescending(a => a.Id)
            .Skip(offset).Take(pageSize), accountKey, includeNames: true).ToListAsync(ct);
        return new(rows.Select(Classify).ToArray(), count);
    }

    public async Task<ProviderBillUsageBreakdownPage> ListBreakdownAsync(string provider, string accountKey,
        DateOnly periodStart, DateOnly periodEnd, int page, int pageSize, CancellationToken ct)
    {
        var (start, end) = Window(provider, accountKey, periodStart, periodEnd);
        var offset = Offset(page, pageSize);
        var scoped = Attempts(provider, start, end).Where(a => a.ProviderAccountKey == accountKey);
        var groups = await GroupCostsAsync(scoped, accountKey, ct);
        var items = groups.OrderByDescending(g => g.Key.Day).ThenBy(g => g.Key.Model, StringComparer.Ordinal)
            .Skip(offset).Take(pageSize).Select(g => new ProviderBillDayModelTotal(g.Key.Day, g.Key.Model, g.Value.ConfirmedUsd,
                g.Value.ConfirmedCount, g.Value.ReportedUsd, g.Value.EstimatedUsd, g.Value.UnresolvedCount)).ToArray();
        return new(items, groups.Count);
    }

    public async Task<IReadOnlyList<ProviderBillLineComparison>> GetInvoiceLineComparisonsAsync(string provider, string accountKey,
        DateOnly periodStart, DateOnly periodEnd, IReadOnlyList<ProviderBillInvoiceLine> invoiceLines, CancellationToken ct)
    {
        var (start, end) = Window(provider, accountKey, periodStart, periodEnd);
        if (invoiceLines.Count == 0) return [];
        var models = invoiceLines.Select(line => line.Model).Distinct(StringComparer.Ordinal).ToArray();
        var scoped = Attempts(provider, start, end).Where(a => a.ProviderAccountKey == accountKey && models.Contains(a.Model!));
        var groups = await GroupCostsAsync(scoped, accountKey, ct);
        return invoiceLines.Select(line =>
        {
            groups.TryGetValue((line.Day, line.Model), out var costs);
            int confirmedCount = costs?.ConfirmedCount ?? 0, unresolvedCount = costs?.UnresolvedCount ?? 0;
            decimal? confirmed = confirmedCount > 0 ? costs!.ConfirmedUsd : null;
            decimal? variance = unresolvedCount == 0 ? line.AmountUsd - confirmed : null;
            return new ProviderBillLineComparison(line.Day, line.Model, line.AmountUsd, confirmed, variance, confirmedCount, unresolvedCount);
        }).ToArray();
    }

    private async Task<Dictionary<(DateOnly Day, string? Model), CostTotals>> GroupCostsAsync(
        IQueryable<GenerationProviderAttempt> scoped, string accountKey, CancellationToken ct)
    {
        var groups = new Dictionary<(DateOnly Day, string? Model), CostTotals>();
        await foreach (var row in Evidence(scoped, accountKey).AsAsyncEnumerable().WithCancellation(ct))
        {
            var line = Classify(row);
            if (line.EvidenceKind == "NotDispatched") continue;
            var key = (DateOnly.FromDateTime(line.StartedAt), line.Model);
            if (!groups.TryGetValue(key, out var totals)) groups[key] = totals = new();
            totals.Add(line);
        }
        return groups;
    }

    private static int Offset(int page, int pageSize)
    {
        if (page < 1 || pageSize is < 1 or > 100 || (long)(page - 1) * pageSize > int.MaxValue)
            throw new FinanceWorkflowException(400, "invalid_page", "Choose a valid evidence page.");
        return (page - 1) * pageSize;
    }

    private sealed class CostTotals
    {
        public decimal ConfirmedUsd, EstimatedUsd, ReportedUsd;
        public int ConfirmedCount, EstimatedCount, UnresolvedCount;

        public void Add(ProviderBillUsageLine line)
        {
            if (line.EvidenceKind == "Verified")
            {
                ConfirmedUsd += line.AmountUsd!.Value;
                ConfirmedCount++;
                return;
            }
            if (line.EvidenceKind == "NotDispatched") return;
            UnresolvedCount++;
            if (line.EvidenceKind == "Estimated")
            {
                EstimatedUsd += line.AmountUsd!.Value;
                EstimatedCount++;
            }
            else if (line.EvidenceKind == "Reported") ReportedUsd += line.AmountUsd!.Value;
        }
    }

    private IQueryable<GenerationProviderAttempt> Attempts(string provider, DateTime start, DateTime end) =>
        db.GenerationProviderAttempts.AsNoTracking().Where(a => a.Provider.ToLower() == provider && a.StartedAt >= start && a.StartedAt < end);

    private sealed record EvidenceRow(GenerationProviderAttempt Attempt, string JobType, Guid WorkspaceId,
        Guid UserId, bool DuplicateReceipt, string? WorkspaceName, string? UserDisplayName);

    private IQueryable<EvidenceRow> Evidence(IQueryable<GenerationProviderAttempt> query, string accountKey, bool includeNames = false)
    {
        // Check all periods for this billing account once, including duplicate IDs under
        // historical provider-name casing. A repeated receipt cannot identify either attempt.
        var duplicateReceipts = db.GenerationProviderAttempts.Where(a => a.ProviderAccountKey == accountKey && a.ProviderSpendReceiptId != null)
            .GroupBy(a => a.ProviderSpendReceiptId).Where(group => group.Count() > 1).Select(group => group.Key);
        return query.Select(a => new EvidenceRow(new GenerationProviderAttempt
        {
            Id = a.Id, GenerationJobId = a.GenerationJobId, JobConcurrencyToken = a.JobConcurrencyToken,
            StartedAt = a.StartedAt, Status = a.Status, Model = a.Model, Provider = a.Provider, ProviderAccountKey = a.ProviderAccountKey,
            ProviderExecutionId = a.ProviderExecutionId, Currency = a.Currency, ActualProviderCostKnown = a.ActualProviderCostKnown,
            ActualProviderCostUsd = a.ActualProviderCostUsd, EstimatedProviderCostKnown = a.EstimatedProviderCostKnown,
            EstimatedProviderCostUsd = a.EstimatedProviderCostUsd, ProviderSpendReceiptVerified = a.ProviderSpendReceiptVerified,
            ProviderSpendReceiptId = a.ProviderSpendReceiptId, ProviderSpendReceiptDigest = a.ProviderSpendReceiptDigest,
            ProviderSpendReceiptCurrency = a.ProviderSpendReceiptCurrency, ProviderSpendReceiptKind = a.ProviderSpendReceiptKind,
            ProviderSpendReceiptSource = a.ProviderSpendReceiptSource, ProviderSpendReceiptVerifiedAt = a.ProviderSpendReceiptVerifiedAt,
        }, a.GenerationJob.JobType, a.GenerationJob.WorkspaceId, a.GenerationJob.CreatedByUserId,
        a.ProviderSpendReceiptVerified && a.ProviderSpendReceiptId != null && duplicateReceipts.Contains(a.ProviderSpendReceiptId),
        includeNames ? a.GenerationJob.Workspace.Name : null, includeNames ? a.GenerationJob.CreatedByUser.DisplayName : null));
    }

    private static ProviderBillUsageLine Classify(EvidenceRow row)
    {
        var a = row.Attempt;
        string kind;
        decimal? amount = null;
        if (ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(a)) kind = "NotDispatched";
        else if (a.Currency != UsageCurrencies.Usd) kind = "NonUsd";
        else if (row.DuplicateReceipt) kind = "DuplicateReceipt";
        else if (ProviderSpendReceiptValidation.TryGetPersistedReceipt(a) is { } receipt)
        {
            kind = "Verified";
            amount = receipt.FinalCostUsd;
        }
        else if (a.ActualProviderCostKnown && a.ActualProviderCostUsd >= 0)
        {
            kind = "Reported";
            amount = a.ActualProviderCostUsd;
        }
        else if (a.EstimatedProviderCostKnown && a.EstimatedProviderCostUsd >= 0)
        {
            kind = "Estimated";
            amount = a.EstimatedProviderCostUsd;
        }
        else kind = "Unknown";
        return new(a.Id, a.GenerationJobId, DateTime.SpecifyKind(a.StartedAt, DateTimeKind.Utc),
            GenerationJobUsageFeatureMapper.ForJobType(row.JobType).ToString(), a.Model, row.WorkspaceId, row.UserId,
            kind, amount, row.WorkspaceName, row.UserDisplayName);
    }

    private static (DateTime Start, DateTime End) Window(string provider, string accountKey, DateOnly start, DateOnly end)
    {
        if (!IsDigestScope(provider, accountKey))
            throw new FinanceWorkflowException(400, "invalid_provider_scope", "Choose a provider billing account.");
        ProviderBillInputs.Period(start, end);
        return (start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), end.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    }

    private static bool IsDigestScope(string provider, string? key) =>
        !string.IsNullOrEmpty(provider) && provider.Length <= 80 && provider == provider.Trim().ToLowerInvariant()
        && !provider.Any(char.IsControl) && key is not null && key.Length == provider.Length + 65
        && key.StartsWith(provider + ":", StringComparison.Ordinal)
        && key.AsSpan(provider.Length + 1).IndexOfAnyExcept("0123456789ABCDEF") < 0;
}
