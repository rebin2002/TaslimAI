using System.Text.Encodings.Web;
using System.Text.Json;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Research;

namespace Taslim.Api.AcademicIntegration;

/// <summary>Projects a verified checkpoint into the existing, creator-private research report format.</summary>
public sealed class AcademicWorkflowReport
{
    // This JSON is persisted and decoded as data. No raw JSON is embedded into HTML.
    private static readonly JsonSerializerOptions ReportJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Guid? OwnerUserId(AcademicWorkflowSnapshot snapshot) =>
        snapshot.CreatedByUserId ?? snapshot.Approvals.LastOrDefault(approval =>
            approval.Kind == AcademicApprovalKind.Plan && approval.Decision == AcademicApprovalDecision.Approved)?.DecidedByUserId;

    public GenerationJob Materialize(AcademicWorkflowSnapshot snapshot)
    {
        if (snapshot.State != AcademicProjectState.Completed || snapshot.Verification?.Passed != true
            || snapshot.Chapters.Count == 0 || snapshot.PendingApproval is not null || OwnerUserId(snapshot) is not Guid owner)
            throw new InvalidOperationException("The academic report requires a completed, verified, approved project.");

        var title = snapshot.Plan?.WorkingTitle ?? snapshot.Request.WorkingTitle ?? snapshot.Request.ResearchQuestion;
        var sections = snapshot.Chapters.Select(chapter => new
        {
            heading = chapter.Heading,
            blocks = chapter.Blocks.Select(block => new
            {
                type = block.Kind == AcademicBlockKind.Bullets ? "bullets" : "paragraph",
                text = block.Text,
                citationIds = block.CitationSourceIds,
            }),
        });
        var result = JsonSerializer.Serialize(new { title, language = snapshot.Request.Language, sections }, ReportJson);
        if (result.Length > 100_000)
            throw new InvalidOperationException("The verified academic report exceeds the saved report size limit.");

        var job = new GenerationJob
        {
            // Project ids are server-generated. The completion checkpoint and this job commit together.
            Id = snapshot.ProjectId,
            WorkspaceId = snapshot.WorkspaceId,
            CreatedByUserId = owner,
            JobType = GenerationJobTypes.ResearchGenerate,
            Status = GenerationJobStatus.Succeeded,
            Title = Bounded(title, 160),
            RequestId = $"academic-project:{snapshot.ProjectId:N}",
            ResultJson = result,
            ProgressPercent = 100,
            CreatedAt = snapshot.CreatedAtUtc,
            CompletedAt = snapshot.UpdatedAtUtc,
        };

        var cited = snapshot.Chapters.SelectMany(chapter => chapter.Blocks).SelectMany(block => block.CitationSourceIds)
            .ToHashSet(StringComparer.Ordinal);
        var supported = snapshot.Evidence.Select(item => item.SourceId).ToHashSet(StringComparer.Ordinal);
        if (cited.Count == 0 || !cited.IsSubsetOf(snapshot.IncludedSourceIds) || !cited.IsSubsetOf(supported))
            throw new InvalidOperationException("The verified academic report contains a citation without reviewed evidence.");

        var rank = 0;
        foreach (var source in snapshot.Sources.Where(source => cited.Contains(source.SourceId)))
        {
            if (source.IsRetracted || source.AccessLevel != AcademicAccessLevel.Abstract || string.IsNullOrWhiteSpace(source.AbstractText)
                || string.IsNullOrWhiteSpace(source.SourceId) || source.SourceId.Length > 16)
                throw new InvalidOperationException("The academic report citation does not match a reviewed scholarly abstract.");

            var url = source.Url?.Length <= 2_000 && ResearchCitationUrlPolicy.IsSafe(source.Url) ? source.Url : null;
            var citation = AcademicScholarlyCitation.FromSource(source);
            if (url is null && citation.Doi is null && citation.Isbn is null)
                throw new InvalidOperationException("The academic report reference has no usable public identifier.");
            job.ResearchSources.Add(new ResearchSource
            {
                Id = Guid.NewGuid(),
                WorkspaceId = job.WorkspaceId,
                GenerationJobId = job.Id,
                CitationId = source.SourceId,
                Title = Bounded(source.Title, 300),
                SourceType = source.SourceType,
                Publisher = source.Publisher is null ? null : Bounded(source.Publisher, 300),
                Url = url,
                Domain = url is null ? string.Empty : Bounded(new Uri(url).IdnHost, 160),
                PublishedAt = source.PublicationYear is int year ? new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
                RetrievedAt = snapshot.Stage(AcademicStage.Discover).CompletedAtUtc ?? snapshot.UpdatedAtUtc,
                // Preserve the actual abstract as abstract content. Never mark it as a held source document.
                ExtractedText = Bounded(source.AbstractText, 20_000),
                MetadataJson = JsonSerializer.Serialize(citation, ReportJson),
                Rank = ++rank,
                IsSelected = true,
            });
        }
        if (rank != cited.Count)
            throw new InvalidOperationException("The academic report references a source missing from the saved library.");
        return job;
    }

    private static string Bounded(string value, int maximum) => value.Length <= maximum
        ? value
        : value[..(char.IsHighSurrogate(value[maximum - 1]) ? maximum - 1 : maximum)];
}
