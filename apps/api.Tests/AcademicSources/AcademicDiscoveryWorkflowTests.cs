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
        var request = AcademicWorkflowFixtures.Request("search-slice") with { MaxDiscoverySources = 2 };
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
        Assert.Equal(1, catalog.Calls); // The three catalog specifications share a term.
        Assert.Equal(1, outcome.Usage.ProviderCalls);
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
