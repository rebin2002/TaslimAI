using System.Data;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Ai;
using Taslim.Api.Domain;
using Taslim.Api.Infrastructure;
using Taslim.Api.Research;
using Taslim.Api.Usage;

namespace Taslim.Api.AcademicIntegration;

public sealed partial class AcademicProjectsController
{
    [HttpPost("api/academic-projects/{projectId:guid}/manuscript/chapters/{chapterId}/suggest")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.ExpensiveAi)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SuggestManuscriptPassage(Guid projectId, string chapterId, AcademicChapterSuggestionRequest request,
        [FromServices] AcademicChapterSuggestionService generator, CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await LoadManuscriptAsync(projectId, cancellationToken);
        if (failure is not null) return failure;
        if (CheckRevision(snapshot!, request.ExpectedRevision) is { } conflict) return conflict;
        if (request.RequestId == Guid.Empty) return ApiResults.Validation(this, "A request ID is required for chapter drafting.");
        var manuscript = AcademicManuscripts.Read(snapshot!);
        var chapter = manuscript.Chapters.FirstOrDefault(ch => ch.Id == chapterId);
        if (chapter is null) return ApiResults.Error(this, 404, "ACADEMIC_CHAPTER_NOT_FOUND", "Chapter not found.");
        try
        {
            return Ok(await generator.SuggestAsync(snapshot!, manuscript, chapter, request, GetUserId(), cancellationToken));
        }
        catch (AcademicDraftProblem problem)
        {
            return ApiResults.Error(this, problem.Status, problem.Code, problem.Message);
        }
        catch (AiProviderUnavailableException)
        {
            return ApiResults.Error(this, 503, "ACADEMIC_DRAFT_UNAVAILABLE", "Assisted drafting is currently unavailable.");
        }
    }
}

public sealed class AcademicChapterSuggestionService(EfAcademicWorkflowStateStore store, AcademicProjectsService projects,
    DbContext db, IAiModelRouter router, AiModelCatalog catalog, IChatCompletionService completion,
    IUsageLedgerService ledger, IUsageCostControl usageLimits, IGenerationCostGuardrailService generationLimits,
    IOptions<ResearchGenerationOptions> research, IOptions<GenerationBudgetOptions> generalBudget, IConfiguration configuration)
{
    private const string Undispatched = "ACADEMIC_DRAFT_NOT_DISPATCHED";

    internal async Task<AcademicChapterSuggestion> SuggestAsync(AcademicWorkflowSnapshot state, AcademicManuscriptDto manuscript,
        AcademicManuscriptChapterDto chapter, AcademicChapterSuggestionRequest input, Guid user, CancellationToken cancellationToken)
    {
        var drafting = new AcademicChapterDrafting(state, manuscript, chapter, input, research.Value.ReportTier);
        if (!research.Value.Enabled || !configuration.GetValue<bool>(AcademicWorkflowOptions.PlanEnabledKey))
            throw new AiProviderUnavailableException();
        var selection = router.Select(drafting.Prompt);
        var model = catalog.Find(selection.ModelKey);
        if (selection.IsTestProvider || model?.InputPricePerMillion is null or < 0m || model.OutputPricePerMillion is null or < 0m)
            throw new AiProviderUnavailableException();
        // UTF-8 bytes upper-bound byte-pair token counts. Include the structured schema and envelope.
        var inputLimit = Encoding.UTF8.GetByteCount(drafting.Prompt.SystemInstruction + drafting.Prompt.Messages[0].Content +
            drafting.Prompt.StructuredOutput!.Schema.GetRawText()) + 512;
        var maximumCost = decimal.Ceiling((inputLimit * model.InputPricePerMillion.Value +
            AcademicChapterDrafting.OutputTokens * model.OutputPricePerMillion.Value) * 100m) / 100_000_000m;
        var estimate = new GenerationCostEstimate(true, maximumCost, UsageCurrencies.Usd, model.PricingVersion,
            model.PricingEffectiveDateUtc, model.PricingSource, []);
        var reservation = new AcademicStageEstimate { EstimatedCostUsd = maximumCost, EstimatedProviderCalls = 1 };
        var key = $"acdraft:{state.ProjectId:N}:{input.RequestId:N}";
        await ReconcilePriorReceiptsAsync(state, user, cancellationToken);
        if (state.Budget.Any(entry => entry.AttemptKey == key))
            throw new AcademicDraftProblem(409, "ACADEMIC_DRAFT_ALREADY_REQUESTED", "This passage request was already submitted.");
        if (!AcademicBudgetLedger.TryPreflight(state, AcademicStage.DraftChapter, reservation, out var code, out var detail))
            throw new AcademicDraftProblem(429, code, detail);

        if (generalBudget.Value.Enabled && generalBudget.Value.ProjectEstimatedCostCeilingUsd is { } cap &&
            AcademicBudgetLedger.ChargedUsd(state) + maximumCost > cap)
            throw new AcademicDraftProblem(429, "PROJECT_COST_CAP_EXCEEDED", "The project has reached the configured generation cost cap.");

        AcademicBudgetLedger.Reserve(state, key, AcademicStage.DraftChapter, 1, reservation);
        if (!await CommitAsync(state, user, cancellationToken))
            throw new AcademicDraftProblem(409, "ACADEMIC_MANUSCRIPT_CONFLICT", "The project changed. Reload the saved version before requesting a passage.");
        var reservedRevision = state.Revision;
        UsageTransaction? transaction = null;
        AiUsageMetadata? receipt = null;
        var dispatched = false;
        try
        {
            // Serialize admission and its pending receipt. Concurrent passage requests must see each other's workspace exposure.
            await using (var admission = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
            {
                // Serialize dispatch with plan deletion. Deletion checks pending receipts while
                // holding this row, so it can never finish between this check and receipt creation.
                var active = await db.Set<AcademicWorkflowProjectEntity>().Where(p => p.ProjectId == state.ProjectId && p.WorkspaceId == state.WorkspaceId)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, p => p.Revision), cancellationToken);
                if (active == 0)
                    throw new AcademicDraftProblem(404, "PROJECT_NOT_FOUND", "Project not found.");
                var usageLimit = await usageLimits.CheckPreflightAsync(state.WorkspaceId, UsageFeature.Research, maximumCost, cancellationToken);
                if (!usageLimit.Allowed) throw new AcademicDraftProblem(429, usageLimit.RejectionCode ?? "ACADEMIC_DRAFT_BUDGET",
                    usageLimit.RejectionMessage ?? "The workspace has reached its writing budget.");
                var limits = await generationLimits.EvaluateAsync(user, state.WorkspaceId, null, estimate, cancellationToken: cancellationToken);
                if (!limits.CanProceed) throw new AcademicDraftProblem(429, limits.RejectionCode ?? "ACADEMIC_DRAFT_COST_REVIEW",
                    limits.RejectionMessage ?? "This passage exceeds the workspace's automatic generation allowance.");
                var pending = await ledger.GetOrCreatePendingAsync(state.WorkspaceId, user, null, null, key, UsageFeature.Research,
                    cancellationToken, estimatedProviderCostUsd: maximumCost, costEstimateJson: estimate.ToJson());
                if (pending.Status != UsageTransactionStatus.Pending)
                    throw new AcademicDraftProblem(409, "ACADEMIC_DRAFT_ALREADY_REQUESTED", "This passage request was already submitted.");
                await admission.CommitAsync(cancellationToken);
                transaction = pending;
            }
            dispatched = true;
            var response = await completion.CompleteAsync(drafting.Prompt, cancellationToken);
            receipt = response.Usage;
            var preview = drafting.Validate(response.Content, reservedRevision);
            await ledger.CompleteAsync(transaction, receipt, CancellationToken.None);
            var revision = await SettleProjectAsync(state, key, user, transaction);
            return preview with { Revision = revision, BudgetUsedUsd = transaction.ProviderCostKnown ? transaction.ProviderCostUsd : null, MaximumBudgetUsd = maximumCost };
        }
        catch (Exception exception)
        {
            receipt ??= (exception as AiProviderException)?.Usage;
            if (!dispatched)
            {
                // Persist the fact that no call was sent, even if a concurrent chapter save prevents immediate project settlement.
                transaction ??= await ledger.GetOrCreatePendingAsync(state.WorkspaceId, user, null, null, key, UsageFeature.Research,
                    CancellationToken.None, estimatedProviderCostUsd: maximumCost, costEstimateJson: estimate.ToJson());
                await ledger.CancelAsync(transaction, Undispatched, CancellationToken.None);
            }
            else if (transaction?.Status == UsageTransactionStatus.Pending)
                await ledger.FailAsync(transaction, UsageFailureCodes.FromException(exception), receipt, CancellationToken.None);
            await SettleProjectAsync(state, key, user, transaction);
            if (exception.GetBaseException() is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure })
                throw new AcademicDraftProblem(409, "ACADEMIC_MANUSCRIPT_CONFLICT", "The project changed. Reload it before requesting a passage.");
            if (exception is AiProviderException or AiProviderTimeoutException)
                throw new AcademicDraftProblem(503, "ACADEMIC_DRAFT_UNAVAILABLE", "Assisted drafting could not complete the passage. Your chapter is saved separately.");
            throw;
        }
    }

    private async Task<bool> CommitAsync(AcademicWorkflowSnapshot state, Guid user, CancellationToken cancellationToken)
    {
        var expected = state.Revision;
        state.Revision++;
        state.UpdatedAtUtc = DateTime.UtcNow;
        return (await store.TryCommitManuscriptAsync(state, expected, user, cancellationToken)).Status == AcademicCommitStatus.Committed;
    }

    private async Task ReconcilePriorReceiptsAsync(AcademicWorkflowSnapshot state, Guid user, CancellationToken cancellationToken)
    {
        var prefix = $"acdraft:{state.ProjectId:N}:";
        var keys = state.Budget.Where(entry => entry.Committed is null && entry.AttemptKey.StartsWith(prefix, StringComparison.Ordinal))
            .Select(entry => entry.AttemptKey).ToArray();
        if (keys.Length == 0) return;
        var receipts = await db.Set<UsageTransaction>().AsNoTracking().Where(row => row.UserId == user &&
            row.WorkspaceId == state.WorkspaceId && row.Feature == UsageFeature.Research && keys.Contains(row.RequestId)).ToListAsync(cancellationToken);
        var changed = false;
        foreach (var row in receipts)
            if (AccountedUsage(row) is { } measured && AcademicBudgetLedger.Meter(state, row.RequestId, measured, out _, out _))
                changed = true;
        if (changed && !await CommitAsync(state, user, cancellationToken))
            throw new AcademicDraftProblem(409, "ACADEMIC_MANUSCRIPT_CONFLICT", "The project changed. Reload the saved version before requesting a passage.");
    }

    private static AcademicUsageRecord? AccountedUsage(UsageTransaction? transaction)
    {
        if (transaction is { Status: UsageTransactionStatus.Cancelled, FailureCode: Undispatched }) return AcademicUsageRecord.None;
        if (transaction is not { ProviderCostKnown: true, Status: UsageTransactionStatus.Completed or UsageTransactionStatus.Failed or UsageTransactionStatus.Refunded })
            return null; // Uncertain provider exposure must keep its reservation.
        return new() { CostUsd = transaction.ProviderCostUsd, ProviderCalls = 1,
            InputTokens = transaction.InputTokens ?? 0, OutputTokens = transaction.OutputTokens ?? 0 };
    }

    private async Task<long> SettleProjectAsync(AcademicWorkflowSnapshot reserved, string key, Guid user, UsageTransaction? transaction)
    {
        var baseline = reserved.Revision;
        if (AccountedUsage(transaction) is not { } measured) return baseline;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var state = await projects.LoadFencedAsync(reserved.WorkspaceId, reserved.ProjectId, CancellationToken.None);
            var entry = state?.Budget.FirstOrDefault(e => e.AttemptKey == key);
            if (state is null || entry?.Committed is not null || !AcademicBudgetLedger.Meter(state, key, measured, out _, out _)) return baseline;
            var previous = state.Revision;
            if (await CommitAsync(state, user, CancellationToken.None))
                return previous == baseline ? state.Revision : baseline; // Never grant an apply revision over an intervening edit.
        }
        // A later request can settle the terminal receipt even if a live workflow or concurrent saves still own the snapshot.
        return baseline;
    }
}
