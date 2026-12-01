using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Taslim.Api.AcademicSources;
using CatalogRecord = Taslim.Api.AcademicSources.AcademicSourceRecord;

namespace Taslim.Api.AcademicWorkflow;

/// <summary>Runs approved searches once per distinct term. One shared allowance covers all catalog pages, retries and redirects.</summary>
public sealed class AcademicDiscoverStageHandler(
    IAcademicSourceDiscoveryService discovery,
    IOptions<AcademicSourceDiscoveryOptions> configured,
    AcademicRetractionRegistry? registry = null) : IAcademicStageHandler
{
    private const int MaxQueries = 3;
    private const int MaxHttpCalls = 12;
    private readonly AcademicSourceDiscoveryOptions options = configured.Value.Normalize();

    public AcademicStage Stage => AcademicStage.Discover;

    public AcademicStageEstimate Estimate(AcademicStageContext context) => new()
    {
        EstimatedCostUsd = 0m,
        EstimatedProviderCalls = Math.Min(MaxHttpCalls, context.Snapshot.Request.Budget.MaxStageProviderCalls),
    };

    public async Task<AcademicStageOutcome> ExecuteAsync(AcademicStageContext context, CancellationToken cancellationToken)
    {
        var snapshot = context.Snapshot;
        if (snapshot.Plan is not { } plan || !snapshot.Approvals.Any(x =>
            x.Kind == AcademicApprovalKind.Plan && x.Decision == AcademicApprovalDecision.Approved &&
            x.CheckpointRevision == snapshot.Stage(AcademicStage.Plan).OutputCheckpointRevision))
            return AcademicStageOutcome.Failure("ACADEMIC_PLAN_REQUIRED", "Approve the current research plan before searching.", false);
        if (!options.Enabled)
            return AcademicStageOutcome.Failure("ACADEMIC_SEARCH_UNAVAILABLE", "Scholarly search is unavailable. The plan is saved.", true);

        var terms = plan.SearchStrategy.Select(spec => spec.Query.Trim())
            .Where(term => term.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var limit = Math.Min(snapshot.Request.MaxDiscoverySources, options.MaxCombinedResults);
        var allowance = new AcademicSearchAllowance(Estimate(context).EstimatedProviderCalls);
        var records = new List<CatalogRecord>();
        var partial = terms.Length > MaxQueries;
        var answered = false;
        var elapsed = Stopwatch.StartNew();
        var timeLimit = TimeSpan.FromSeconds(Math.Min(options.DiscoveryBudgetSeconds, 20));
        var wantsBooks = plan.AllowedSourceTypes.Count == 0 || plan.AllowedSourceTypes.Contains("book");
        var wantsChapters = plan.AllowedSourceTypes.Count == 0 || plan.AllowedSourceTypes.Contains("book_chapter");
        var broadScope = wantsBooks || wantsChapters ? AcademicCatalogSearchScope.All : AcademicCatalogSearchScope.NonBookCatalogs;
        var openAlexTerms = plan.SearchStrategy.Where(spec => spec.Catalog == AcademicCatalog.OpenAlex)
            .Select(spec => spec.Query.Trim()).Where(query => query.Length > 0).ToArray();
        var lead = plan.Keywords.FirstOrDefault()?.Trim();
        var subject = openAlexTerms.FirstOrDefault(query => string.Equals(query, lead, StringComparison.OrdinalIgnoreCase))
            ?? openAlexTerms.Where(query => !string.IsNullOrEmpty(lead) && query.Contains(lead, StringComparison.OrdinalIgnoreCase))
                .MinBy(query => query.Length)
            ?? openAlexTerms.MinBy(query => query.Length);

        var focusedSubject = subject is not null && options.OpenAlexEnabled && (wantsBooks || wantsChapters);
        // New plans put their region-specific query first. An older saved plan may start with
        // its entire intake paragraph; run the approved focused subject first in that case.
        var preferFocusedFirst = focusedSubject && !string.Equals(subject, lead, StringComparison.OrdinalIgnoreCase);
        var approvedTerms = preferFocusedFirst ? terms.Prepend(subject!).Distinct(StringComparer.OrdinalIgnoreCase) : terms;
        var reserveForGeneral = plan.AllowedSourceTypes.Count == 0 ||
            plan.AllowedSourceTypes.Any(type => type is not ("book" or "book_chapter"));

        async Task Search(string term, AcademicCatalogSearchScope scope, bool focused)
        {
            var remaining = timeLimit - elapsed.Elapsed;
            if (allowance.Remaining == 0 || remaining <= TimeSpan.Zero)
            {
                partial = true;
                return;
            }

            // A broad catalog request can consume the whole discovery timeout. Run focused
            // searches first, giving them at most one page and two HTTP sends apiece, while
            // reserving at least one send and most of the stage deadline for the general search.
            var maxFocusedCalls = Math.Min(2, allowance.Remaining - (reserveForGeneral ? 1 : 0));
            if (focused && maxFocusedCalls <= 0)
            {
                partial = true;
                return;
            }
            var batch = await discovery.DiscoverAsync(new AcademicDiscoveryQuery
            {
                SearchTerm = term,
                Scope = scope,
                MaxResults = focused ? Math.Min(limit, Math.Min(8, options.MaxPerPage)) : Math.Min(limit, options.MaxResultsPerProvider),
                Allowance = focused ? new AcademicSearchAllowance(maxFocusedCalls, allowance) : allowance,
                TimeBudget = focused ? TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, timeLimit.TotalMilliseconds / 4)) : remaining,
            }, cancellationToken);
            records.AddRange(batch.Sources.Where(record => scope switch
            {
                AcademicCatalogSearchScope.OpenAlexBooks => record.SourceType == AcademicSourceTypes.Book,
                AcademicCatalogSearchScope.OpenAlexBookChapters => record.SourceType == AcademicSourceTypes.BookChapter,
                _ => true,
            }));
            answered |= batch.Sources.Count > 0 || batch.ProviderOutcomes.Any(outcome =>
                outcome.Status is AcademicProviderOutcomeStatus.Empty or AcademicProviderOutcomeStatus.Ok);
            partial |= batch.NoProvidersConfigured || batch.PartialResult || batch.ResultCapped;
        }

        if (focusedSubject)
        {
            if (wantsBooks) await Search(subject!, AcademicCatalogSearchScope.OpenAlexBooks, true);
            if (wantsChapters) await Search(subject!, AcademicCatalogSearchScope.OpenAlexBookChapters, true);
        }
        foreach (var term in approvedTerms.Take(MaxQueries))
            await Search(term, broadScope, false);

        cancellationToken.ThrowIfCancellationRequested();
        var usage = new AcademicUsageRecord { ProviderCalls = allowance.Used, CostUsd = 0m };
        if (!answered)
            return AcademicStageOutcome.Failure("ACADEMIC_SEARCH_UNAVAILABLE", "Scholarly search could not complete. Your approved plan is saved.", true, usage);

        var merged = AcademicSourceMerger.Merge(records, records.Count);
        // At a small project limit a catalog visited first must not crowd every book out.
        var topics = new AcademicSearchTopics(plan.Keywords, plan.GeographicScope);
        var relevant = merged.Select(record => (Record: record, Score: topics.Relevance(record)))
            .Where(candidate => candidate.Score > 0).OrderByDescending(candidate => candidate.Score)
            .Select(candidate => candidate.Record).ToArray();
        var books = relevant.Where(IsBook).ToArray();
        var others = relevant.Where(record => !IsBook(record)).ToArray();
        var ordered = new List<CatalogRecord>(merged.Count);
        for (var i = 0; i < Math.Max(books.Length, others.Length); i++)
        {
            if (i < others.Length) ordered.Add(others[i]);
            if (i < books.Length) ordered.Add(books[i]);
        }

        var matches = ordered.Where(record => plan.AllowedSourceTypes.Count == 0 ||
            plan.AllowedSourceTypes.Contains(AcademicSourcePresentation.ToDto(record).SourceType)).ToArray();
        if (matches.Length == 0)
            return AcademicStageOutcome.Failure("ACADEMIC_NO_SOURCES", "No eligible scholarly records were found for this plan. Revise the search terms or try again.", true, usage);

        AcademicRetractionRegistry.RegistryIndex? index;
        try
        {
            index = registry?.Current();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            return AcademicStageOutcome.Failure("ACADEMIC_STATUS_INDEX_UNAVAILABLE",
                "Publication status could not be checked against the configured register. Your plan is saved.", true, usage);
        }
        var checkedAt = DateTimeOffset.UtcNow;
        return AcademicStageOutcome.Completed(new AcademicStageOutput
        {
            Sources = matches.Take(limit).Select(record => ToWorkflowSource(record, index, checkedAt)).ToArray(),
            DiscoveryPartial = partial || matches.Length > limit,
        }, usage);
    }

    private static string? BoundedField(string? value, int length) =>
        string.IsNullOrWhiteSpace(value) || value.Length > length ? null : value.Trim();

    private static bool IsBook(CatalogRecord source) =>
        source.SourceType is AcademicSourceTypes.Book or AcademicSourceTypes.BookChapter;

    internal static AcademicSourceRecord ToWorkflowSource(CatalogRecord record, AcademicRetractionRegistry.RegistryIndex? registry, DateTimeOffset checkedAt)
    {
        var view = AcademicSourcePresentation.ToDto(record);
        string? value = null;
        AcademicIdentifierKind? kind = null;
        if (record.Doi is { Length: <= 512 } && AcademicIdentifierValidator.IsValidDoi(record.Doi))
        {
            kind = AcademicIdentifierKind.Doi;
            value = record.Doi;
        }
        else if (AcademicIdentifierValidator.IsValidIsbn(record.Isbn13 ?? record.Isbn10))
        {
            kind = AcademicIdentifierKind.Isbn;
            value = record.Isbn13 ?? record.Isbn10;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.DedupKey)));
        var rows = registry?.For(record.Doi) ?? [];
        var notices = rows.Select(row => row.ToNotice(checkedAt)).OfType<AcademicEvidence.Domain.RetractionNotice>().ToArray();
        var complexStatus = rows.Any(row => row.Change is AcademicRetractionRegistry.RegistryChange.Reinstatement
            or AcademicRetractionRegistry.RegistryChange.Other);
        var withdrawn = !complexStatus && rows.Any(row => row.Change == AcademicRetractionRegistry.RegistryChange.Retraction);
        var status = record.FlaggedRetracted ? "The catalog flags a possible retraction; excluded pending verification." : "Retraction status unverified.";
        if (registry is not null && kind == AcademicIdentifierKind.Doi)
        {
            var label = complexStatus ? "publication status requires editorial review"
                : withdrawn ? "retraction recorded"
                : notices.Any(n => n.Kind == AcademicEvidence.Domain.RetractionKind.ExpressionOfConcern) ? "expression of concern recorded"
                : notices.Length > 0 ? "correction recorded" : "no matching notice; status remains unverified";
            var catalogLead = record.FlaggedRetracted ? "Catalog retraction flag. " : "";
            status = catalogLead + $"Retraction Watch (Crossref dataset) checked {checkedAt:yyyy-MM-dd}, snapshot file dated {registry.ModifiedAtUtc:yyyy-MM-dd}: {label}.";
        }
        var reuse = record.CatalogLicenseNote ?? "Reuse permission for the full work has not been established.";
        return new AcademicSourceRecord
        {
            SourceId = "S" + hash[..12],
            DedupKey = hash,
            Title = AcademicText.Trim(view.Title, 600),
            Authors = view.Authors,
            AuthorByline = record.AuthorByline,
            SourceType = view.SourceType,
            IdentifierKind = kind,
            IdentifierValue = value,
            Url = view.LandingUrl is { Length: <= 2000 } && Taslim.Api.Research.ResearchCitationUrlPolicy.IsSafe(view.LandingUrl) ? view.LandingUrl : null,
            Publisher = view.Publisher,
            ContainerTitle = BoundedField(view.ContainerTitle, 300),
            Volume = BoundedField(view.Volume, 60),
            Issue = BoundedField(view.Issue, 60),
            PageRange = BoundedField(view.PageRange, 100),
            PublicationYear = view.PublicationYear is >= 1000 and <= 2100 ? view.PublicationYear : null,
            AbstractText = string.IsNullOrWhiteSpace(view.Abstract) ? null : view.Abstract,
            AccessLevel = string.IsNullOrWhiteSpace(view.Abstract) ? AcademicAccessLevel.MetadataOnly : AcademicAccessLevel.Abstract,
            IsRetracted = record.FlaggedRetracted || withdrawn,
            NeedsEditorialReview = complexStatus,
            RegistryNotices = notices,
            RegistryCheckedAtUtc = registry is not null && kind == AcademicIdentifierKind.Doi ? checkedAt : null,
            AccessNote = $"{view.Provenance.AccessDescription} Catalog record retrieved {record.RetrievedAtUtc:yyyy-MM-dd}. {status} {reuse}",
        };
    }
}
