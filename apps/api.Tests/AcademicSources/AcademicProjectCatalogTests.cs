using System.Net;
using Microsoft.AspNetCore.DataProtection;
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

    [Theory]
    [InlineData("Pharmaceutical market access in the Kurdistan Region of Iraq", AcademicWorkflow.AcademicAccessLevel.Abstract)]
    [InlineData("Essential medicines lists in fragile regulatory systems", AcademicWorkflow.AcademicAccessLevel.MetadataOnly)]
    public async Task The_reviewed_match_survives_provider_outage_and_cannot_be_reused_outside_its_selection(string title,
        AcademicWorkflow.AcademicAccessLevel accessLevel)
    {
        var keys = new EphemeralDataProtectionProvider();
        var http = new ScriptedHandler((_, count) => count == 1 ? AcademicFixture.Json(OpenAlexFixtures.SearchPage)
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var catalog = Catalog(http, keys);
        var selection = new AcademicCatalogSelection(Guid.NewGuid(), Guid.NewGuid(), 8, title);
        var lookup = await catalog.LookupAsync(title, default);
        var article = Assert.Single(lookup.Candidates);
        var token = Assert.IsType<string>(catalog.ConfirmableMatch(selection, lookup, article));

        // A second API instance sharing the same keys can accept this record even if every
        // catalog is now offline. Project, owner, selected work, query and revision must agree.
        var replica = Catalog(http, keys);
        var confirmed = Assert.IsType<AcademicWorkflow.AcademicSourceRecord>(replica.ReadMatch(selection, article.SourceId, token));
        Assert.Equal(article.IdentifierValue, confirmed.IdentifierValue);
        Assert.Equal(article.AbstractText, confirmed.AbstractText);
        Assert.Equal(accessLevel, confirmed.AccessLevel);
        Assert.Null(replica.ReadMatch(selection with { ProjectId = Guid.NewGuid() }, article.SourceId, token));
        Assert.Null(replica.ReadMatch(selection with { OwnerId = Guid.NewGuid() }, article.SourceId, token));
        Assert.Null(replica.ReadMatch(selection with { Revision = 9 }, article.SourceId, token));
        Assert.Null(replica.ReadMatch(selection with { Query = "different query" }, article.SourceId, token));
        Assert.Null(replica.ReadMatch(selection, "S000000000000", token));
        Assert.Null(replica.ReadMatch(selection, article.SourceId, "invalid"));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_changed_local_status_register_or_expired_confirmation_requires_a_new_lookup()
    {
        var register = Path.GetTempFileName();
        try
        {
            File.WriteAllText(register, "Record ID,OriginalPaperDOI,RetractionDOI,RetractionDate,RetractionNature\n");
            var http = new ScriptedHandler((_, _) => AcademicFixture.Json(OpenAlexFixtures.SearchPage));
            var keys = new EphemeralDataProtectionProvider();
            var catalog = Catalog(http, keys, register);
            var selection = new AcademicCatalogSelection(Guid.NewGuid(), Guid.NewGuid(), 8, "10.1016/j.kr.2021.02.003");
            var lookup = await catalog.LookupAsync(selection.Query, default);
            var source = Assert.Single(lookup.Candidates);
            var token = Assert.IsType<string>(catalog.ConfirmableMatch(selection, lookup, source));
            var protector = keys.CreateProtector("Taslim.AcademicCatalogSelection.v1", selection.ProjectId.ToString("N"),
                selection.OwnerId.ToString("N"), "8", selection.Query, source.SourceId).ToTimeLimitedDataProtector();
            var expired = protector.Protect(protector.Unprotect(token), DateTimeOffset.UtcNow.AddSeconds(-1));
            Assert.Null(catalog.ReadMatch(selection, source.SourceId, expired));

            File.AppendAllText(register, "1,10.1016/j.kr.2021.02.003,,2023-10-01,Retraction\n");
            Assert.Null(catalog.ReadMatch(selection, source.SourceId, token));
            Assert.True(Assert.Single((await catalog.LookupAsync(selection.Query, default)).Candidates).IsRetracted);
        }
        finally
        {
            File.Delete(register);
        }
    }

    private static AcademicProjectCatalog Catalog(ScriptedHandler http, IDataProtectionProvider? keys = null, string? register = null)
    {
        var options = AcademicFixture.Wrapped(AcademicFixture.Defaults(o =>
        {
            o.CrossrefEnabled = false;
            o.OpenLibraryEnabled = false;
            o.MaxAttempts = 1;
            o.RetractionWatchCsvPath = register;
        }));
        var works = new OpenAlexWorksAdapter(AcademicFixture.Client(http), options, AcademicFixture.Logger<OpenAlexWorksAdapter>());
        var discovery = new AcademicSourceDiscoveryService([works], [], [], options, AcademicFixture.Logger<AcademicSourceDiscoveryService>());
        return new AcademicProjectCatalog(discovery, options, new AcademicRetractionRegistry(options), keys ?? new EphemeralDataProtectionProvider());
    }
}
