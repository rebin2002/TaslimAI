using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.Domain;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Music;

/// <summary>
/// Revenue and cost evidence for one proposed paid Music dispatch. Implementations must provide
/// true net revenue after fees and a cumulative upper bound that includes the proposed dispatch,
/// every prior Music attempt, and every pending or unknown-outcome submission. Gross plan prices,
/// point estimates, and known costs that omit unresolved attempts are not acceptable evidence.
/// </summary>
public sealed record MusicOwnerMarginEvidence(
    bool NetRevenueAfterFeesProven,
    decimal? NetRevenueAfterFeesUsd,
    bool CumulativeMaximumProviderCostProven,
    decimal? CumulativeMaximumProviderCostUsd,
    bool IncludesAllPendingAndUnknownOutcomes);

public interface IMusicOwnerMarginEvidenceSource
{
    Task<MusicOwnerMarginEvidence?> GetDispatchEvidenceAsync(Guid generationJobId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The current billing schema has no processor-fee facts and Music attempts carry estimates/actuals,
/// not a guaranteed maximum. Until those facts exist, no paid Music run can prove either side of the
/// margin equation, so the production implementation deliberately returns no evidence.
/// </summary>
public sealed class UnavailableMusicOwnerMarginEvidenceSource : IMusicOwnerMarginEvidenceSource
{
    public Task<MusicOwnerMarginEvidence?> GetDispatchEvidenceAsync(Guid generationJobId, CancellationToken cancellationToken = default) =>
        Task.FromResult<MusicOwnerMarginEvidence?>(null);
}

public sealed record MusicOwnerMarginDecision(
    bool Allowed,
    string? RejectionCode,
    string? RejectionMessage,
    decimal? MaximumAllowedProviderCostUsd)
{
    public static MusicOwnerMarginDecision Allow(decimal maximumAllowedProviderCostUsd) =>
        new(true, null, null, maximumAllowedProviderCostUsd);

    public static MusicOwnerMarginDecision Reject(string code, string message) =>
        new(false, code, message, null);
}

public static class MusicOwnerMarginPolicy
{
    public static MusicOwnerMarginDecision Evaluate(decimal minimumMarginPercent, MusicOwnerMarginEvidence? evidence)
    {
        if (minimumMarginPercent is < 0m or > 100m)
            return MusicOwnerMarginDecision.Reject("MUSIC_MARGIN_POLICY_INVALID", "The configured Music owner margin is invalid.");

        if (evidence is null || !evidence.NetRevenueAfterFeesProven || !evidence.NetRevenueAfterFeesUsd.HasValue
            || evidence.NetRevenueAfterFeesUsd.Value < 0m)
        {
            return MusicOwnerMarginDecision.Reject(
                "MUSIC_MARGIN_REVENUE_UNPROVEN",
                "Paid Music dispatch is unavailable because net revenue after fees cannot be proven.");
        }

        if (!evidence.CumulativeMaximumProviderCostProven
            || !evidence.CumulativeMaximumProviderCostUsd.HasValue
            || evidence.CumulativeMaximumProviderCostUsd.Value < 0m
            || !evidence.IncludesAllPendingAndUnknownOutcomes)
        {
            return MusicOwnerMarginDecision.Reject(
                "MUSIC_MARGIN_MAXIMUM_UNPROVEN",
                "Paid Music dispatch is unavailable because the cumulative maximum provider cost, including pending outcomes, cannot be proven.");
        }

        decimal maximumAllowed;
        try
        {
            maximumAllowed = evidence.NetRevenueAfterFeesUsd.Value / 100m * (100m - minimumMarginPercent);
            if (evidence.CumulativeMaximumProviderCostUsd.Value > maximumAllowed)
            {
                return MusicOwnerMarginDecision.Reject(
                    "MUSIC_MINIMUM_MARGIN_NOT_MET",
                    "Paid Music dispatch would fall below the configured minimum owner margin.");
            }
        }
        catch (OverflowException)
        {
            return MusicOwnerMarginDecision.Reject(
                "MUSIC_MARGIN_MAXIMUM_UNPROVEN",
                "Paid Music dispatch is unavailable because the margin calculation could not be proven safely.");
        }

        return MusicOwnerMarginDecision.Allow(maximumAllowed);
    }
}

public static class MusicPaidProviderKeys
{
    // These are the only production Music providers currently registered by the API. Test providers
    // use separate keys and remain available to exercise the no-charge integration path.
    public static bool RequiresOwnerMargin(string? providerKey) =>
        string.Equals(providerKey?.Trim(), "mubert", StringComparison.OrdinalIgnoreCase)
        || string.Equals(providerKey?.Trim(), "stable-audio", StringComparison.OrdinalIgnoreCase);
}

public sealed record MusicOwnerMarginUpdateResult(bool Updated, decimal MinimumMarginPercent);

public interface IMusicOwnerMarginService
{
    Task<decimal> GetMinimumMarginPercentAsync(CancellationToken cancellationToken = default);

    Task<MusicOwnerMarginUpdateResult> UpdateMinimumMarginPercentAsync(
        Guid actorUserId,
        decimal minimumMarginPercent,
        decimal expectedMarginPercent,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task EnsurePaidDispatchAllowedAsync(string? providerKey, Guid generationJobId, CancellationToken cancellationToken = default);
}

public sealed class MusicOwnerMarginService(
    TaslimDbContext db,
    IMusicOwnerMarginEvidenceSource evidenceSource) : IMusicOwnerMarginService
{
    public async Task<decimal> GetMinimumMarginPercentAsync(CancellationToken cancellationToken = default)
    {
        var persisted = await db.MusicOwnerMarginSettings.AsNoTracking()
            .Where(item => item.Id == MusicOwnerMarginDefaults.SingletonId)
            .Select(item => (decimal?)item.MinimumMarginPercent)
            .SingleOrDefaultAsync(cancellationToken);
        return persisted ?? MusicOwnerMarginDefaults.MinimumMarginPercent;
    }

    public async Task<MusicOwnerMarginUpdateResult> UpdateMinimumMarginPercentAsync(
        Guid actorUserId,
        decimal minimumMarginPercent,
        decimal expectedMarginPercent,
        string? requestId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var setting = await db.MusicOwnerMarginSettings
            .SingleOrDefaultAsync(item => item.Id == MusicOwnerMarginDefaults.SingletonId, cancellationToken);

        if (setting is null)
        {
            // The migration and EnsureCreated seed this singleton. Recreate the default safely if a
            // database was externally altered; a concurrent first writer loses with a 409.
            setting = new MusicOwnerMarginSetting
            {
                Id = MusicOwnerMarginDefaults.SingletonId,
                MinimumMarginPercent = MusicOwnerMarginDefaults.MinimumMarginPercent,
            };
            db.MusicOwnerMarginSettings.Add(setting);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                var currentAfterRace = await GetMinimumMarginPercentAsync(cancellationToken);
                return new MusicOwnerMarginUpdateResult(false, currentAfterRace);
            }
        }

        var current = setting.MinimumMarginPercent;
        if (current != expectedMarginPercent)
        {
            await AddAuditAsync(actorUserId, requestId, current, minimumMarginPercent, AdminOperationOutcomes.Conflict, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new MusicOwnerMarginUpdateResult(false, current);
        }

        // Compare-and-swap at the database boundary: simultaneous PUTs cannot both overwrite the
        // same expected value, even when their request-side reads raced.
        var updated = await db.MusicOwnerMarginSettings
            .Where(item => item.Id == MusicOwnerMarginDefaults.SingletonId
                && item.MinimumMarginPercent == expectedMarginPercent)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.MinimumMarginPercent, minimumMarginPercent), cancellationToken);

        if (updated != 1)
        {
            var currentAfterRace = await db.MusicOwnerMarginSettings.AsNoTracking()
                .Where(item => item.Id == MusicOwnerMarginDefaults.SingletonId)
                .Select(item => (decimal?)item.MinimumMarginPercent)
                .SingleOrDefaultAsync(cancellationToken)
                ?? MusicOwnerMarginDefaults.MinimumMarginPercent;
            await AddAuditAsync(actorUserId, requestId, currentAfterRace, minimumMarginPercent, AdminOperationOutcomes.Conflict, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new MusicOwnerMarginUpdateResult(false, currentAfterRace);
        }

        await AddAuditAsync(actorUserId, requestId, current, minimumMarginPercent, AdminOperationOutcomes.Succeeded, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MusicOwnerMarginUpdateResult(true, minimumMarginPercent);
    }

    public async Task EnsurePaidDispatchAllowedAsync(
        string? providerKey,
        Guid generationJobId,
        CancellationToken cancellationToken = default)
    {
        if (!MusicPaidProviderKeys.RequiresOwnerMargin(providerKey)) return;

        var minimumMarginPercent = await GetMinimumMarginPercentAsync(cancellationToken);
        var evidence = await evidenceSource.GetDispatchEvidenceAsync(generationJobId, cancellationToken);
        var decision = MusicOwnerMarginPolicy.Evaluate(minimumMarginPercent, evidence);
        if (!decision.Allowed)
            throw new GenerationBudgetRejectedException(decision.RejectionCode!, decision.RejectionMessage!);
    }

    private async Task AddAuditAsync(
        Guid actorUserId,
        string? requestId,
        decimal before,
        decimal after,
        string outcome,
        CancellationToken cancellationToken)
    {
        db.AdminOperationAuditEvents.Add(new AdminOperationAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorUserId,
            Action = AdminOperationActions.UpdateMusicOwnerMargin,
            TargetType = "music_owner_margin_setting",
            Outcome = outcome,
            RequestId = string.IsNullOrWhiteSpace(requestId) ? null : requestId[..Math.Min(requestId.Length, 128)],
            BeforeState = $"minimumMarginPercent={before.ToString("G29", CultureInfo.InvariantCulture)}",
            AfterState = $"minimumMarginPercent={after.ToString("G29", CultureInfo.InvariantCulture)}",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
