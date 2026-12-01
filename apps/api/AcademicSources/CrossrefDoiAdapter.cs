using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Taslim.Api.AcademicSources;

/// <summary>
/// Bibliographic validation against DOI registration agency metadata. A DOI is reported as
/// registered only when the resolver returns a registration record; unregistered DOIs produce a
/// not-registered result rather than an exception, so callers can reject fabricated citations.
/// Publisher-advertised full-text links are recorded as counts only — Crossref does not certify
/// open access, so this adapter never marks <see cref="AcademicAccessLevel.FullTextIndicated"/>
/// from a bare link entry.
/// </summary>
public sealed class CrossrefDoiAdapter(HttpClient httpClient, IOptions<AcademicSourceDiscoveryOptions> optionsAccessor, ILogger<CrossrefDoiAdapter> logger) : IAcademicDoiValidator, IAcademicWorkSearchProvider
{
    public const string Key = "crossref";
    private static readonly IReadOnlySet<int> NotFound = new HashSet<int> { 404 };

    private readonly AcademicSourceDiscoveryOptions options = optionsAccessor.Value.Normalize();
    private readonly AcademicHttpGateway gateway = new(httpClient, optionsAccessor.Value.Normalize());

    public string ProviderKey => Key;

    public bool IsConfigured => options.Enabled && options.CrossrefEnabled;

    public async Task<IReadOnlyList<AcademicSourceRecord>> SearchWorksAsync(AcademicDiscoveryQuery query, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) throw new AcademicSourceUnavailableException(new AcademicProviderErrorDetails(null, AcademicSourceFailureCategories.Configuration));
        // A registration may advertise links but cannot establish an accessible copy.
        if (string.IsNullOrWhiteSpace(query.SearchTerm) || query.OpenAccessOnly) return [];

        var records = new List<AcademicSourceRecord>();
        var target = Math.Clamp(query.MaxResults, 1, options.MaxResultsPerProvider);
        var offset = 0;
        var dateFilters = new List<string>();
        if (query.YearFrom is int from) dateFilters.Add($"from-pub-date:{from}-01-01");
        if (query.YearTo is int to) dateFilters.Add($"until-pub-date:{to}-12-31");
        for (var page = 0; page < options.MaxPages && records.Count < target; page++)
        {
            var rows = Math.Min(options.MaxPerPage, target - records.Count);
            var endpoint = AcademicEndpoint.Create(options.CrossrefBaseUrl, "works",
            [
                new("query.bibliographic", query.SearchTerm),
                new("rows", rows.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("filter", dateFilters.Count == 0 ? null : string.Join(',', dateFilters)),
            ]);
            try
            {
                var response = await gateway.GetJsonAsync(endpoint, cancellationToken, allowance: query.Allowance);
                if (response.Root.ValueKind != JsonValueKind.Object || !response.Root.TryGetProperty("message", out var message)
                    || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("items", out var items)
                    || items.ValueKind != JsonValueKind.Array)
                    throw new AcademicSourceMalformedException(new AcademicProviderErrorDetails(response.StatusCode, AcademicSourceFailureCategories.Malformed));
                foreach (var item in items.EnumerateArray().Take(rows))
                {
                    var doi = AcademicSourceIdentity.NormalizeDoi(ReadString(item, "DOI"));
                    var path = doi is null ? null : AcademicSourceIdentity.ToPathSafeDoi(doi);
                    if (path is not null && !string.IsNullOrWhiteSpace(ReadFirstString(item, "title") ?? ReadFirstString(item, "subtitle")) &&
                        (string.IsNullOrWhiteSpace(query.Language) || string.Equals(query.Language, ReadString(item, "language"), StringComparison.OrdinalIgnoreCase)))
                        records.Add(MapRegistration(item, path));
                }
                var scanned = Math.Min(rows, items.GetArrayLength());
                offset += scanned;
                var hasMore = TryInt(message, "total-results") is int total ? offset < total : scanned == rows;
                if (!hasMore) return records;
                if (scanned == 0 || page + 1 == options.MaxPages || records.Count == target)
                    return new AcademicCappedSearchResults(records);
            }
            catch (Exception ex) when (records.Count > 0 && ex is AcademicSourceException or OperationCanceledException)
            {
                throw new AcademicPartialSearchException(records, ex);
            }
        }
        return records;
    }

    public async Task<AcademicDoiValidationResult> ValidateAsync(string doi, CancellationToken cancellationToken = default, AcademicSearchAllowance? allowance = null)
    {
        if (!IsConfigured)
            return new AcademicDoiValidationResult { IsRegistered = false, FailureCategory = AcademicSourceFailureCategories.Configuration };

        var normalized = AcademicSourceIdentity.NormalizeDoi(doi);
        var pathSafe = normalized is null ? null : AcademicSourceIdentity.ToPathSafeDoi(normalized);
        if (pathSafe is null)
            return new AcademicDoiValidationResult { IsRegistered = false, FailureCategory = AcademicSourceFailureCategories.InvalidIdentifier };

        try
        {
            var endpoint = AcademicEndpoint.Create(options.CrossrefBaseUrl, $"works/{pathSafe}");
            var response = await gateway.GetJsonAsync(endpoint, cancellationToken, NotFound, allowance);
            if (response.StatusCode == 404 || !response.IsSuccess)
                return new AcademicDoiValidationResult { ResolvedDoi = normalized, IsRegistered = false, FailureCategory = AcademicSourceFailureCategories.NotFound };
            if (!response.Root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
                AcademicSourceIdentity.NormalizeDoi(ReadString(message, "DOI")) != normalized)
            {
                logger.LogWarning("DOI metadata response carried no registration record. HttpStatus={HttpStatus}; FailureCategory=malformed", response.StatusCode);
                return new AcademicDoiValidationResult { ResolvedDoi = normalized, IsRegistered = false, FailureCategory = AcademicSourceFailureCategories.Malformed };
            }
            return new AcademicDoiValidationResult
            {
                ResolvedDoi = normalized,
                IsRegistered = true,
                Source = MapRegistration(message, pathSafe),
            };
        }
        catch (AcademicSourceException exception)
        {
            return new AcademicDoiValidationResult { IsRegistered = false, FailureCategory = exception.Details?.FailureCategory ?? AcademicSourceFailureCategories.Transient };
        }
    }

    internal AcademicSourceRecord MapRegistration(JsonElement message, string pathSafeDoi)
    {
        var registeredDoi = ReadString(message, "DOI") ?? pathSafeDoi;
        var title = ReadFirstString(message, "title") ?? ReadFirstString(message, "subtitle");
        var authors = ReadAuthors(message);
        var abstractText = ReadString(message, "abstract") is { } raw ? AcademicText.Trim(AcademicText.StripXmlTags(raw) ?? string.Empty, options.MaxAbstractCharacters) : null;
        var type = ReadString(message, "type");

        string? isbn13 = null, isbn10 = null;
        if (message.TryGetProperty("identifier", out var identifiers) && identifiers.ValueKind == JsonValueKind.Array)
        {
            foreach (var identifier in identifiers.EnumerateArray())
            {
                var kind = ReadString(identifier, "type");
                var value = ReadString(identifier, "ID");
                if (!string.Equals(kind, "isbn", StringComparison.OrdinalIgnoreCase) || value is null) continue;
                isbn13 ??= AcademicSourceIdentity.ToIsbn13(value);
                isbn10 ??= AcademicSourceIdentity.NormalizeIsbn(value)?.Length == 10 ? AcademicSourceIdentity.NormalizeIsbn(value) : AcademicSourceIdentity.ToIsbn10(value);
            }
        }
        if (isbn13 is null && (message.TryGetProperty("ISBN", out var isbnList) || message.TryGetProperty("isbn", out isbnList)) && isbnList.ValueKind == JsonValueKind.Array)
            isbn13 = isbnList.EnumerateArray().Select(element => element.ValueKind == JsonValueKind.String ? AcademicSourceIdentity.ToIsbn13(element.GetString()) : null).FirstOrDefault(value => value is not null);
        if (isbn10 is null && isbn13 is not null) isbn10 = AcademicSourceIdentity.ToIsbn10(isbn13);

        var resourceLinks = message.TryGetProperty("link", out var links) && links.ValueKind == JsonValueKind.Array ? links.GetArrayLength() : 0;
        var licenseCount = message.TryGetProperty("license", out var licenses) && licenses.ValueKind == JsonValueKind.Array ? licenses.GetArrayLength() : 0;
        var versionTerms = licenseCount == 0 ? [] : licenses.EnumerateArray()
            .Where(license => ReadString(license, "content-version") == "vor").ToArray();
        string? publicationLicense = null;
        if (versionTerms.Length == 1)
        {
            var term = versionTerms[0];
            var effective = term.TryGetProperty("start", out var start) ? ReadString(start, "date-time") : null;
            if (effective is null || DateTimeOffset.TryParse(effective, out var date) && date <= DateTimeOffset.UtcNow)
                publicationLicense = AcademicCatalogLicense.Describe(ReadString(term, "URL"));
        }
        var safeMetadata = new Dictionary<string, object?>
        {
            ["registeredDoi"] = registeredDoi,
            ["publisherType"] = type,
            ["referenceCount"] = TryInt(message, "reference-count"),
            ["resourceLinksAdvertised"] = resourceLinks,
            ["licenseCount"] = licenseCount,
        };

        return new AcademicSourceRecord
        {
            ProviderKey = Key,
            ProviderWorkId = registeredDoi,
            Doi = AcademicSourceIdentity.NormalizeDoi(registeredDoi),
            CatalogLicenseNote = publicationLicense,
            Isbn13 = isbn13,
            Isbn10 = isbn10,
            Title = AcademicText.Trim(string.IsNullOrWhiteSpace(title) ? registeredDoi : title!, options.MaxTitleCharacters),
            Authors = authors.Select(author => author.Display).ToArray(),
            AuthorByline = authors.Count > 0 ? authors : null,
            Publisher = ReadString(message, "publisher") is { } publisher ? AcademicText.Trim(publisher, 300) : null,
            PublicationYear = ReadYear(message),
            SourceType = MapType(type),
            Language = ReadString(message, "language"),
            ContainerTitle = ReadFirstString(message, "container-title") is { } container ? AcademicText.Trim(container, options.MaxTitleCharacters) : null,
            Volume = ReadString(message, "volume"),
            Issue = ReadString(message, "issue"),
            PageRange = AcademicSourceIdentity.NormalizePageRange(ReadString(message, "page"), ReadArticleNumber(message)),
            CitationCount = TryInt(message, "is-referenced-by-count"),
            Abstract = string.IsNullOrWhiteSpace(abstractText) ? null : abstractText,
            LandingUrl = $"https://doi.org/{pathSafeDoi}",
            FullTextUrl = null,
            AccessLevel = string.IsNullOrWhiteSpace(abstractText) ? AcademicAccessLevel.Metadata : AcademicAccessLevel.Abstract,
            SafeMetadataJson = AcademicText.BoundedSerialize(safeMetadata),
        };
    }

    private static string? ReadArticleNumber(JsonElement message)
    {
        if (!message.TryGetProperty("article-number", out var number)) return null;
        return number.ValueKind switch
        {
            JsonValueKind.String => number.GetString(),
            JsonValueKind.Number when number.TryGetInt64(out var value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    private static IReadOnlyList<AcademicByline> ReadAuthors(JsonElement message)
    {
        var authors = new List<AcademicByline>();
        if (!message.TryGetProperty("author", out var list) || list.ValueKind != JsonValueKind.Array) return authors;
        foreach (var author in list.EnumerateArray())
        {
            var family = ReadString(author, "family")?.Trim();
            var given = ReadString(author, "given")?.Trim();
            var literal = ReadString(author, "name")?.Trim();
            if (!string.IsNullOrWhiteSpace(family))
                authors.Add(new(string.IsNullOrWhiteSpace(given) ? family : $"{given} {family}", family,
                    string.IsNullOrWhiteSpace(given) ? null : given));
            else if (!string.IsNullOrWhiteSpace(literal))
                authors.Add(new(literal));
            else if (!string.IsNullOrWhiteSpace(given))
                authors.Add(new(given));
        }
        return authors;
    }

    private static int? ReadYear(JsonElement message)
    {
        foreach (var property in new[] { "issued", "published", "published-print", "published-online" })
        {
            if (message.TryGetProperty(property, out var date) && date.ValueKind == JsonValueKind.Object
                && date.TryGetProperty("date-parts", out var parts) && parts.ValueKind == JsonValueKind.Array
                && parts.GetArrayLength() > 0)
            {
                var first = parts[0];
                if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0 && first[0].ValueKind == JsonValueKind.Number
                    && first[0].TryGetInt32(out var year) && year >= 1000 && year <= 9999)
                    return year;
            }
        }
        return null;
    }

    private static string MapType(string? providerType) => providerType switch
    {
        "journal-article" => AcademicSourceTypes.JournalArticle,
        "book-chapter" or "book-section" => AcademicSourceTypes.BookChapter,
        "book" or "monograph" or "edited-book" or "reference-book" => AcademicSourceTypes.Book,
        "proceedings" or "proceedings-article" => AcademicSourceTypes.ConferencePaper,
        "report" => AcademicSourceTypes.Report,
        "posted-content" => AcademicSourceTypes.Preprint,
        "dataset" => AcademicSourceTypes.Dataset,
        "component" => AcademicSourceTypes.Component,
        "dissertation" => AcademicSourceTypes.Thesis,
        null or "" => AcademicSourceTypes.Unknown,
        _ => AcademicSourceTypes.Other,
    };

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadFirstString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0) return null;
        return array[0].ValueKind == JsonValueKind.String ? array[0].GetString() : null;
    }

    private static int? TryInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;
}
