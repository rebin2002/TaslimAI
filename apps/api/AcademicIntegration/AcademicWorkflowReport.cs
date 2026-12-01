using System.Text.Json;
using Taslim.Api.AcademicExport;
using Taslim.Api.AcademicWorkflow;
using Taslim.Api.Domain;
using Taslim.Api.Research;

namespace Taslim.Api.AcademicIntegration;

/// <summary>Projects a verified checkpoint into the existing, creator-private research report format.</summary>
public sealed class AcademicWorkflowReport
{
    public static bool HasVerifiedReport(AcademicWorkflowSnapshot snapshot) =>
        snapshot.State == AcademicProjectState.Completed && snapshot.Verification?.Passed == true &&
        snapshot.ReportJobId == snapshot.ProjectId && snapshot.PendingApproval is null && snapshot.Chapters is { Count: > 0 };

    public static Guid? OwnerUserId(AcademicWorkflowSnapshot snapshot) =>
        snapshot.CreatedByUserId ?? snapshot.Approvals.LastOrDefault(approval =>
            approval.Kind == AcademicApprovalKind.Plan && approval.Decision == AcademicApprovalDecision.Approved)?.DecidedByUserId;

    public GenerationJob Materialize(AcademicWorkflowSnapshot snapshot)
    {
        if (snapshot.State != AcademicProjectState.Completed || snapshot.Verification?.Passed != true
            || snapshot.Chapters.Count == 0 || snapshot.PendingApproval is not null || OwnerUserId(snapshot) is not Guid owner)
            throw new InvalidOperationException("The academic report requires a completed, verified, approved project.");

        var result = AcademicReportPayload.Serialize(snapshot, snapshot.Chapters);
        if (result.Length > AcademicReportPayload.MaximumCharacters)
            throw new InvalidOperationException("The verified academic report exceeds the saved report size limit.");

        var job = new GenerationJob
        {
            // Project ids are server-generated. The completion checkpoint and this job commit together.
            Id = snapshot.ProjectId,
            WorkspaceId = snapshot.WorkspaceId,
            CreatedByUserId = owner,
            JobType = GenerationJobTypes.ResearchGenerate,
            Status = GenerationJobStatus.Succeeded,
            Title = Bounded(AcademicReportPayload.Title(snapshot), 160),
            RequestId = $"academic-project:{snapshot.ProjectId:N}",
            ResultJson = result,
            ProgressPercent = 100,
            CreatedAt = snapshot.CreatedAtUtc,
            CompletedAt = snapshot.UpdatedAtUtc,
        };

        var cited = snapshot.Chapters.SelectMany(chapter => chapter.Blocks).SelectMany(block => block.CitationSourceIds)
            .ToHashSet(StringComparer.Ordinal);
        var supported = snapshot.Evidence.Select(item => item.SourceId).ToHashSet(StringComparer.Ordinal);
        if (cited.Count == 0 || cited.Any(id => id.Length > 16) || !cited.IsSubsetOf(snapshot.IncludedSourceIds) || !cited.IsSubsetOf(supported))
            throw new InvalidOperationException("The verified academic report contains a citation without reviewed evidence.");

        var rank = 0;
        foreach (var source in snapshot.Sources.Where(source => cited.Contains(source.SourceId)))
            job.ResearchSources.Add(Reference(snapshot, source, job, ++rank));
        if (rank != cited.Count)
            throw new InvalidOperationException("The academic report references a source missing from the saved library.");
        return job;
    }

    internal static ResearchSource Reference(AcademicWorkflowSnapshot snapshot, AcademicSourceRecord source, GenerationJob job, int rank)
    {
        var pdf = source.ReviewedPdf;
        if (source.IsRetracted || !AcademicAccessRules.MayCarryContent(source.AccessLevel)
            || (pdf is null ? string.IsNullOrWhiteSpace(source.AbstractText) : !AcademicPdfEvidence.HasReviewedPassage(source))
            || string.IsNullOrWhiteSpace(source.SourceId))
            throw new InvalidOperationException("The academic report citation has no reviewed source content.");

        var url = source.Url?.Length <= 2_000 && ResearchCitationUrlPolicy.IsSafe(source.Url) ? source.Url : null;
        var citation = AcademicScholarlyCitation.FromSource(source, snapshot.Plan?.CitationStyle ?? snapshot.Request.CitationStyle);
        if (pdf is null && url is null && citation.Doi is null && citation.Isbn is null)
            throw new InvalidOperationException("The academic report reference has no usable public identifier.");
        return new ResearchSource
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
            StoredFileId = pdf?.FileId,
            ExtractedText = Bounded(pdf?.Passage ?? source.AbstractText!, 20_000),
            MetadataJson = JsonSerializer.Serialize(citation, AcademicReportPayload.Json),
            Rank = rank,
            IsSelected = true,
        };
    }

    private static string Bounded(string value, int maximum) => value.Length <= maximum
        ? value
        : value[..(char.IsHighSurrogate(value[maximum - 1]) ? maximum - 1 : maximum)];
}
