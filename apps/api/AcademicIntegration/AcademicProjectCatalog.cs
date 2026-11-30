using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Taslim.Api.AcademicSources;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Infrastructure;
using WorkflowSource = Taslim.Api.AcademicWorkflow.AcademicSourceRecord;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicCatalogLookupRequest(string? Query, long? ExpectedRevision, string? SourceId = null);

public sealed class AcademicProjectCatalog(IAcademicSourceDiscoveryService discovery,
    IOptions<AcademicSourceDiscoveryOptions> configured, AcademicRetractionRegistry registry)
{
    internal static string TitleKey(string title) => Regex.Replace(title.Normalize(NormalizationForm.FormKC),
        @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim().ToUpperInvariant();

    internal static bool Matches(AcademicSources.AcademicSourceRecord record, string query, string? doi) =>
        doi is null ? TitleKey(query) == TitleKey(record.Title)
            : string.Equals(AcademicSourceIdentity.NormalizeDoi(record.Doi), doi, StringComparison.Ordinal);

    public async Task<(IReadOnlyList<WorkflowSource> Candidates, bool Partial, bool Unavailable)> LookupAsync(
        string query, CancellationToken cancellationToken)
    {
        var options = configured.Value.Normalize();
        var doi = AcademicSourceIdentity.NormalizeDoi(query);
        var maxCandidates = Math.Min(options.MaxPerPage, 10);
        var batch = await discovery.DiscoverAsync(new AcademicDiscoveryQuery
        {
            SearchTerm = doi ?? query,
            Dois = doi is not null && options.CrossrefEnabled ? [doi] : [],
            Scope = doi is null ? AcademicCatalogSearchScope.All : AcademicCatalogSearchScope.ExactDoi,
            Allowance = new AcademicSearchAllowance(6),
            TimeBudget = TimeSpan.FromSeconds(Math.Min(options.DiscoveryBudgetSeconds, 12)),
            MaxResults = maxCandidates,
        }, cancellationToken);
        var records = batch.Sources.Where(source => Matches(source, query, doi)).ToArray();
        var partial = batch.PartialResult || batch.ResultCapped || records.Length > maxCandidates;
        if (records.Length == 0)
        {
            var answered = batch.ProviderOutcomes.Any(outcome => outcome.Status is AcademicProviderOutcomeStatus.Ok or AcademicProviderOutcomeStatus.Empty) ||
                batch.DoiValidations.Any(item => item.IsRegistered || item.FailureCategory == AcademicSourceFailureCategories.NotFound);
            return ([], partial, batch.NoProvidersConfigured || !answered);
        }

        var index = registry.Current();
        var now = DateTimeOffset.UtcNow;
        return (records.Take(maxCandidates).Select(record => AcademicDiscoverStageHandler.ToWorkflowSource(record, index, now)).ToArray(),
            partial, false);
    }
}

public sealed partial class AcademicProjectsController
{
    [HttpPost("api/academic-projects/{projectId:guid}/sources/lookup")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Search)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> LookupCatalogSource(Guid projectId, AcademicCatalogLookupRequest request,
        [FromServices] AcademicProjectCatalog catalog, CancellationToken cancellationToken) =>
        ResolveProjectCatalogAsync(projectId, request, catalog, false, cancellationToken);

    [HttpPost("api/academic-projects/{projectId:guid}/sources/catalog")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimiting.Search)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> AddCatalogSource(Guid projectId, AcademicCatalogLookupRequest request,
        [FromServices] AcademicProjectCatalog catalog, CancellationToken cancellationToken) =>
        ResolveProjectCatalogAsync(projectId, request, catalog, true, cancellationToken);

    private async Task<IActionResult> ResolveProjectCatalogAsync(Guid projectId, AcademicCatalogLookupRequest request,
        AcademicProjectCatalog catalog, bool add, CancellationToken cancellationToken)
    {
        var (snapshot, failure) = await LoadSourceReviewAsync(projectId, request.ExpectedRevision, cancellationToken);
        if (failure is not null) return failure;
        var query = request.Query?.Trim();
        if (query is null or { Length: < 2 or > 500 } || query.Any(char.IsControl) || AcademicProjectCatalog.TitleKey(query).Length < 2 ||
            (query.Contains("://", StringComparison.Ordinal) && AcademicSourceIdentity.NormalizeDoi(query) is null) ||
            (add && request.SourceId is not { Length: 13 }))
            return ApiResults.Error(this, 400, "ACADEMIC_CATALOG_INVALID", "Enter the full work title or a valid DOI and select a matching record.");

        IReadOnlyList<WorkflowSource> records;
        bool partial, unavailable;
        try
        {
            (records, partial, unavailable) = await catalog.LookupAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            return ApiResults.Error(this, 503, "ACADEMIC_CATALOG_UNAVAILABLE", "The publication status check could not complete. Try again.");
        }

        if (unavailable)
            return ApiResults.Error(this, 503, "ACADEMIC_SEARCH_UNAVAILABLE", "The scholarly catalog could not answer this lookup. Try again.");
        if (!add)
            return Ok(new
            {
                candidates = records.Select(record => new
                {
                    record.SourceId, record.Title, record.Authors, record.PublicationYear, record.SourceType,
                    doi = record.IdentifierKind == AcademicIdentifierKind.Doi ? record.IdentifierValue : null,
                    isbn = record.IdentifierKind == AcademicIdentifierKind.Isbn ? record.IdentifierValue : null,
                    record.Url, accessLevel = record.AccessLevel.ToString(),
                }),
                partial,
            });

        // The browser sends only the query and identity. Re-resolve the chosen work, including
        // its access and publication status, before the revision-fenced project write.
        var match = records.FirstOrDefault(record => record.SourceId == request.SourceId);
        if (match is null)
            return ApiResults.Error(this, 409, "ACADEMIC_CATALOG_CHANGED", "The selected work could not be confirmed. Search again.");
        return await CommitSourceReviewAsync(snapshot!, match, cancellationToken);
    }
}
