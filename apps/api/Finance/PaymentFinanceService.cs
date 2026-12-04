using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Persistence;

namespace Taslim.Api.Finance;

public sealed record FinanceDraftRequest(decimal IqdPerUsd, string RateSource);
public sealed record FinancePayoutRequest(string PayoutReference, DateOnly PayoutDate, decimal NetIqd, decimal FeeIqd);
public sealed record FinancePaymentPage(IReadOnlyList<FinancePaymentRow> Payments, int TotalCount);
public sealed record FinancePaymentRow(Guid PaymentId, string PaymentReference, DateTime VerifiedAt, decimal GrossIqd,
    decimal? IqdPerUsd, string? RateSource, decimal? GrossUsd, string? DraftName, string? PayoutReference,
    DateOnly? PayoutDate, decimal? NetIqd, decimal? FeeIqd, string? DraftUrl);

public sealed class FinanceWorkflowException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class PaymentFinanceService(TaslimDbContext db, ErpNextDraftClient erp)
{
    public async Task<FinancePaymentPage> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > 100 || (long)(page - 1) * pageSize > int.MaxValue)
            throw Invalid("invalid_page", "Choose a positive page and a page size between 1 and 100.");

        var total = await db.FinancePayments.CountAsync(ct);
        var payments = await db.FinancePayments.AsNoTracking()
            .OrderByDescending(row => row.VerifiedAt).ThenByDescending(row => row.PaymentId)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(payments.Select(ToRow).ToList(), total);
    }

    public async Task<FinancePaymentRow> CreateDraftAsync(Guid paymentId, FinanceDraftRequest request, Guid actorId, CancellationToken ct)
    {
        var payment = await LoadAsync(paymentId, ct);
        var source = Reference(request.RateSource, "invalid_rate_source", "Enter the source of the exchange rate.");
        var rate = request.IqdPerUsd;
        if (rate <= 0 || rate >= 1_000_000_000_000m || decimal.Round(rate, 6) != rate)
            throw Invalid("invalid_rate", "Enter IQD per USD as a positive rate with up to six decimal places.");
        var grossUsd = decimal.Round(payment.GrossIqd / rate, 2, MidpointRounding.AwayFromZero);
        if (grossUsd <= 0 || grossUsd >= 10_000_000_000_000_000m)
            throw Invalid("invalid_usd_amount", "The USD amount must round to a positive amount in the accounting ledger.");

        // Persist the accountant's exact inputs before the ERP call. If its response is lost,
        // a retry can recover the same external document without changing the original valuation.
        if (payment.IqdPerUsd is null)
        {
            erp.ValidateConfiguration();
            var requestedAt = DateTime.UtcNow;
            await db.FinancePayments.Where(row => row.PaymentId == paymentId && row.IqdPerUsd == null)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IqdPerUsd, rate)
                    .SetProperty(row => row.GrossUsd, grossUsd).SetProperty(row => row.RateSource, source)
                    .SetProperty(row => row.DraftRequestedBy, actorId).SetProperty(row => row.DraftRequestedAt, requestedAt), ct);
            payment = await LoadAsync(paymentId, ct);
        }
        if (payment.IqdPerUsd != rate || payment.RateSource != source || payment.GrossUsd != grossUsd)
            throw Conflict("draft_terms_conflict", "This payment already has a draft request with different exchange-rate evidence.");

        if (payment.DraftName is null)
        {
            var draftName = await erp.EnsureDraftAsync(new ErpNextPaymentDraft(paymentId.ToString("N"),
                DateOnly.FromDateTime(payment.VerifiedAt), payment.GrossIqd, rate, grossUsd, payment.PaymentReference, source), ct);
            var linkedAt = DateTime.UtcNow;
            await db.FinancePayments.Where(row => row.PaymentId == paymentId && row.DraftName == null)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DraftName, draftName)
                    .SetProperty(row => row.DraftLinkedAt, linkedAt), ct);
            payment = await LoadAsync(paymentId, ct);
            if (payment.DraftName != draftName)
                throw Conflict("draft_identity_conflict", "The linked accounting document differs from the returned document.");
        }
        return ToRow(payment);
    }

    public async Task<FinancePaymentRow> MatchPayoutAsync(Guid paymentId, FinancePayoutRequest request, Guid actorId, CancellationToken ct)
    {
        var payment = await LoadAsync(paymentId, ct);
        var reference = Reference(request.PayoutReference, "invalid_payout_reference", "Enter the unique settlement line reference.");
        if (request.PayoutDate < DateOnly.FromDateTime(payment.VerifiedAt) || request.PayoutDate > DateOnly.FromDateTime(DateTime.UtcNow))
            throw Invalid("invalid_payout_date", "The settlement date must be on or after collection and no later than today (UTC).");
        if (request.NetIqd < 0 || request.FeeIqd < 0 || decimal.Truncate(request.NetIqd) != request.NetIqd
            || decimal.Truncate(request.FeeIqd) != request.FeeIqd || payment.GrossIqd - request.FeeIqd != request.NetIqd)
            throw Invalid("payout_amount_mismatch", "Net payout and fee must be nonnegative whole IQD amounts that add up to the verified payment.");

        if (payment.PayoutReference is null)
        {
            var matchedAt = DateTime.UtcNow;
            try
            {
                await db.FinancePayments.Where(row => row.PaymentId == paymentId && row.PayoutReference == null)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.PayoutReference, reference)
                        .SetProperty(row => row.PayoutDate, request.PayoutDate).SetProperty(row => row.NetIqd, request.NetIqd)
                        .SetProperty(row => row.FeeIqd, request.FeeIqd).SetProperty(row => row.PayoutMatchedBy, actorId)
                        .SetProperty(row => row.PayoutMatchedAt, matchedAt), ct);
            }
            catch (DbException)
            {
                if (await db.FinancePayments.AnyAsync(row => row.PaymentId != paymentId && row.PayoutReference == reference, ct))
                    throw Conflict("payout_reference_used", "This settlement line is already matched to another payment.");
                throw;
            }
            payment = await LoadAsync(paymentId, ct);
        }
        if (payment.PayoutReference != reference || payment.PayoutDate != request.PayoutDate || payment.FeeIqd != request.FeeIqd || payment.NetIqd != request.NetIqd)
            throw Conflict("payout_match_conflict", "This payment already has a different settlement match.");
        return ToRow(payment);
    }

    private async Task<FinancePayment> LoadAsync(Guid id, CancellationToken ct) =>
        await db.FinancePayments.AsNoTracking().SingleOrDefaultAsync(row => row.PaymentId == id, ct)
        ?? throw new FinanceWorkflowException(404, "payment_not_found", "The verified payment could not be found.");

    private FinancePaymentRow ToRow(FinancePayment row) => new(row.PaymentId, row.PaymentReference, row.VerifiedAt,
        row.GrossIqd, row.IqdPerUsd, row.RateSource, row.GrossUsd, row.DraftName, row.PayoutReference, row.PayoutDate,
        row.NetIqd, row.FeeIqd, erp.GetDraftUrl(row.DraftName));

    private static string Reference(string? value, string code, string message)
    {
        var reference = value?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > 160 || reference.Any(char.IsControl))
            throw Invalid(code, message);
        return reference;
    }

    private static FinanceWorkflowException Invalid(string code, string message) => new(400, code, message);
    private static FinanceWorkflowException Conflict(string code, string message) => new(409, code, message);
}
