namespace Taslim.Api.Resilience;

/// <summary>
/// Default provider-attempt cost decision. This is a stateless final check over the
/// estimate and cumulative exposure already supplied by the durable resilience store;
/// it never treats a missing/zero estimate or corrupt accounting value as free.
/// </summary>
public sealed class ConfiguredProviderCostGuard : IProviderCostGuard
{
    public Task<ProviderCostGuardDecision> CanAttemptAsync(
        ProviderCostGuardContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.AttemptNumber < 1
            || string.IsNullOrWhiteSpace(context.Capability)
            || string.IsNullOrWhiteSpace(context.ProviderKey)
            || context.MaxEstimatedCostUsd <= 0m
            || context.CumulativeEstimatedCostUsd < 0m)
        {
            return Task.FromResult(new ProviderCostGuardDecision(false, "COST_ACCOUNTING_INVALID"));
        }

        if (context.EstimatedCostUsd is not { } estimate || estimate <= 0m)
            return Task.FromResult(new ProviderCostGuardDecision(false, "COST_ESTIMATE_REQUIRED"));
        if (estimate < 0m)
            return Task.FromResult(new ProviderCostGuardDecision(false, "COST_ACCOUNTING_INVALID"));

        // Avoid addition overflow when persisted exposure is corrupt or unexpectedly large.
        if (context.CumulativeEstimatedCostUsd > context.MaxEstimatedCostUsd
            || estimate > context.MaxEstimatedCostUsd - context.CumulativeEstimatedCostUsd)
        {
            return Task.FromResult(new ProviderCostGuardDecision(false, "COST_LIMIT_EXCEEDED"));
        }

        return Task.FromResult(new ProviderCostGuardDecision(true));
    }
}
