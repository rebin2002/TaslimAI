using System.Net;
using Taslim.Api.AcademicSources;
using Xunit;

namespace Taslim.Api.Tests.AcademicSources;

public sealed class CrossrefDoiAdapterTests
{
    private static (CrossrefDoiAdapter adapter, ScriptedHandler handler) Create(
        Func<HttpRequestMessage, int, HttpResponseMessage> script,
        Action<AcademicSourceDiscoveryOptions>? configure = null)
    {
        var handler = new ScriptedHandler(script);
        var options = AcademicFixture.Defaults(configure);
        var adapter = new CrossrefDoiAdapter(AcademicFixture.Client(handler), AcademicFixture.Wrapped(options), AcademicFixture.Logger<CrossrefDoiAdapter>());
        return (adapter, handler);
    }

    [Fact]
    public async Task Bibliographic_search_encodes_terms_and_filters_and_only_returns_deposited_content()
    {
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json("""
            { "message": { "total-results": 4, "items": [
                { "DOI":"10.5555/article", "type":"journal-article", "title":["Evidence and strategy"],
                  "language":"en", "abstract":"<jats:p>Only the deposited abstract.</jats:p>",
                  "published":{"date-parts":[[2023]]}, "link":[{"URL":"https://example.org/article.pdf"}] },
                { "DOI":"10.5555/book", "type":"monograph", "title":["Market access"], "language":"en",
                  "ISBN":["9780306406157"], "created":{"date-parts":[[2025]]} },
                { "DOI":"invalid", "title":["Unverifiable record"] },
                { "DOI":"10.5555/other", "title":["Other-language record"], "language":"de" }
            ] } }
            """));
        var records = await adapter.SearchWorksAsync(new AcademicDiscoveryQuery
        {
            SearchTerm = "policy & regulation", YearFrom = 2010, YearTo = 2023, Language = "en", MaxResults = 5,
        });
        Assert.Equal(1, handler.RequestCount);
        var uri = handler.LastRequest.RequestUri!;
        Assert.Equal("/works", uri.AbsolutePath);
        var args = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal("policy & regulation", args["query.bibliographic"].ToString());
        Assert.Equal("from-pub-date:2010-01-01,until-pub-date:2023-12-31", args["filter"].ToString());
        Assert.Collection(records, article =>
        {
            Assert.Equal("10.5555/article", article.Doi);
            Assert.Equal(AcademicAccessLevel.Abstract, article.AccessLevel);
            Assert.Equal("Only the deposited abstract.", article.Abstract);
            Assert.Null(article.FullTextUrl);
            Assert.Equal(2023, article.PublicationYear);
        }, book =>
        {
            Assert.Equal(AcademicSourceTypes.Book, book.SourceType);
            Assert.Equal("9780306406157", book.Isbn13);
            Assert.Null(book.PublicationYear);
            Assert.Equal(AcademicAccessLevel.Metadata, book.AccessLevel);
        });
    }

    [Fact]
    public async Task Bibliographic_search_keeps_first_page_and_honors_shared_call_allowance()
    {
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json("""
            {"message":{"total-results":3,"items":[{"DOI":"10.5555/kept","title":["First result"]}]}}
            """), options => { options.MaxPerPage = 1; options.MaxPages = 3; });
        var query = new AcademicDiscoveryQuery { SearchTerm = "market access", MaxResults = 3, Allowance = new AcademicSearchAllowance(1) };
        var partial = await Assert.ThrowsAsync<AcademicPartialSearchException>(() => adapter.SearchWorksAsync(query));
        Assert.Equal("10.5555/kept", Assert.Single(partial.Records).Doi);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData("en", 1)]
    [InlineData("ar", 0)]
    public async Task Bibliographic_discovery_reports_the_raw_page_cap_when_filtering_skips_some_or_all_rows(string language, int expectedCount)
    {
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json("""
            {"message":{"total-results":15,"items":[
                {"DOI":"10.5555/en","title":["English result"],"language":"en"},
                {"DOI":"invalid","title":["No usable identifier"]}]}}
            """), options => { options.MaxPerPage = 2; options.MaxPages = 1; });
        var options = AcademicFixture.Defaults(o => { o.MaxPerPage = 2; o.MaxPages = 1; });
        var service = new AcademicSourceDiscoveryService([adapter], [], [], AcademicFixture.Wrapped(options), AcademicFixture.Logger<AcademicSourceDiscoveryService>());
        var result = await service.DiscoverAsync(new AcademicDiscoveryQuery { SearchTerm = "policy", Language = language, MaxResults = 2 });
        Assert.Equal(expectedCount, result.Sources.Count);
        Assert.True(result.ResultCapped);
        Assert.True(Assert.Single(result.ProviderOutcomes).Truncated);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Registered_doi_yields_verified_bibliographic_record_without_full_text_claim()
    {
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle));
        var result = await adapter.ValidateAsync("https://doi.org/10.1016/J.KNR.2021.02.003");

        Assert.True(result.IsRegistered);
        Assert.Equal("10.1016/j.knr.2021.02.003", result.ResolvedDoi);
        var source = result.Source!;
        Assert.Equal("crossref", source.ProviderKey);
        Assert.Equal("10.1016/j.knr.2021.02.003", source.Doi);
        Assert.Equal("Pharmaceutical market access in the Kurdistan Region of Iraq", source.Title);
        Assert.Equal(["Dara Rahman", "Shilan Karim"], source.Authors);
        Assert.Equal([new AcademicByline("Dara Rahman", "Rahman", "Dara"),
            new AcademicByline("Shilan Karim", "Karim", "Shilan")], source.AuthorByline!.ToArray());
        Assert.Equal("Kurdish Health Policy Review", source.ContainerTitle);
        Assert.Equal("Example Academic Press", source.Publisher);
        Assert.Equal(2021, source.PublicationYear);
        Assert.Equal("12", source.Volume);
        Assert.Equal("4", source.Issue);
        Assert.Equal("110-128", source.PageRange);
        Assert.Equal(AcademicSourceTypes.JournalArticle, source.SourceType);
        Assert.Equal(21, source.CitationCount);
        // A publisher link alone never becomes a full-text claim; only the JATS abstract raises
        // the marker, and the tags are stripped from the stored text.
        Assert.Equal(AcademicAccessLevel.Abstract, source.AccessLevel);
        Assert.Null(source.FullTextUrl);
        Assert.Equal("Aims to assess registration delays for essential medicines.", source.Abstract);
        Assert.Equal("https://doi.org/10.1016/j.knr.2021.02.003", source.LandingUrl);
        Assert.Contains("resourceLinksAdvertised\":1", source.SafeMetadataJson);
        Assert.Contains("referenceCount\":38", source.SafeMetadataJson);

        var url = handler.LastRequest.RequestUri!;
        Assert.Equal("api.crossref.org", url.Host);
        Assert.Equal("/works/10.1016/j.knr.2021.02.003", url.AbsolutePath);
    }

    [Fact]
    public async Task A_different_registration_cannot_replace_publication_metadata_and_an_entire_ordered_publisher_byline_is_retained()
    {
        var (different, _) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle));
        var mismatch = await different.ValidateAsync("10.5555/different-work");
        Assert.False(mismatch.IsRegistered);
        Assert.Null(mismatch.Source);

        var authors = Enumerable.Range(1, 58).Select(i => new { given = $"Given{i}", family = $"de Family{i}" });
        var payload = System.Text.Json.JsonSerializer.Serialize(new { message = new { DOI = "10.5555/ordered", author = authors } });
        var (adapter, _) = Create((_, _) => AcademicFixture.Json(payload));
        var source = (await adapter.ValidateAsync("10.5555/ordered")).Source!;
        Assert.Equal(58, source.Authors.Count);
        Assert.Equal(new AcademicByline("Given58 de Family58", "de Family58", "Given58"), source.AuthorByline![57]);
        Assert.Equal(source.AuthorByline.Select(author => author.Display), source.Authors);
    }

    [Fact]
    public async Task Unregistered_doi_is_reported_not_registered_instead_of_throwing()
    {
        var (adapter, _) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.NotFound, HttpStatusCode.NotFound));
        var result = await adapter.ValidateAsync("10.9999/nonexistent.12345");
        Assert.False(result.IsRegistered);
        Assert.Equal("not_found", result.FailureCategory);
        Assert.Null(result.Source);
    }

    [Fact]
    public async Task Invalid_doi_syntax_never_reaches_the_network()
    {
        foreach (var bad in new[] { "not-a-doi", "10.12/short", "https://example.org/10.1234/x", "10.1234567", "" })
        {
            var (adapter, handler) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle));
            var result = await adapter.ValidateAsync(bad);
            Assert.False(result.IsRegistered);
            Assert.Equal("invalid_identifier", result.FailureCategory);
            Assert.Equal(0, handler.RequestCount);
        }
    }

    [Fact]
    public async Task Hostile_doi_suffix_cannot_escape_the_works_endpoint()
    {
        // Path traversal markers are refused outright: they would collapse into a different API route.
        var (refusal, refusalHandler) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle));
        var hostile = await refusal.ValidateAsync("10.1234/../admin?dump=1#frag");
        Assert.False(hostile.IsRegistered);
        Assert.Equal("invalid_identifier", hostile.FailureCategory);
        Assert.Equal(0, refusalHandler.RequestCount);

        // Query and fragment delimiters inside a legitimate suffix are percent-encoded so the
        // request cannot grow a query string or fragment of its own.
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle));
        await adapter.ValidateAsync("10.1234/a?b=c#d");
        var url = handler.LastRequest.RequestUri!;
        Assert.Equal("/works/10.1234/a%3fb=c%23d", url.AbsolutePath);
        Assert.Empty(url.Query);
        Assert.Empty(url.Fragment);
    }

    [Fact]
    public async Task Book_registration_carries_verified_isbn_pair()
    {
        var (adapter, _) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredBook));
        var result = await adapter.ValidateAsync("10.1007/978-3-030-50000-0");
        Assert.True(result.IsRegistered);
        var source = result.Source!;
        Assert.Equal("9783030500009", source.Isbn13);
        Assert.Equal(AcademicSourceTypes.Book, source.SourceType);
        Assert.Equal("Institute of Health Economics", Assert.Single(source.Authors));
        Assert.Equal(new AcademicByline("Institute of Health Economics"), Assert.Single(source.AuthorByline!));
        Assert.Equal(AcademicAccessLevel.Metadata, source.AccessLevel);
    }

    [Theory]
    [InlineData(null, "54", "54")]
    [InlineData("54-54", null, "54")]
    [InlineData("e54 – e54", null, "e54")]
    [InlineData("vp", "e125", "e125")]
    [InlineData("37–50", "e125", "37–50")]
    public async Task Records_use_a_single_article_locator_or_the_actual_page_span(string? page, string? article, string expected)
    {
        const string doi = "10.3390/jmahp13040054";
        var fields = new Dictionary<string, object?> { ["DOI"] = doi, ["page"] = page, ["article-number"] = article };
        var payload = System.Text.Json.JsonSerializer.Serialize(new { message = fields });
        var (adapter, _) = Create((_, _) => AcademicFixture.Json(payload));
        Assert.Equal(expected, (await adapter.ValidateAsync(doi)).Source!.PageRange);
    }

    [Fact]
    public async Task Electronic_article_number_is_not_reported_as_false_page_range_data_loss()
    {
        var (adapter, _) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredElectronicArticle));
        var result = await adapter.ValidateAsync("10.2139/ssrn.3800000");
        var source = result.Source!;
        // Crossref literally printed "vp" as the page field. It is kept verbatim and never
        // converted into numeric pages; the access level stays metadata-only.
        Assert.Equal("vp", source.PageRange);
        Assert.Equal(AcademicAccessLevel.Metadata, source.AccessLevel);
        Assert.Null(source.Abstract);
    }

    [Fact]
    public async Task Provider_rate_limit_is_categorized_safely_in_the_result()
    {
        var (adapter, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        });
        var result = await adapter.ValidateAsync("10.1234/x");
        Assert.False(result.IsRegistered);
        Assert.Equal("rate_limited", result.FailureCategory);
    }

    [Fact]
    public async Task Malformed_success_payload_is_not_reported_as_registered()
    {
        var (adapter, _) = Create((_, _) => AcademicFixture.Json("{\"status\":\"ok\"}"));
        var result = await adapter.ValidateAsync("10.1234/x");
        Assert.False(result.IsRegistered);
        Assert.Equal("malformed", result.FailureCategory);
    }

    [Fact]
    public async Task Disabled_switch_skips_lookups_without_traffic()
    {
        var (adapter, handler) = Create((_, _) => AcademicFixture.Json(CrossrefFixtures.RegisteredArticle), options => options.CrossrefEnabled = false);
        Assert.False(adapter.IsConfigured);
        var result = await adapter.ValidateAsync("10.1234/x");
        Assert.False(result.IsRegistered);
        Assert.Equal("configuration", result.FailureCategory);
        Assert.Equal(0, handler.RequestCount);
    }
}
