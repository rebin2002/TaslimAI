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

        var limit = Math.Min(snapshot.Request.MaxDiscoverySources, options.MaxCombinedResults);
        var allowance = new AcademicSearchAllowance(Estimate(context).EstimatedProviderCalls);
        var terms = plan.SearchStrategy.Select(spec => spec.Query.Trim())
            .Where(term => term.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var workTerms = plan.SearchStrategy.Where(s => s.Catalog == AcademicCatalog.OpenAlex)
            .Select(s => s.Query.Trim()).Where(q => q.Length > 0).ToArray();
        var shortest = workTerms.MinBy(q => q.Length);
        var topics = new AcademicSearchTopics(plan.Keywords, plan.GeographicScope, shortest, plan.ResearchQuestion);
        var primary = topics.SubjectPhrases.FirstOrDefault();
        var subject = workTerms.FirstOrDefault(q => string.Equals(q, primary, StringComparison.OrdinalIgnoreCase))
            ?? workTerms.Where(q => !string.IsNullOrEmpty(primary) && q.Contains(primary, StringComparison.OrdinalIgnoreCase))
                .MinBy(q => q.Length) ?? shortest;
        // Older plans sometimes place the short subject after a long intake paragraph.
        // Select from the approved terms only, including the short subject within the same three-term cap.
        var approved = (subject is null ? terms : terms.Prepend(subject)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxQueries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] ForCatalog(AcademicCatalog catalog) => plan.SearchStrategy.Where(s => s.Catalog == catalog)
            .Select(s => s.Query.Trim()).Where(approved.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var wantsBooks = plan.AllowedSourceTypes.Count == 0 || plan.AllowedSourceTypes.Contains("book");
        var wantsChapters = plan.AllowedSourceTypes.Count == 0 || plan.AllowedSourceTypes.Contains("book_chapter");
        var wantsOther = plan.AllowedSourceTypes.Count == 0 ||
            plan.AllowedSourceTypes.Any(type => type is not ("book" or "book_chapter"));

        var lanes = new List<SearchStep[]>();
        if (wantsOther && options.OpenAlexEnabled && subject is not null)
        {
            // The broad subject is the strongest fallback when the geographic catalog results are thin.
            // Next try the other approved concept, distinct from Crossref's first (local) query.
            var remaining = ForCatalog(AcademicCatalog.OpenAlex).Where(q => !string.Equals(q, subject, StringComparison.OrdinalIgnoreCase)).ToArray();
            lanes.Add(remaining.Skip(1).Prepend(subject).Concat(remaining.Take(1))
                .Select(q => new SearchStep(q, AcademicCatalogSearchScope.OpenAlexWorks)).ToArray());
        }
        var regionalTerms = ForCatalog(AcademicCatalog.Crossref);
        if (wantsOther && options.CrossrefEnabled && regionalTerms.Length > 0)
            lanes.Add(regionalTerms.Select(q => new SearchStep(q, AcademicCatalogSearchScope.CrossrefWorks)).ToArray());
        if ((wantsBooks || wantsChapters) && options.OpenAlexEnabled && subject is not null)
        {
            var bookSteps = new List<SearchStep>();
            if (wantsBooks) bookSteps.Add(new(subject, AcademicCatalogSearchScope.OpenAlexBooks));
            if (wantsChapters) bookSteps.Add(new(subject, AcademicCatalogSearchScope.OpenAlexBookChapters));
            lanes.Add(bookSteps.ToArray());
        }
        var bookTerms = ForCatalog(AcademicCatalog.OpenLibrary);
        if ((wantsBooks || wantsChapters) && bookTerms.Length > 0 &&
            (options.OpenLibraryEnabled || (options.GoogleBooksEnabled && !string.IsNullOrWhiteSpace(options.GoogleBooksApiKey))))
        {
            var bookSubject = bookTerms.FirstOrDefault(q => string.Equals(q, subject, StringComparison.OrdinalIgnoreCase))
                ?? bookTerms.MinBy(q => q.Length)!;
            lanes.Add([new SearchStep(bookSubject, AcademicCatalogSearchScope.BookCatalogs)]);
        }

        // Reserve a send for each provider's first query before assigning its next one.
        // Retries can spend only the slots left after that distribution. Each actual send still
        // goes through both its per-query allowance and the thread-safe stage allowance.
        var schedule = Enumerable.Range(0, MaxQueries)
            .SelectMany(round => lanes.Where(lane => round < lane.Length).Select(lane => lane[round])).ToArray();
        var scheduled = schedule.Take(allowance.Remaining).ToArray();
        var spare = allowance.Remaining - scheduled.Length;
        var caps = scheduled.Select((step, i) => (step, calls: i < spare ? 2 : 1))
            .ToDictionary(entry => entry.step, entry => entry.calls);
        var elapsed = Stopwatch.StartNew();
        var timeLimit = TimeSpan.FromSeconds(Math.Min(options.DiscoveryBudgetSeconds, 20));
        async Task<List<AcademicDiscoveryBatch>> RunLane(SearchStep[] lane)
        {
            var batches = new List<AcademicDiscoveryBatch>();
            var steps = lane.Where(caps.ContainsKey).ToArray();
            for (var i = 0; i < steps.Length; i++)
            {
                var remaining = timeLimit - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                var step = steps[i];
                var isWork = step.Scope is AcademicCatalogSearchScope.OpenAlexWorks or AcademicCatalogSearchScope.CrossrefWorks;
                var batch = await discovery.DiscoverAsync(new AcademicDiscoveryQuery
                {
                    SearchTerm = step.Term, Scope = step.Scope,
                    MaxResults = Math.Min(limit, Math.Min(isWork ? options.MaxPerPage : 8, options.MaxResultsPerProvider)),
                    Allowance = new AcademicSearchAllowance(caps[step], allowance),
                    // Each provider has its own clock slice. A slow book catalog cannot starve
                    // journal searches, and a first slow query cannot consume its siblings' entire deadline.
                    TimeBudget = remaining / Math.Min(2, steps.Length - i),
                }, cancellationToken);
                batches.Add(batch with { Sources = batch.Sources.Where(source => step.Scope switch
                {
                    AcademicCatalogSearchScope.OpenAlexBooks => source.SourceType == AcademicSourceTypes.Book,
                    AcademicCatalogSearchScope.OpenAlexBookChapters => source.SourceType == AcademicSourceTypes.BookChapter,
                    AcademicCatalogSearchScope.BookCatalogs => IsBook(source),
                    _ => true,
                }).ToArray() });
            }
            return batches;
        }

        // Each lane owns its collections; fixed lane order also keeps tied results deterministic.
        var batches = (await Task.WhenAll(lanes.Select(RunLane))).SelectMany(result => result).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var records = batches.SelectMany(batch => batch.Sources).ToArray();
        var answered = batches.Any(batch => batch.Sources.Count > 0 || batch.ProviderOutcomes.Any(outcome =>
            outcome.Status is AcademicProviderOutcomeStatus.Empty or AcademicProviderOutcomeStatus.Ok));
        var partial = terms.Length > MaxQueries || batches.Length < schedule.Length ||
            batches.Any(batch => batch.NoProvidersConfigured || batch.PartialResult || batch.ResultCapped);
        var usage = new AcademicUsageRecord { ProviderCalls = allowance.Used, CostUsd = 0m };
        if (!answered)
            return AcademicStageOutcome.Failure("ACADEMIC_SEARCH_UNAVAILABLE", "Scholarly search could not complete. Your approved plan is saved.", true, usage);

        var merged = AcademicSourceMerger.Merge(records, records.Length);
        // At a small project limit a catalog visited first must not crowd every book out.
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
            Sources = SelectWithinLimit(matches, topics, limit)
                .Select(record => ToWorkflowSource(record, index, checkedAt)).ToArray(),
            DiscoveryPartial = partial || matches.Length > limit,
        }, usage);
    }

    internal static IReadOnlyList<CatalogRecord> SelectWithinLimit(CatalogRecord[] eligible, AcademicSearchTopics topics, int limit)
    {
        var selected = eligible.Take(limit).ToList();
        if (selected.Count < 2) return selected;
        // Surface one directly local work when its title independently addresses the
        // approved subject. A generic local title with a passing abstract match stays in
        // the ordinary ranking. Prefer a reviewable abstract to a reading lead.
        var localTitle = eligible.Where(source => !source.FlaggedRetracted && topics.GeographicFocus(source) == 2 &&
                topics.Relevance(source with { Abstract = null }) > 0)
            .OrderByDescending(source => !string.IsNullOrWhiteSpace(source.Abstract))
            .ThenByDescending(topics.Relevance).FirstOrDefault();
        if (localTitle is not null)
        {
            var index = selected.IndexOf(localTitle);
            if (index is >= 0 and < 3) return selected;
            if (index < 0)
            {
                index = selected.FindLastIndex(source => IsBook(source) == IsBook(localTitle));
                if (index < 0) index = selected.Count - 1;
            }
            selected.RemoveAt(index);
            selected.Insert(Math.Min(2, index), localTitle);
            return selected;
        }

        if (eligible.Length <= limit) return selected;
        var bestSelectedFocus = selected.Max(topics.GeographicFocus);
        if (bestSelectedFocus == 2) return selected;

        // Prefer an explicitly local title over a passing mention in an abstract. Choose
        // within the already eligible candidates; location alone never admits a work.
        var local = eligible.Skip(limit).Select(source => (source, focus: topics.GeographicFocus(source)))
            .Where(candidate => candidate.focus > bestSelectedFocus).OrderByDescending(candidate => candidate.focus)
            .ThenByDescending(candidate => topics.Relevance(candidate.source)).FirstOrDefault();
        if (local.source is not null)
        {
            var sameType = selected.FindLastIndex(source => IsBook(source) == IsBook(local.source));
            selected[sameType >= 0 ? sameType : selected.Count - 1] = local.source;
        }
        return selected;
    }

    private sealed record SearchStep(string Term, AcademicCatalogSearchScope Scope);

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
