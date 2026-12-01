using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Taslim.Api.AcademicSources;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Infrastructure;
using WorkflowSource = Taslim.Api.AcademicWorkflow.AcademicSourceRecord;

namespace Taslim.Api.AcademicIntegration;

public sealed record AcademicCatalogLookupRequest(string? Query, long? ExpectedRevision, string? SourceId = null, string? ConfirmationToken = null, bool ForManuscript = false, string? Passage = null);

public sealed record AcademicCatalogSearchResult(IReadOnlyList<WorkflowSource> Candidates, bool Partial, bool Unavailable)
{
    internal DateTime? RegistryModifiedAt { get; init; }
    internal long? RegistryLength { get; init; }
}

internal sealed record AcademicCatalogSelection(Guid ProjectId, Guid OwnerId, long Revision, string Query);


public sealed class AcademicProjectCatalog(IAcademicSourceDiscoveryService discovery,
    IOptions<AcademicSourceDiscoveryOptions> configured, AcademicRetractionRegistry registry, IDataProtectionProvider protection)
{
    private const int MaxConfirmationLength = 512 * 1024;
    private static readonly TimeSpan MatchLifetime = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions TokenJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private sealed record ConfirmedRecord(WorkflowSource Source, DateTime? RegistryModifiedAt, long? RegistryLength);

    private ITimeLimitedDataProtector Protector(AcademicCatalogSelection selection, string sourceId) =>
        protection.CreateProtector("Taslim.AcademicCatalogSelection.v1", selection.ProjectId.ToString("N"), selection.OwnerId.ToString("N"),
            selection.Revision.ToString(CultureInfo.InvariantCulture), selection.Query, sourceId).ToTimeLimitedDataProtector();

    // Only a single normalized catalog record is carried through the browser; the project's
    // private source library and credentials are never part of a confirmation.
    internal string? ConfirmableMatch(AcademicCatalogSelection selection, AcademicCatalogSearchResult lookup, WorkflowSource source)
    {
        var payload = JsonSerializer.Serialize(new ConfirmedRecord(source, lookup.RegistryModifiedAt, lookup.RegistryLength), TokenJson);
        if (payload.Length > MaxConfirmationLength) return null;
        var token = Protector(selection, source.SourceId).Protect(payload, MatchLifetime);
        // Unusually large records retain the compatible, bounded re-lookup path.
        return token.Length <= MaxConfirmationLength ? token : null;
    }

    internal WorkflowSource? ReadMatch(AcademicCatalogSelection selection, string sourceId, string token)
    {
        if (token.Length is 0 or > MaxConfirmationLength || !configured.Value.Enabled) return null;
        ConfirmedRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<ConfirmedRecord>(Protector(selection, sourceId).Unprotect(token), TokenJson);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
        if (record is null || record.Source.SourceId != sourceId) return null;
        var current = registry.Current();
        // A changed local publication-status register requires a fresh review of the work.
        return current?.ModifiedAtUtc == record.RegistryModifiedAt && current?.Length == record.RegistryLength ? record.Source : null;
    }

    internal static string TitleKey(string title) => Regex.Replace(title.Normalize(NormalizationForm.FormKC),
        @"[^\p{L}\p{M}\p{Nd}]+", " ").Trim().ToUpperInvariant();

    internal static bool Matches(AcademicSources.AcademicSourceRecord record, string query, string? doi) =>
        doi is null ? TitleKey(query) == TitleKey(record.Title)
            : string.Equals(AcademicSourceIdentity.NormalizeDoi(record.Doi), doi, StringComparison.Ordinal);

    public async Task<AcademicCatalogSearchResult> LookupAsync(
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
            return new([], partial, batch.NoProvidersConfigured || !answered);
        }

        var index = registry.Current();
        var now = DateTimeOffset.UtcNow;
        return new(records.Take(maxCandidates).Select(record => AcademicDiscoverStageHandler.ToWorkflowSource(record, index, now)).ToArray(),
            partial, false) { RegistryModifiedAt = index?.ModifiedAtUtc, RegistryLength = index?.Length };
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
        var (snapshot, failure) = await LoadSourceReviewAsync(projectId, request.ExpectedRevision, cancellationToken, request.ForManuscript);
        if (failure is not null) return failure;
        var query = request.Query?.Trim();
        if (query is null or { Length: < 2 or > 500 } || query.Any(char.IsControl) || AcademicProjectCatalog.TitleKey(query).Length < 2 ||
            (query.Contains("://", StringComparison.Ordinal) && AcademicSourceIdentity.NormalizeDoi(query) is null) ||
            (add && request.SourceId is not { Length: 13 }))
            return ApiResults.Error(this, 400, "ACADEMIC_CATALOG_INVALID", "Enter the full work title or a valid DOI and select a matching record.");

        var selection = new AcademicCatalogSelection(projectId, GetUserId(), snapshot!.Revision, query);
        AcademicCatalogSearchResult? lookup = null;
        WorkflowSource? match = null;
        try
        {
            if (add && request.ConfirmationToken is not null)
                match = catalog.ReadMatch(selection, request.SourceId!, request.ConfirmationToken);
            else
                lookup = await catalog.LookupAsync(query, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            return ApiResults.Error(this, 503, "ACADEMIC_CATALOG_UNAVAILABLE", "The publication status check could not complete. Try again.");
        }

        if (lookup?.Unavailable == true)
            return ApiResults.Error(this, 503, "ACADEMIC_SEARCH_UNAVAILABLE", "The scholarly catalog could not answer this lookup. Try again.");
        if (!add)
            return Ok(new
            {
                candidates = lookup!.Candidates.Select(record => new
                {
                    record.SourceId, record.Title, record.Authors, record.PublicationYear, record.SourceType,
                    abstractText = request.ForManuscript ? record.AbstractText : null,
                    record.IsRetracted, record.NeedsEditorialReview, hasAuthorByline = record.AuthorByline is { Count: > 0 },
                    confirmationToken = catalog.ConfirmableMatch(selection, lookup, record),
                    doi = record.IdentifierKind == AcademicIdentifierKind.Doi ? record.IdentifierValue : null,
                    isbn = record.IdentifierKind == AcademicIdentifierKind.Isbn ? record.IdentifierValue : null,
                    record.Url, accessLevel = record.AccessLevel.ToString(),
                }),
                partial = lookup.Partial,
            });

        // Clients loaded before this feature can still confirm an exact catalog identity by
        // re-lookup. An invalid or expired token never falls back to a different search.
        match ??= lookup?.Candidates.FirstOrDefault(record => record.SourceId == request.SourceId);
        if (match is null)
            return ApiResults.Error(this, 409, "ACADEMIC_CATALOG_CHANGED", "This catalog match is no longer current. Find the source again to confirm it.");
        return request.ForManuscript
            ? await CommitManuscriptSourceAsync(snapshot!, match, request.Passage, cancellationToken)
            : await CommitSourceReviewAsync(snapshot!, match, cancellationToken);
    }
}
