using Taslim.Api.Domain;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ProviderSpendReceiptNonDispatchProofTests
{
    [Fact]
    public void Clean_not_dispatched_attempt_is_positive_proof_even_with_estimate_and_preallocated_identity()
    {
        var attempt = CleanAttempt();

        Assert.True(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt));
        Assert.False(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression.Compile()(attempt));
    }

    [Theory]
    [InlineData("execution-id")]
    [InlineData("actual-cost-known")]
    [InlineData("actual-cost")]
    [InlineData("receipt-verified")]
    [InlineData("receipt-id")]
    [InlineData("receipt-digest")]
    [InlineData("receipt-kind")]
    [InlineData("receipt-currency")]
    [InlineData("receipt-source")]
    [InlineData("receipt-verified-at")]
    public void Contradictory_dispatch_cost_or_receipt_marker_invalidates_clean_proof(string marker)
    {
        var attempt = CleanAttempt();
        switch (marker)
        {
            case "execution-id":
                attempt.ProviderExecutionId = "remote-operation-1";
                break;
            case "actual-cost-known":
                attempt.ActualProviderCostKnown = true;
                break;
            case "actual-cost":
                attempt.ActualProviderCostUsd = 0.01m;
                break;
            case "receipt-verified":
                attempt.ProviderSpendReceiptVerified = true;
                break;
            case "receipt-id":
                attempt.ProviderSpendReceiptId = "receipt-1";
                break;
            case "receipt-digest":
                attempt.ProviderSpendReceiptDigest = new string('A', 64);
                break;
            case "receipt-kind":
                attempt.ProviderSpendReceiptKind = nameof(ProviderSpendReceiptKind.FinalCost);
                break;
            case "receipt-currency":
                attempt.ProviderSpendReceiptCurrency = UsageCurrencies.Usd;
                break;
            case "receipt-source":
                attempt.ProviderSpendReceiptSource = nameof(ProviderSpendReceiptSource.AuthenticatedProviderResponse);
                break;
            case "receipt-verified-at":
                attempt.ProviderSpendReceiptVerifiedAt = DateTime.UtcNow;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(marker), marker, null);
        }

        Assert.False(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt));
        Assert.True(ProviderSpendReceiptValidation.NotDurableCleanNonDispatchExpression.Compile()(attempt));
    }

    [Fact]
    public void Movie_not_submitted_label_alone_does_not_prove_non_dispatch()
    {
        var attempt = CleanAttempt();
        attempt.Status = GenerationProviderAttemptStatus.Started;
        attempt.ResultClassification = "MovieNotSubmitted";

        Assert.False(ProviderSpendReceiptValidation.HasDurableCleanNonDispatchProof(attempt));
    }

    private static GenerationProviderAttempt CleanAttempt() => new()
    {
        Id = Guid.NewGuid(),
        GenerationJobId = Guid.NewGuid(),
        JobConcurrencyToken = Guid.NewGuid(),
        IdempotencyKey = "synthetic-attempt-idempotency",
        FinalizationKey = "synthetic-attempt-finalization",
        Capability = GenerationJobTypes.DocumentGenerate,
        AttemptNumber = 1,
        Provider = "synthetic",
        Model = "synthetic-model",
        ProviderAccountKey = "synthetic-account",
        Status = GenerationProviderAttemptStatus.NotDispatched,
        ResultClassification = GenerationProviderAttemptStatus.NotDispatched.ToString(),
        EstimatedProviderCostUsd = 0.25m,
        EstimatedProviderCostKnown = true,
    };
}
