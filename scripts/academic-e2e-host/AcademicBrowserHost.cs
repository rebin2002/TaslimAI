using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Taslim.Api.AcademicSources;

[assembly: HostingStartup(typeof(AcademicBrowserHost.CatalogStartup))]
namespace AcademicBrowserHost;

// Only the browser-test executable references these fixtures. The release Web/API
// images never reference this project or carry a runtime switch for fake catalogs.
internal static class TestHost
{
    public static async Task Main(string[] args)
    {
        var api = typeof(global::Program).Assembly;
        Environment.SetEnvironmentVariable("ASPNETCORE_APPLICATIONNAME", api.GetName().Name);
        Environment.SetEnvironmentVariable("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", typeof(TestHost).Assembly.GetName().Name);
        var result = api.EntryPoint!.Invoke(null, new object[] { args });
        if (result is Task started) await started;
    }
}

public sealed class CatalogStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
    {
        foreach (var name in new[] { nameof(OpenAlexWorksAdapter), nameof(OpenLibraryBooksAdapter) })
        {
            services.PostConfigure<HttpClientFactoryOptions>(name, options =>
                options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new CatalogTransport()));
        }
    });
}

internal sealed class CatalogTransport : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        var filters = query.GetValueOrDefault("filter").ToString().Split(',');
        const string suppliedTitle = "Industry decisions about pharmaceutical market access";
        const string suppliedDoi = "10.5555/academy-supplied-source";
        const string managementTitle = "A strategic management process: the role of decision-making style and organisational performance";
        const string managementDoi = "10.1108/jwam-10-2022-0074";
        bool Requested(string title, string doi) =>
            string.Equals(query.GetValueOrDefault("search"), title, StringComparison.OrdinalIgnoreCase) ||
            filters.Any(filter => filter.StartsWith("doi:", StringComparison.OrdinalIgnoreCase)
                && filter.EndsWith(doi, StringComparison.OrdinalIgnoreCase));
        var types = filters.Where(filter => filter.StartsWith("type:", StringComparison.Ordinal))
            .SelectMany(filter => filter[5..].Split('|')).ToHashSet(StringComparer.Ordinal);
        var json = (uri.Host, uri.AbsolutePath) switch
        {
            ("api.openalex.org", "/works") when Requested(managementTitle, managementDoi) => """
                {"results":[{"id":"https://openalex.org/W1000000003","doi":"10.1108/jwam-10-2022-0074","title":"A strategic management process: the role of decision-making style and organisational performance","type":"article","primary_location":{"landing_page_url":"https://doi.org/10.1108/jwam-10-2022-0074"},"abstract_inverted_index":{"Synthetic":[0],"abstract":[1],"for":[2],"browser":[3],"acceptance":[4],"only.":[5]}}]}
                """,
            ("api.openalex.org", "/works") when Requested(suppliedTitle, suppliedDoi) => """
                {"results":[{"id":"https://openalex.org/W1000000002","doi":"10.5555/academy-supplied-source","title":"Industry decisions about pharmaceutical market access","publication_year":2021,"type":"article","language":"en","authorships":[{"author":{"display_name":"Fixture Researcher"}}],"primary_location":{"landing_page_url":"https://doi.org/10.5555/academy-supplied-source","source":{"display_name":"Synthetic Management Journal"}},"abstract_inverted_index":{"Market":[0],"access":[1],"teams":[2],"described":[3],"how":[4],"regulatory":[5],"advice":[6],"changed":[7],"their":[8],"launch":[9],"plans.":[10]}}]}
                """,
            ("api.openalex.org", "/works") when types.Contains("book") => """
                {"results":[{"id":"https://openalex.org/W1000000001","doi":"10.5555/academy-e2e-book","title":"Pharmaceutical market access policy handbook","publication_year":2019,"type":"book","language":"en","authorships":[{"author":{"display_name":"Example Editor"}}],"primary_location":{"landing_page_url":"https://doi.org/10.5555/academy-e2e-book"}}]}
                """,
            ("api.openalex.org", "/works") when types.Contains("book-chapter") => """{"results":[]}""",
            ("api.openalex.org", "/works") => """
                {"results":[{"id":"https://openalex.org/W1000000000","doi":"10.5555/academy-e2e-journal","title":"Access to medicines in the study region","publication_year":2020,"type":"article","language":"en","authorships":[{"author":{"display_name":"Example Author"}}],"primary_location":{"landing_page_url":"https://doi.org/10.5555/academy-e2e-journal","source":{"display_name":"Synthetic Policy Journal"}},"abstract_inverted_index":{"Medicine":[0],"availability":[1],"varied":[2],"across":[3],"the":[4],"surveyed":[5],"clinics.":[6]}}]}
                """,
            ("openlibrary.org", "/search.json") => """
                {"docs":[{"key":"/works/OL1000000W","title":"A catalogue guide to pharmaceutical market access","author_name":["Example Editor"],"first_publish_year":2018,"publisher":["Example Press"],"isbn":["9780306406157"],"language":["eng"]}]}
                """,
            _ => throw new InvalidOperationException("Unexpected E2E catalog route.")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }
}
