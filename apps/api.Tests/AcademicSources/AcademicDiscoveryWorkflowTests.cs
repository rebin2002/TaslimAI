using System.Net;
using Taslim.Api.AcademicSources;
using Taslim.Api.AcademicWorkflow;
using Xunit;
using CatalogRecord = Taslim.Api.AcademicSources.AcademicSourceRecord;
using CatalogAccess = Taslim.Api.AcademicSources.AcademicAccessLevel;
using WorkflowAccess = Taslim.Api.AcademicWorkflow.AcademicAccessLevel;

namespace Taslim.Api.Tests.AcademicSources;

public sealed class AcademicDiscoveryWorkflowTests
{
    [Fact]
    public async Task No_search_without_current_plan_approval_then_both_catalog_types_reach_human_selection()
    {
        var request = AcademicWorkflowFixtures.Request("search-slice") with { MaxDiscoverySources = 2, AllowedSourceTypes = ["book", "journal_article"] };
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request,
            RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow,
        };
        var context = new AcademicStageContext { Snapshot = snapshot, Stage = AcademicStage.Plan, Attempt = 1, IdempotencyKey = "test" };
        snapshot.Plan = (await new AcademicPlanStageHandler().ExecuteAsync(context, default)).Output!.Plan;
        snapshot.Stage(AcademicStage.Plan).OutputCheckpointRevision = 2;
        var catalog = new Catalog();
        var discover = new AcademicDiscoverStageHandler(catalog, AcademicFixture.Wrapped(AcademicFixture.Defaults()));
        context = context with { Stage = AcademicStage.Discover };
        Assert.False((await discover.ExecuteAsync(context, default)).Succeeded);
        Assert.Equal(0, catalog.Calls);
        snapshot.Approvals.Add(new AcademicApprovalRecord
        {
            ApprovalKey = "plan-2", Kind = AcademicApprovalKind.Plan, Decision = AcademicApprovalDecision.Approved,
            CheckpointRevision = 2, DecidedAtUtc = DateTime.UtcNow, DecidedByUserId = Guid.NewGuid(),
        });
        var outcome = await discover.ExecuteAsync(context, default);
        Assert.Equal(2, catalog.Calls); // One book-specific query and one ordinary search; catalog specifications share a term.
        Assert.Equal(2, outcome.Usage.ProviderCalls);
        Assert.True(outcome.Output!.DiscoveryPartial);
        snapshot.Sources = outcome.Output.Sources!.ToList();
        Assert.Equal(2, snapshot.Sources.Count);
        var article = Assert.Single(snapshot.Sources, x => x.SourceType == "journal_article");
        var book = Assert.Single(snapshot.Sources, x => x.SourceType == "book");
        Assert.Equal(WorkflowAccess.Abstract, article.AccessLevel);
        Assert.Equal(WorkflowAccess.MetadataOnly, book.AccessLevel);
        Assert.Null(book.AbstractText);
        Assert.Contains("Retraction status unverified", article.AccessNote);
        var screen = new AcademicScreenStageHandler();
        snapshot.Screening = (await screen.ExecuteAsync(context with { Stage = AcademicStage.Screen }, default)).Output!.Screening!.ToList();
        Assert.NotNull(screen.ApplySelection(snapshot, [book.SourceId]));
        Assert.NotNull(screen.ApplySelection(snapshot, [article.SourceId, article.SourceId]));
        Assert.Null(screen.ApplySelection(snapshot, [article.SourceId]));
        Assert.Equal([article.SourceId], snapshot.IncludedSourceIds.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Approved_subject_returns_an_actual_monograph_even_when_the_book_catalog_is_unavailable(bool includeBooks)
    {
        var options = AcademicFixture.Wrapped(AcademicFixture.Defaults(o => o.MaxAttempts = 1));
        var requests = new List<(string search, string? filter)>();
        var http = new ScriptedHandler((req, _) =>
        {
            var query = AcademicFixture.Query(req);
            var filter = query.GetValueOrDefault("filter");
            requests.Add((query["search"], filter));
            return AcademicFixture.Json(filter switch
            {
                "type:book" => """
                    {"results":[{"id":"https://openalex.org/W10","title":"Essential medicines: a scholarly monograph","type":"book","doi":"https://doi.org/10.5555/monograph","publication_year":2021}]}
                    """,
                "type:book-chapter" => """
                    {"results":[{"id":"https://openalex.org/W11","title":"Essential medicines review chapter","type":"book-chapter","doi":"https://doi.org/10.5555/chapter"}]}
                    """,
                _ => """
                    {"results":[{"id":"https://openalex.org/W12","title":"Essential medicines journal study","type":"article","doi":"https://doi.org/10.5555/journal","abstract_inverted_index":{"Study":[0],"findings":[1]}},{"id":"https://openalex.org/W19","title":"Primary care geography","type":"article","doi":"https://doi.org/10.5555/off-topic","abstract_inverted_index":{"Unrelated":[0],"topic":[1]}}]}
                    """,
            });
        });
        var bookHttp = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var works = new OpenAlexWorksAdapter(AcademicFixture.Client(http), options, AcademicFixture.Logger<OpenAlexWorksAdapter>());
        var books = new OpenLibraryBooksAdapter(AcademicFixture.Client(bookHttp), options, AcademicFixture.Logger<OpenLibraryBooksAdapter>());
        var service = new AcademicSourceDiscoveryService([works], [books], [], options, AcademicFixture.Logger<AcademicSourceDiscoveryService>());
        var request = AcademicWorkflowFixtures.Request("focused") with
        {
            Keywords = ["essential medicines"], GeographicScope = "Iraq", AllowedSourceTypes = includeBooks ? ["journal_article", "book", "book_chapter"] : ["journal_article"],
        };
        var snapshot = new AcademicWorkflowSnapshot
        {
            ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request, RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow,
        };
        var context = new AcademicStageContext { Snapshot = snapshot, Stage = AcademicStage.Plan, Attempt = 1, IdempotencyKey = "test" };
        snapshot.Plan = (await new AcademicPlanStageHandler().ExecuteAsync(context, default)).Output!.Plan;
        snapshot.Stage(AcademicStage.Plan).OutputCheckpointRevision = 1;
        snapshot.Approvals.Add(new AcademicApprovalRecord
        {
            ApprovalKey = "approved", Kind = AcademicApprovalKind.Plan, Decision = AcademicApprovalDecision.Approved,
            CheckpointRevision = 1, DecidedAtUtc = DateTime.UtcNow, DecidedByUserId = Guid.NewGuid(),
        });
        var result = await new AcademicDiscoverStageHandler(service, options).ExecuteAsync(context with { Stage = AcademicStage.Discover }, default);
        Assert.True(result.Succeeded);
        Assert.Equal(http.RequestCount + bookHttp.RequestCount, result.Usage.ProviderCalls);
        Assert.InRange(result.Usage.ProviderCalls, 1, 12);
        var sources = result.Output!.Sources!;
        Assert.Contains(sources, source => source.SourceType == "journal_article" && source.AbstractText == "Study findings");
        Assert.DoesNotContain(sources, source => source.IdentifierValue == "10.5555/off-topic");
        Assert.Equal("essential medicines Iraq", requests.First(item => item.filter is null).search);
        if (includeBooks)
        {
            Assert.Equal(("essential medicines", "type:book"), requests[0]);
            Assert.Equal(("essential medicines", "type:book-chapter"), requests[1]);
            Assert.Contains(sources, source => source.SourceType == "book" && source.IdentifierValue == "10.5555/monograph" &&
                source.AccessLevel == WorkflowAccess.MetadataOnly);
            Assert.Contains(sources, source => source.SourceType == "book_chapter");
            Assert.True(result.Output.DiscoveryPartial);
        }
        else
        {
            Assert.All(requests, req => Assert.Null(req.filter));
            Assert.Equal(0, bookHttp.RequestCount);
            Assert.Single(sources);
        }
    }

    [Theory]
    [InlineData("Medicinal plants used on Safeen Mountain in the Kurdistan Region of Iraq", "Different preparations are used by herbalists.", false)]
    [InlineData("Commercial tomato paste in Kurdistan Region of Iraq", "A study of market standards and the quality of local food products.", false)]
    [InlineData("The adoption of healthcare information systems in Kurdistan Region of Iraq", "Adoption of hospital software and information systems.", false)]
    [InlineData("Water quality in the Kurdistan Region of Iraq", "Screening rivers for pollution.", false)]
    [InlineData("Industry interactions and registration", "Regulatory affairs staff described market access decisions at multinational companies.", true)]
    public void Regional_overlap_alone_cannot_qualify_a_catalog_abstract(string title, string summary, bool relevant)
    {
        var topics = new AcademicSearchTopics(["pharmaceutical market access", "regulatory affairs", "Kurdistan Region of Iraq",
            "strategic decision-making", "pharmaceutical companies", "regulatory authorities", "stakeholder engagement",
            "Kurdistan Medicines Control Authority"], "Kurdistan Region of Iraq");
        var record = new CatalogRecord { ProviderKey = "works", ProviderWorkId = "W10", Title = title, SourceType = "journal_article", AccessLevel = CatalogAccess.Abstract, Abstract = summary };
        Assert.Equal(relevant, topics.Relevance(record) > 0);
    }

    [Theory]
    [InlineData("سياسة الدواء", "تأثير سياسة الدواء على المرضى")]
    [InlineData("医药监管", "地方医药监管与社会发展")]
    public void Subject_matching_accepts_non_latin_research_terms(string keyword, string title)
    {
        var topics = new AcademicSearchTopics([keyword], null);
        Assert.True(topics.Relevance(new CatalogRecord { ProviderKey = "works", ProviderWorkId = "W10", Title = title, SourceType = "book", AccessLevel = CatalogAccess.Metadata }) > 0);
    }

    [Fact]
    public async Task Independent_notices_match_only_the_original_doi_without_requiring_a_notice_doi()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string columns = "Record ID,OriginalPaperDOI,RetractionDOI,RetractionDate,RetractionNature";
            File.WriteAllText(path, columns + "\n" + "11,10.5555/unrelated,unavailable,2026-01-02,Retraction");
            var options = AcademicFixture.Wrapped(AcademicFixture.Defaults(o => o.RetractionWatchCsvPath = path));
            var registry = new AcademicRetractionRegistry(options);
            var catalog = new Catalog();
            var discover = new AcademicDiscoverStageHandler(catalog, options, registry);
            var request = AcademicWorkflowFixtures.Request("status-check") with { MaxDiscoverySources = 3 };
            var snapshot = new AcademicWorkflowSnapshot
            {
                ProjectId = Guid.NewGuid(), WorkspaceId = request.WorkspaceId, Request = request,
                RequestKey = request.RequestKey, CreatedAtUtc = DateTime.UtcNow,
                Plan = AcademicWorkflowFixtures.Plan(),
            };
            snapshot.Stage(AcademicStage.Plan).OutputCheckpointRevision = 1;
            snapshot.Approvals.Add(new AcademicApprovalRecord
            {
                ApprovalKey = "plan", Kind = AcademicApprovalKind.Plan, Decision = AcademicApprovalDecision.Approved,
                CheckpointRevision = 1, DecidedAtUtc = DateTime.UtcNow, DecidedByUserId = Guid.NewGuid(),
            });
            var context = new AcademicStageContext { Snapshot = snapshot, Stage = AcademicStage.Discover, Attempt = 1, IdempotencyKey = "search" };
            var before = (await discover.ExecuteAsync(context, default)).Output!;
            var previouslyFound = Assert.Single(before.Sources!, s => s.IdentifierValue == "10.5555/article");
            Assert.Empty(previouslyFound.RegistryNotices);
            Assert.Contains("status remains unverified", previouslyFound.AccessNote);
            File.AppendAllText(path, "\n12,https://doi.org/10.5555/ARTICLE,Unavailable,2026-02-03,Retraction" +
                "\n13,10.5555/second,10.5555/notice,2026-02-05,Expression of concern");
            snapshot.Sources = (await discover.ExecuteAsync(context, default)).Output!.Sources!.ToList();
            // Reload the exact reviewed version. An older saved report was never rewritten.
            var current = snapshot.Clone();
            var withdrawn = Assert.Single(current.Sources, s => s.IdentifierValue == "10.5555/article");
            Assert.True(withdrawn.IsRetracted);
            Assert.Equal(previouslyFound.SourceId, withdrawn.SourceId);
            Assert.False(previouslyFound.IsRetracted);
            var notice = Assert.Single(withdrawn.RegistryNotices);
            Assert.Null(notice.NoticeDoi);
            Assert.Contains("Retraction Watch", notice.NotifiedBy);
            Assert.Equal(Taslim.Api.AcademicEvidence.Domain.RetractionNoticeOrigin.Registry, notice.Origin);
            Assert.NotNull(withdrawn.RegistryCheckedAtUtc);
            var concern = Assert.Single(current.Sources, s => s.IdentifierValue == "10.5555/second");
            Assert.False(concern.IsRetracted);
            Assert.Contains("expression of concern", concern.AccessNote);
            Assert.Equal("10.5555/notice", Assert.Single(concern.RegistryNotices).NoticeDoi);
            var screener = new AcademicScreenStageHandler();
            current.Screening = (await screener.ExecuteAsync(context with { Snapshot = current, Stage = AcademicStage.Screen }, default))
                .Output!.Screening!.ToList();
            Assert.NotNull(screener.ApplySelection(current, [withdrawn.SourceId]));
            Assert.Null(screener.ApplySelection(current, [concern.SourceId]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Only_a_declared_license_for_the_location_can_describe_reuse()
    {
        var note = AcademicCatalogLicense.Describe("https://creativecommons.org/licenses/by/4.0/");
        Assert.Contains("CC BY 4.0", note);
        Assert.Contains("indicate changes", note);
        Assert.Contains("item-specific exclusions", note);
        Assert.Null(AcademicCatalogLicense.Describe("public"));
        Assert.Null(AcademicCatalogLicense.Describe("https://publisher.example.org/free.pdf"));
    }

    private sealed class Catalog : IAcademicSourceDiscoveryService
    {
        public int Calls { get; private set; }
        public Task<AcademicDiscoveryBatch> DiscoverAsync(AcademicDiscoveryQuery query, CancellationToken cancellationToken = default)
        {
            Calls++;
            query.Allowance!.Take();
            var article = new CatalogRecord
            {
                ProviderKey = "works", ProviderWorkId = "first", Doi = "10.5555/article", Title = "Published study",
                SourceType = "journal_article", Abstract = "An actual catalog abstract.", AccessLevel = CatalogAccess.FullTextIndicated,
            };
            var book = new CatalogRecord
            {
                ProviderKey = "books", ProviderWorkId = "edition", Isbn13 = "9781234567897", Title = "A monograph",
                SourceType = "book", PublisherDescription = "Advertising copy", AccessLevel = CatalogAccess.FullTextIndicated,
            };
            return Task.FromResult(new AcademicDiscoveryBatch
            {
                Sources = [article, article with { Doi = "10.5555/second", ProviderWorkId = "second" }, book],
                ProviderOutcomes = [new() { ProviderKey = "works", Status = AcademicProviderOutcomeStatus.Ok }],
            });
        }
    }

    [Fact]
    public async Task A_daily_limit_prevents_retries_and_other_searches_before_reset()
    {
        var options = AcademicFixture.Defaults();
        var handler = new ScriptedHandler((_, _) => AcademicFixture.Json("""{"reason":"daily_budget"}""", HttpStatusCode.TooManyRequests));
        var gateway = new AcademicHttpGateway(AcademicFixture.Client(handler), options);
        var endpoint = new Uri("https://api.openalex.org/works");
        await Assert.ThrowsAsync<AcademicSourceRateLimitedException>(() => gateway.GetJsonAsync(endpoint, default));
        var other = new AcademicHttpGateway(AcademicFixture.Client(handler), options);
        await Assert.ThrowsAsync<AcademicSourceRateLimitedException>(() => other.GetJsonAsync(endpoint, default));
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Later_page_failure_or_call_limit_retains_page_one_and_reports_partial(bool allowanceExhausted)
    {
        var options = AcademicFixture.Wrapped(AcademicFixture.Defaults(o => { o.MaxPerPage = 1; o.MaxPages = 2; o.MaxAttempts = 1; }));
        var handler = new ScriptedHandler((_, call) => call == 1
            ? AcademicFixture.Json("""{"results":[{"id":"W1","title":"Previously obtained record","type":"article"}]}""")
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var alex = new OpenAlexWorksAdapter(AcademicFixture.Client(handler), options, AcademicFixture.Logger<OpenAlexWorksAdapter>());
        var discovery = new AcademicSourceDiscoveryService([alex], [], [], options, AcademicFixture.Logger<AcademicSourceDiscoveryService>());
        var allowance = new AcademicSearchAllowance(allowanceExhausted ? 1 : 2);
        var batch = await discovery.DiscoverAsync(new AcademicDiscoveryQuery { SearchTerm = "topic", MaxResults = 2, Allowance = allowance });
        Assert.Equal("Previously obtained record", Assert.Single(batch.Sources).Title);
        Assert.True(batch.PartialResult);
        Assert.Equal(allowanceExhausted ? 1 : 2, handler.RequestCount);
        Assert.Equal(handler.RequestCount, allowance.Used);
    }
}
