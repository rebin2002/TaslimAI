using System.Net;
using Taslim.Api.AcademicIntegration;
using Taslim.Api.AcademicSources;
using Taslim.Api.AcademicWorkflow;
using Xunit;

namespace Taslim.Api.Tests.AcademicSources;

public sealed class AcademicProjectCatalogTests
{
    [Fact]
    public async Task Resolves_only_the_requested_doi_even_when_a_catalog_returns_an_unrelated_work()
    {
        var http = new ScriptedHandler((_, _) => AcademicFixture.Json(OpenAlexFixtures.SearchPage));
        var catalog = Catalog(http);
        var (candidates, _, unavailable) = await catalog.LookupAsync("https://doi.org/10.1016/J.KR.2021.02.003", default);
        Assert.False(unavailable);
        var article = Assert.Single(candidates);
        Assert.Equal("10.1016/j.kr.2021.02.003", article.IdentifierValue);
        Assert.Equal(AcademicWorkflow.AcademicAccessLevel.Abstract, article.AccessLevel);
        Assert.Contains("market", article.AbstractText);
        var request = AcademicFixture.Query(http.LastRequest);
        Assert.Equal("doi:https://doi.org/10.1016/j.kr.2021.02.003", request["filter"]);
        Assert.DoesNotContain("search", request.Keys);

        var (byTitle, _, _) = await catalog.LookupAsync("Pharmaceutical market-access in the Kurdistan Region of Iraq.", default);
        Assert.Equal(article.SourceId, Assert.Single(byTitle).SourceId);
        var (shortTitle, _, noService) = await catalog.LookupAsync("market access", default);
        Assert.False(noService);
        Assert.Empty(shortTitle);
    }

    [Fact]
    public async Task Distinguishes_an_unavailable_catalog_from_an_exact_search_with_no_match()
    {
        var http = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var (candidates, _, unavailable) = await Catalog(http).LookupAsync("Example title", default);
        Assert.Empty(candidates);
        Assert.True(unavailable);
    }

    private static AcademicProjectCatalog Catalog(ScriptedHandler http)
    {
        var options = AcademicFixture.Wrapped(AcademicFixture.Defaults(o =>
        {
            o.CrossrefEnabled = false;
            o.OpenLibraryEnabled = false;
            o.MaxAttempts = 1;
        }));
        var works = new OpenAlexWorksAdapter(AcademicFixture.Client(http), options, AcademicFixture.Logger<OpenAlexWorksAdapter>());
        var discovery = new AcademicSourceDiscoveryService([works], [], [], options, AcademicFixture.Logger<AcademicSourceDiscoveryService>());
        return new AcademicProjectCatalog(discovery, options, new AcademicRetractionRegistry(options));
    }
}
