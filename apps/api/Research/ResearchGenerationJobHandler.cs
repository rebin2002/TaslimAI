using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Documents;
using Taslim.Api.Generation;
using Taslim.Api.Files;
using Taslim.Api.Persistence;

namespace Taslim.Api.Research;

public sealed class ResearchGenerationJobHandler(
    TaslimDbContext db,
    IResearchPlanner planner,
    IResearchSearchProvider searchProvider,
    IResearchContentFetcher contentFetcher,
    IResearchEvidenceProcessor evidenceProcessor,
    IResearchReportProvider reportProvider,
    IDocumentRenderer documentRenderer,
    IOptions<ResearchGenerationOptions> researchOptions,
    IOptions<DocumentGenerationOptions> documentOptions) : IGenerationJobHandler
{
    private readonly ResearchGenerationOptions settings = researchOptions.Value;
    private readonly DocumentGenerationOptions documentSettings = documentOptions.Value;

    public bool CanHandle(string jobType) => string.Equals(jobType, GenerationJobTypes.ResearchGenerate, StringComparison.OrdinalIgnoreCase);

    public async Task<GenerationHandlerResult> ExecuteAsync(GenerationJob job, IProgress<int> progress, CancellationToken cancellationToken)
    {
        AiUsageMetadata MergeUsage(AiUsageMetadata search, AiUsageMetadata? report, int sourceCount, bool webSearch, bool reportAttempted = true)
            => ResearchUsageAccounting.Merge(search, report, sourceCount, webSearch, reportAttempted, job);

        ResearchGenerationInput input;
        try
        {
            if (!ResearchGenerationContractMapper.TryDeserializeInput(job.InputJson, out var deserialized) || deserialized is null)
                throw new ResearchRequestValidationException(GenerationJobErrorCodes.ResearchRequestInvalid, "The research request is invalid.");
            ResearchGenerationRequestValidator.Validate(deserialized, settings);
            if (deserialized.WorkspaceId != job.WorkspaceId)
                throw new ResearchRequestValidationException(GenerationJobErrorCodes.ResearchRequestInvalid, "The research request is invalid.");
            input = deserialized;
        }
        catch (ResearchRequestValidationException exception)
        {
            throw new ResearchGenerationStageException(ResearchGenerationStages.Validation, exception.Code, exception.Message);
        }
        progress.Report(5);
        await ResearchSourceLifecycle.ClearIfClaimOwnedAsync(db, job, cancellationToken);

        var files = await LoadFilesAsync(job, input, cancellationToken);
        progress.Report(12);
        ResearchProjectContext? project = null;
        if (input.ProjectId.HasValue)
        {
            var projectEntity = await db.Projects.AsNoTracking().FirstOrDefaultAsync(item => item.Id == input.ProjectId && item.WorkspaceId == job.WorkspaceId, cancellationToken)
                ?? throw new ResearchRequestValidationException("PROJECT_NOT_IN_WORKSPACE", "The selected project is not in this workspace.");
            project = new ResearchProjectContext(projectEntity.Name, projectEntity.Instructions, projectEntity.ContextNotes);
        }
        var plan = await planner.PlanAsync(input, project, cancellationToken);
        progress.Report(20);

        var sourceCandidates = new List<ResearchSourceCandidate>();
        var evidenceCandidates = new List<ResearchEvidenceCandidate>();
        var usage = new AiUsageMetadata("system", "research", null, null, null, 0m, 0m, 0, "completed", true, SafeMetadataJson: JsonSerializer.Serialize(new { researchStage = "local_sources" }));
        if (input.UseWebSources)
        {
            try
            {
                var searched = await searchProvider.SearchAsync(new ResearchSearchRequest(input, plan, new ResearchSourcePreference(input.UseWebSources, input.PreferredDomains, input.ExcludedDomains)), settings, cancellationToken);
                sourceCandidates.AddRange(searched.Sources);
                evidenceCandidates.AddRange(searched.Evidence);
                usage = searched.Usage;
            }
            catch (Exception exception) when (exception is ResearchSearchUnavailableException or ResearchSearchFailedException or ResearchSearchTimeoutException)
            {
                var (code, message) = exception switch
                {
                    ResearchSearchUnavailableException or ResearchSearchFailedException { Details.FailureCategory: "configuration" or "rate_limited" or "transient" }
                        => (GenerationJobErrorCodes.ResearchSearchUnavailable, "Web research is temporarily unavailable."),
                    ResearchSearchTimeoutException => (GenerationJobErrorCodes.ResearchSearchFailed, "Web research took too long to complete."),
                    _ => (GenerationJobErrorCodes.ResearchSearchFailed, "Web research could not be completed."),
                };
                // Search returned no receipt. The local-source zero above cannot establish the cost of that request.
                var unconfirmed = new AiUsageMetadata("system", "research", null, null, null, null, null, 0, "search_failed", false,
                    CostBasis: UsageCostBasis.Unknown, SafeMetadataJson: """{"researchStage":"search","providerCostScope":"stage"}""");
                throw new ResearchGenerationStageException(ResearchGenerationStages.Search, code, message,
                    MergeUsage(unconfirmed, null, 0, webSearch: true, reportAttempted: false), exception);
            }
        }
        progress.Report(42);

        var nextCitation = sourceCandidates.Count + 1;
        foreach (var file in files)
        {
            var citationId = $"S{nextCitation++}";
            var candidate = new ResearchSourceCandidate(citationId, null, null, file.OriginalFileName, "uploaded file", null, null, DateTime.UtcNow, "uploaded", Trim(file.ExtractedText!, settings.MaxSourceSnippetCharacters), Trim(file.ExtractedText!, settings.MaxSourceTextCharacters), null, nextCitation - 1, true, JsonSerializer.Serialize(new { storedFileId = file.Id, fileExtension = file.Extension }), file.Id);
            sourceCandidates.Add(candidate);
            evidenceCandidates.Add(new ResearchEvidenceCandidate(citationId, "uploaded source", Trim(file.ExtractedText!, settings.MaxEvidenceCharacters), null, null));
        }
        var maxSourceCount = Math.Min(settings.MaxSourceCount, ResearchGenerationDefaults.MaxSources(input.Depth));
        sourceCandidates = ResearchSourceSelection.Bound(sourceCandidates, maxSourceCount).ToList();
        if (sourceCandidates.Count == 0)
            throw new ResearchGenerationStageException(ResearchGenerationStages.Search, GenerationJobErrorCodes.ResearchSourceUnavailable, "No usable research sources were found.", MergeUsage(usage, null, 0, input.UseWebSources, reportAttempted: false));
        evidenceCandidates = evidenceProcessor.Normalize(sourceCandidates, evidenceCandidates, settings).ToList();
        sourceCandidates = (await contentFetcher.FetchAsync(sourceCandidates, settings, cancellationToken)).ToList();
        // The citation guard is a boundary, not an adapter convention. IResearchContentFetcher is an
        // explicit extension point that may rewrite source links after adapter ingest, so every link
        // is re-checked here, before it can reach the report prompt, the persisted source rows, the
        // CSV manifest, the DOCX/PDF source list or the clickable source link. Rows that fail are
        // dropped rather than rewritten, and the surviving server-assigned citation identifiers stay
        // the only identifiers the validator, the exports and the UI can describe.
        sourceCandidates = ResearchCitationUrlPolicy.FilterAdmissibleSourceLinks(sourceCandidates).ToList();
        if (sourceCandidates.Count == 0)
            throw new ResearchGenerationStageException(ResearchGenerationStages.Search, GenerationJobErrorCodes.ResearchSourceUnavailable, "No usable research sources were found.", MergeUsage(usage, null, 0, input.UseWebSources, reportAttempted: false));
        // Evidence is normalized against the source list before this point, so it can
        // still carry citations for sources the fetch stage dropped or the guard above
        // just removed. Left unreconciled, provider evidence gathered from a removed
        // source - for example one pointing at an internal metadata endpoint - would
        // still be sent to the paid report provider, describing a source no reader can
        // ever open. The prompt boundary must match the citation boundary; persistence
        // already skips orphan evidence rows, and the draft validator below already
        // reconciles against these surviving identifiers.
        var survivingCitationIds = sourceCandidates.Select(source => source.CitationId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (evidenceCandidates.Any(item => !survivingCitationIds.Contains(item.CitationId)))
            evidenceCandidates = evidenceCandidates.Where(item => survivingCitationIds.Contains(item.CitationId)).ToList();
        progress.Report(50);

        var sourcesStaged = false;
        var preserveSources = false;
        try
        {
            await PersistSourcesAsync(job, sourceCandidates, evidenceCandidates, cancellationToken);
            sourcesStaged = true;
            progress.Report(58);

            ResearchReportProviderResult report;
            try
            {
                var prompt = new ResearchReportPrompt(input, plan, sourceCandidates, evidenceCandidates, project);
                if (job.ProviderRoutingRevision.HasValue)
                {
                    var quote = JsonSerializer.Deserialize<Taslim.Api.Usage.GenerationCostEstimate>(job.CostEstimateJson ?? "null");
                    prompt = prompt with { ReportQuote = quote ?? throw new Taslim.Api.Operations.RouteBlockedException() };
                }
                report = await reportProvider.GenerateAsync(prompt, settings, cancellationToken);
            }
            catch (ResearchContextLimitException exception)
            {
                throw new ResearchGenerationStageException(ResearchGenerationStages.Context, GenerationJobErrorCodes.ResearchContextTooLarge, "The selected research context is too large.", MergeUsage(usage, null, sourceCandidates.Count, input.UseWebSources), exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                (string code, AiUsageMetadata? reportUsage) = exception switch
                {
                    AiProviderUnavailableException or AiProviderTimeoutException or ResearchSearchUnavailableException or AiProviderException
                        => (GenerationJobErrorCodes.ResearchProviderUnavailable, null),
                    ResearchOutputInvalidException invalid => (GenerationJobErrorCodes.ResearchOutputInvalid, invalid.ReportUsage),
                    ResearchOutputValidationException invalid => (GenerationJobErrorCodes.ResearchGenerationFailed, invalid.ReportUsage),
                    _ => (GenerationJobErrorCodes.ResearchGenerationFailed, null),
                };
                throw new ResearchGenerationStageException(ResearchGenerationStages.Report, code, "The research report could not be generated.", MergeUsage(usage, reportUsage, sourceCandidates.Count, input.UseWebSources), exception);
            }
            try
            {
                var citationIds = sourceCandidates.Select(source => source.CitationId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                ResearchDraftValidator.Validate(report.Draft, citationIds, settings);
            }
            catch (ResearchCitationValidationException exception)
            {
                throw new ResearchGenerationStageException(ResearchGenerationStages.DraftValidation, GenerationJobErrorCodes.ResearchCitationValidationFailed, "The research report citations were invalid.", MergeUsage(usage, report.Usage, sourceCandidates.Count, input.UseWebSources), exception);
            }
            catch (ResearchOutputValidationException exception)
            {
                throw new ResearchGenerationStageException(ResearchGenerationStages.DraftValidation, GenerationJobErrorCodes.ResearchOutputInvalid, "The research report structure was invalid.", MergeUsage(usage, report.Usage, sourceCandidates.Count, input.UseWebSources), exception);
            }
            progress.Report(70);

            var documentDraft = ResearchDocumentMapper.ToDocumentDraft(report.Draft, sourceCandidates);
            var documentInput = new DocumentGenerationInput(job.WorkspaceId, input.ProjectId, report.Draft.Title, input.Question, "report", input.Depth, input.Audience, input.AdditionalInstructions, input.AttachmentIds, NormalizeOutputLanguage(report.Draft.Language, input.Language), "both", "professional", true);
            var rendered = new List<RenderedDocument>();
            try { rendered.Add(documentRenderer.RenderDocx(documentDraft, documentInput, documentSettings)); }
            catch (Exception exception) when (exception is not OperationCanceledException) { throw new ResearchGenerationStageException(ResearchGenerationStages.RenderDocx, GenerationJobErrorCodes.ResearchRenderFailed, "The research DOCX report could not be rendered.", MergeUsage(usage, report.Usage, sourceCandidates.Count, input.UseWebSources), exception); }
            try { rendered.Add(documentRenderer.RenderPdf(documentDraft, documentInput, documentSettings)); }
            catch (Exception exception) when (exception is not OperationCanceledException) { throw new ResearchGenerationStageException(ResearchGenerationStages.RenderPdf, GenerationJobErrorCodes.ResearchRenderFailed, "The research PDF report could not be rendered.", MergeUsage(usage, report.Usage, sourceCandidates.Count, input.UseWebSources), exception); }

            var metadata = JsonSerializer.Serialize(new
            {
                assetType = AssetTypes.Research,
                sourceCount = sourceCandidates.Count,
                webSourceCount = sourceCandidates.Count(source => source.SourceType == "web"),
                uploadedSourceCount = sourceCandidates.Count(source => source.SourceType == "uploaded"),
                language = NormalizeOutputLanguage(report.Draft.Language, input.Language),
                reportType = input.ReportType,
                generatedAt = DateTime.UtcNow,
            });
            var outputs = rendered.Select((item, index) => new GenerationHandlerOutput(
                GenerationJobOutputTypes.StoredFile,
                null,
                metadata,
                new GeneratedFileArtifact(item.FileName, item.ContentType, item.Content, metadata, item.RepresentationType),
                index == 0 ? new GeneratedAssetDescriptor(report.Draft.Title, report.Draft.ExecutiveSummary, AssetTypes.Research, metadata) : null)).ToArray();
            progress.Report(90);

            var safeSources = sourceCandidates.Select(source => new ResearchSourceDto(source.CitationId, source.Url, source.Title, source.Domain, source.Publisher, source.PublishedAt, source.RetrievedAt, source.SourceType, source.Snippet, source.SearchQuery, source.Rank, source.IsSelected)).ToArray();
            var result = JsonSerializer.Serialize(new
            {
                researchType = AssetTypes.Research,
                title = report.Draft.Title,
                subtitle = report.Draft.Subtitle,
                language = NormalizeOutputLanguage(report.Draft.Language, input.Language),
                executiveSummary = report.Draft.ExecutiveSummary,
                keyFindings = report.Draft.KeyFindings,
                sections = report.Draft.Sections,
                conclusion = report.Draft.Conclusion,
                sourceCount = safeSources.Length,
                sources = safeSources,
            });
            progress.Report(100);
            preserveSources = true;
            return new GenerationHandlerResult(result, outputs, MergeUsage(usage, report.Usage, sourceCandidates.Count, input.UseWebSources));
        }
        finally
        {
            if (sourcesStaged && !preserveSources)
                await ResearchSourceLifecycle.ClearIfClaimOwnedAsync(db, job, CancellationToken.None);
        }
    }

    private async Task<List<StoredFile>> LoadFilesAsync(GenerationJob job, ResearchGenerationInput input, CancellationToken cancellationToken)
    {
        if (input.AttachmentIds.Count == 0) return [];
        var files = await db.StoredFiles.AsNoTracking()
            .Where(file => file.WorkspaceId == job.WorkspaceId && input.AttachmentIds.Contains(file.Id))
            .Where(StoredFileVisibility.ForWorkspaceMember(job.CreatedByUserId))
            .ToListAsync(cancellationToken);
        if (files.Count != input.AttachmentIds.Count || files.Any(file => !ResearchGenerationDefaults.AttachmentExtensions.Contains(file.Extension)) || files.Any(file => file.Status != StoredFileStatus.Ready))
            throw new ResearchRequestValidationException(GenerationJobErrorCodes.ResearchSourceUnavailable, "One or more selected source files are unavailable.");
        if (files.Any(file => file.TextExtractionStatus != FileExtractionStatus.Ready || string.IsNullOrWhiteSpace(file.ExtractedText)))
            throw new ResearchRequestValidationException(GenerationJobErrorCodes.ResearchSourceExtractionFailed, "One or more selected source files could not be read.");
        var order = input.AttachmentIds.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        return files.OrderBy(file => order[file.Id]).ToList();
    }

    // Staging is atomic with claim ownership: the claim fence, the token-fenced cleanup and the
    // inserts run inside one transaction, so a worker whose claim was transferred cannot leave
    // stale sources or evidence behind for the recovered worker. A fenced loss aborts the attempt
    // exactly as before.
    private async Task PersistSourcesAsync(GenerationJob job, IReadOnlyList<ResearchSourceCandidate> candidates, IReadOnlyList<ResearchEvidenceCandidate> evidence, CancellationToken cancellationToken)
    {
        var staged = await ResearchSourceLifecycle.TryPersistUnderClaimAsync(db, job, async ct =>
        {
            var entities = candidates.Select(candidate => new ResearchSource
            {
                Id = Guid.NewGuid(),
                WorkspaceId = job.WorkspaceId,
                GenerationJobId = job.Id,
                StoredFileId = candidate.SourceType == "uploaded" ? candidate.StoredFileId : null,
                CitationId = candidate.CitationId,
                Url = candidate.Url,
                CanonicalUrl = candidate.CanonicalUrl,
                Title = candidate.Title,
                Domain = candidate.Domain,
                Publisher = candidate.Publisher,
                PublishedAt = candidate.PublishedAt,
                RetrievedAt = candidate.RetrievedAt,
                SourceType = candidate.SourceType,
                Snippet = candidate.Snippet,
                ExtractedText = candidate.ExtractedText,
                SearchQuery = candidate.SearchQuery,
                Rank = candidate.Rank,
                IsSelected = candidate.IsSelected,
                MetadataJson = candidate.MetadataJson,
            }).ToArray();
            db.ResearchSources.AddRange(entities);
            foreach (var item in evidence)
            {
                var source = entities.FirstOrDefault(entity => entity.CitationId.Equals(item.CitationId, StringComparison.OrdinalIgnoreCase));
                if (source is null) continue;
                db.ResearchEvidence.Add(new ResearchEvidence
                {
                    Id = Guid.NewGuid(),
                    WorkspaceId = job.WorkspaceId,
                    GenerationJobId = job.Id,
                    ResearchSourceId = source.Id,
                    Topic = item.Topic,
                    Excerpt = item.Excerpt,
                    Context = item.Context,
                    PublishedAt = item.PublishedAt,
                    CreatedAt = DateTime.UtcNow,
                });
            }
        }, cancellationToken);
        if (!staged)
            throw new OperationCanceledException(cancellationToken);
    }

    private static string NormalizeOutputLanguage(string draftLanguage, string requested) => draftLanguage is "en" or "ar" or "ku" ? draftLanguage : requested is "en" or "ar" or "ku" ? requested : "en";

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..Math.Max(1, max - 3)].TrimEnd() + "...";
}

internal static class ResearchSourceSelection
{
    public static IReadOnlyList<ResearchSourceCandidate> Bound(IReadOnlyList<ResearchSourceCandidate> candidates, int maximum)
    {
        var limit = Math.Max(0, maximum);
        if (candidates.Count <= limit) return candidates;

        var explicitSources = candidates.Where(source => source.StoredFileId.HasValue).Take(limit).ToArray();
        var providerCapacity = limit - explicitSources.Length;
        var providerSources = candidates.Where(source => !source.StoredFileId.HasValue).Take(providerCapacity).ToArray();
        return providerSources.Concat(explicitSources).ToArray();
    }
}

internal static class ResearchDocumentMapper
{
    public static DocumentDraft ToDocumentDraft(ResearchDraft draft, IReadOnlyList<ResearchSourceCandidate> sources)
    {
        var sections = new List<DocumentSection>
        {
            new() { Heading = "Key findings", Blocks = draft.KeyFindings.Select(ToDocumentBlock).ToList() },
        };
        sections.AddRange(draft.Sections.Select(section => new DocumentSection { Heading = section.Heading, Blocks = section.Blocks.Select(ToDocumentBlock).ToList() }));
        if (!string.IsNullOrWhiteSpace(draft.Conclusion))
            sections.Add(new DocumentSection { Heading = "Conclusion", Blocks = [new DocumentBlock { Type = DocumentBlockTypes.Paragraph, Text = draft.Conclusion }] });
        sections.Add(new DocumentSection { Heading = "Sources", Blocks = sources.Select(source => new DocumentBlock { Type = DocumentBlockTypes.Paragraph, Text = $"[{source.CitationId}] {source.Title} — {source.Url ?? "Uploaded source"}" }).ToList() });
        return new DocumentDraft { Title = draft.Title, Summary = AppendCitations(draft.ExecutiveSummary, []) ?? string.Empty, Sections = sections };
    }

    private static DocumentBlock ToDocumentBlock(ResearchReportBlock block) => new()
    {
        Type = block.Type switch
        {
            ResearchBlockTypes.Bullets => DocumentBlockTypes.BulletList,
            ResearchBlockTypes.NumberedList => DocumentBlockTypes.NumberedList,
            ResearchBlockTypes.Table => DocumentBlockTypes.Table,
            _ => DocumentBlockTypes.Paragraph,
        },
        Text = AppendCitations(block.Text, block.CitationIds),
        Items = block.Items?.Select(item => AppendCitations(item, block.CitationIds) ?? string.Empty).ToList(),
        Rows = block.Rows?.Select(row => new DocumentTableRow { Cells = row.Cells.Select(cell => AppendCitations(cell, block.CitationIds) ?? string.Empty).ToList() }).ToList(),
    };

    private static string? AppendCitations(string? text, IReadOnlyList<string> citations) => string.IsNullOrWhiteSpace(text) ? text : citations.Count == 0 ? text : $"{text.Trim()} {string.Join(' ', citations.Select(citation => $"[{citation}]"))}";
}
