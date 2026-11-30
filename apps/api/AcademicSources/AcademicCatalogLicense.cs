namespace Taslim.Api.AcademicSources;

/// <summary>Describes a catalog's license declaration for the same location only. Never infers reuse from availability.</summary>
internal static class AcademicCatalogLicense
{
    private static readonly string[] Supported = ["by", "by-sa", "by-nd", "by-nc", "by-nc-sa", "by-nc-nd"];

    public static string? Describe(string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return null;
        var slug = declared.Trim().ToLowerInvariant();
        if (slug.StartsWith("cc-", StringComparison.Ordinal) && Supported.Contains(slug[3..]))
            return $"The catalog labels this location CC {slug[3..].ToUpperInvariant()}. Confirm the version, attribution and item-specific exclusions at the source before reuse.";
        if (!Uri.TryCreate(declared.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || url.Host is not ("creativecommons.org" or "www.creativecommons.org") ||
            !url.IsDefaultPort || url.UserInfo.Length != 0) return null;
        var segments = url.AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 3 || segments[0] != "licenses" || !Supported.Contains(segments[1]) ||
            segments[2] is not ("1.0" or "2.0" or "2.5" or "3.0" or "4.0")) return null;
        var canonical = $"https://creativecommons.org/licenses/{segments[1]}/{segments[2]}/";
        return $"The catalog lists CC {segments[1].ToUpperInvariant()} {segments[2]} for this location ({canonical}). Credit the creators, link the license and indicate changes. Check its restrictions and any item-specific exclusions before reuse.";
    }
}
