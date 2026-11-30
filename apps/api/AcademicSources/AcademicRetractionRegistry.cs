using System.Globalization;
using Microsoft.Extensions.Options;
using Microsoft.VisualBasic.FileIO;
using Taslim.Api.AcademicEvidence.Domain;

namespace Taslim.Api.AcademicSources;

/// <summary>Indexes a deployment-supplied Crossref Retraction Watch CSV. A missing match is never a certification.</summary>
public sealed class AcademicRetractionRegistry(IOptions<AcademicSourceDiscoveryOptions> options)
{
    private readonly object gate = new();
    private RegistryIndex? cache;

    public RegistryIndex? Current()
    {
        var path = options.Value.RetractionWatchCsvPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 268_435_456)
            throw new InvalidDataException("The scholarly status index is unavailable.");
        lock (gate)
        {
            if (cache is { } prior && prior.ModifiedAtUtc == file.LastWriteTimeUtc && prior.Length == file.Length)
                return prior;
            // Replace the mounted file atomically during updates. A partially readable update must
            // never be accepted as an empty set of notices.
            var fresh = RegistryIndex.Load(file);
            file.Refresh();
            if (file.LastWriteTimeUtc != fresh.ModifiedAtUtc || file.Length != fresh.Length)
                throw new InvalidDataException("The scholarly status index changed while being read.");
            cache = fresh;
            return cache;
        }
    }

    public sealed class RegistryIndex
    {
        private readonly Dictionary<string, List<RegistryRow>> entries = new(StringComparer.Ordinal);
        public DateTime ModifiedAtUtc { get; private init; }
        public long Length { get; private init; }

        internal static RegistryIndex Load(FileInfo file)
        {
            var index = new RegistryIndex { ModifiedAtUtc = file.LastWriteTimeUtc, Length = file.Length };
            using var parser = new TextFieldParser(file.OpenRead())
            {
                TextFieldType = FieldType.Delimited,
                HasFieldsEnclosedInQuotes = true,
                TrimWhiteSpace = true,
            };
            parser.SetDelimiters(",");
            var header = parser.ReadFields() ?? throw new InvalidDataException("Missing status index header.");
            int Column(string name)
            {
                var col = Array.FindIndex(header, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
                return col >= 0 ? col : throw new InvalidDataException("Incomplete status index schema.");
            }

            var target = Column("OriginalPaperDOI");
            var kind = Column("RetractionNature");
            var notice = Column("RetractionDOI");
            var date = Column("RetractionDate");
            var key = Column("Record ID");
            var minLength = new[] { target, kind, notice, date, key }.Max() + 1;
            while (!parser.EndOfData)
            {
                var row = parser.ReadFields();
                if (row is null || row.Length < minLength)
                    throw new InvalidDataException("Incomplete row in the scholarly status index.");
                var doi = AcademicSourceIdentity.NormalizeDoi(row[target]);
                if (doi is null) continue;
                var type = row[kind].ToLowerInvariant() switch
                {
                    "retraction" => RegistryChange.Retraction,
                    "expression of concern" => RegistryChange.Concern,
                    "correction" => RegistryChange.Correction,
                    "reinstatement" => RegistryChange.Reinstatement,
                    _ => RegistryChange.Other,
                };
                var id = long.TryParse(row[key], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) ? parsedId : (long?)null;
                var issued = DateTimeOffset.TryParse(row[date], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
                if (!index.entries.TryGetValue(doi, out var rows)) index.entries[doi] = rows = [];
                rows.Add(new RegistryRow(type, AcademicSourceIdentity.NormalizeDoi(row[notice]), issued, id));
            }
            return index;
        }

        public IReadOnlyList<RegistryRow> For(string? originalDoi)
        {
            var doi = AcademicSourceIdentity.NormalizeDoi(originalDoi);
            return doi is not null && entries.TryGetValue(doi, out var rows) ? rows : [];
        }
    }

    public enum RegistryChange { Retraction, Concern, Correction, Reinstatement, Other }

    public sealed record RegistryRow(RegistryChange Change, string? NoticeDoi, DateTimeOffset? Issued, long? RecordId)
    {
        public RetractionNotice? ToNotice(DateTimeOffset checkedAt)
        {
            var kind = Change switch
            {
                RegistryChange.Retraction => RetractionKind.FullRetraction,
                RegistryChange.Concern => RetractionKind.ExpressionOfConcern,
                RegistryChange.Correction => RetractionKind.Correction,
                _ => (RetractionKind?)null,
            };
            if (!kind.HasValue) return null;
            return new RetractionNotice
            {
                Kind = kind.Value,
                NoticeDoi = NoticeDoi,
                NoticeUrl = NoticeDoi is { } doi && AcademicSourceIdentity.ToPathSafeDoi(doi) is { } path ? $"https://doi.org/{path}" : null,
                NotifiedBy = RecordId is { } id ? $"Retraction Watch (Crossref dataset), record {id}" : "Retraction Watch (Crossref dataset)",
                NoticedAtUtc = Issued ?? checkedAt,
                Origin = RetractionNoticeOrigin.Registry,
            };
        }
    }
}
