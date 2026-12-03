using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Research;
using Taslim.Api.Generation;
using Taslim.Api.Usage;

namespace Taslim.Api.Tests;

internal sealed class SyntheticResearchAttemptHandler(ResearchGenerationJobHandler handler) : IGenerationJobHandler
{
    public const string AttemptProviderKey = "synthetic-research-multistage";

    public bool CanHandle(string jobType) => handler.CanHandle(jobType);

    public string? ProviderKeyForAttempt(GenerationJob job) => AttemptProviderKey;

    public Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken) =>
        handler.ExecuteAsync(job, progress, cancellationToken);
}

internal sealed class SyntheticResearchAccountScopeResolver : IProviderAccountScopeResolver
{
    public string? ResolveAccountScopeKey(string providerKey, Guid workspaceId) =>
        string.Equals(providerKey, SyntheticResearchAttemptHandler.AttemptProviderKey, StringComparison.Ordinal)
            ? $"synthetic-research-account:{workspaceId:N}"
            : null;
}

/// <summary>
/// Provider-free test verifier. It simulates a matching authenticated aggregate response only when
/// both controlled stage fakes produced the exact complete USD total; raw adapter metadata alone
/// remains untrusted in production and is never sufficient without a verifier-issued receipt.
/// </summary>
internal sealed class SyntheticResearchSpendReceiptVerifier : IProviderSpendReceiptVerifier
{
    private const decimal ExpectedTotalUsd = 0.10m;

    public bool CanVerify(string providerKey) =>
        string.Equals(providerKey, SyntheticResearchAttemptHandler.AttemptProviderKey, StringComparison.Ordinal);

    public Task<VerifiedProviderSpendReceipt?> VerifyAsync(
        ProviderSpendReceiptVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var usage = request.AdapterUsage;
        if (!CanVerify(request.ProviderKey)
            || string.IsNullOrWhiteSpace(request.ProviderAccountKey)
            || usage is null
            || usage.ActualCost != ExpectedTotalUsd
            || usage.Currency != UsageCurrencies.Usd
            || usage.CostBasis != UsageCostBasis.Actual
            || usage.ProviderReport is not { } providerReport
            || providerReport.Amount != ExpectedTotalUsd
            || providerReport.Currency != UsageCurrencies.Usd
            || usage.VerifiedWebResearchCost is not { } stageCost
            || stageCost.JobId != request.GenerationJobId
            || stageCost.ClaimToken != request.JobConcurrencyToken
            || stageCost.AmountUsd != ExpectedTotalUsd
            || !HasExactCompleteStageEvidence(usage.SafeMetadataJson))
            return Task.FromResult<VerifiedProviderSpendReceipt?>(null);

        var digestInput = $"synthetic-research-proof|{request.GenerationJobId:N}|{request.ProviderAttemptId:N}|{request.JobConcurrencyToken:N}|{request.ProviderKey}|{request.ProviderAccountKey}|{ExpectedTotalUsd.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestInput)));
        return Task.FromResult<VerifiedProviderSpendReceipt?>(new VerifiedProviderSpendReceipt(
            request.GenerationJobId,
            request.ProviderAttemptId,
            request.JobConcurrencyToken,
            request.ProviderKey,
            request.ProviderAccountKey,
            request.ProviderExecutionId,
            $"synthetic-research-receipt:{request.ProviderAttemptId:N}",
            UsageCurrencies.Usd,
            ProviderSpendReceiptKind.FinalCost,
            ExpectedTotalUsd,
            digest,
            ProviderSpendReceiptSource.AuthenticatedProviderResponse));
    }

    private static bool HasExactCompleteStageEvidence(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var stages = document.RootElement.GetProperty("stageCostEvidence");
            var search = stages.GetProperty("search");
            var report = stages.GetProperty("report");
            var total = stages.GetProperty("total");
            return total.GetProperty("status").GetString() == "complete"
                && total.GetProperty("amountUsd").GetDecimal() == ExpectedTotalUsd
                && search.GetProperty("status").GetString() == "actual"
                && search.GetProperty("reportedAmount").GetDecimal() == 0.04m
                && search.GetProperty("reportedCurrency").GetString() == UsageCurrencies.Usd
                && report.GetProperty("status").GetString() == "actual"
                && report.GetProperty("reportedAmount").GetDecimal() == 0.06m
                && report.GetProperty("reportedCurrency").GetString() == UsageCurrencies.Usd;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
