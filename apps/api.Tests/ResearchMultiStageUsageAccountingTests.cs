using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Taslim.Api.Ai;
using Taslim.Api.Assets;
using Taslim.Api.Contracts;
using Taslim.Api.Controllers;
using Taslim.Api.Documents;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Research;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchMultiStageUsageAccountingTests
{
    [Theory]
    [InlineData(ResearchSearchScenario.ActualUsd, "{", GenerationJobErrorCodes.ResearchOutputInvalid, true)]
    [InlineData(ResearchSearchScenario.ActualUsd, "null", GenerationJobErrorCodes.ResearchGenerationFailed, true)]
    [InlineData(ResearchSearchScenario.OpenAiEstimatedNoActual, "{", GenerationJobErrorCodes.ResearchOutputInvalid, false)]
    [InlineData(ResearchSearchScenario.OpenAiEstimatedNoActual, "null", GenerationJobErrorCodes.ResearchGenerationFailed, false)]
    public async Task Invalid_report_from_chat_keeps_its_receipt_and_requires_a_complete_search_receipt_for_the_total(
        ResearchSearchScenario searchScenario, string content, string expectedCode, bool complete)
    {
        var result = await RunResearchAsync(searchScenario, failDocx: false, reportResponse: content);

        Assert.Equal("Failed", result.Job.Status);
        Assert.Equal(expectedCode, result.Job.ErrorCode);
        Assert.Empty(result.Job.Outputs);
        Assert.Equal(complete ? UsageTransactionStatus.Failed : UsageTransactionStatus.Pending, result.Usage.Status);
        Assert.False(result.Usage.IsBillable);
        Assert.Equal(0m, result.Usage.ChargedAmount);
        Assert.Equal(complete, result.Usage.ProviderCostKnown);
        Assert.Equal(complete ? 0.10m : 0m, result.Usage.ProviderCostUsd);
        Assert.Equal(complete ? UsageCostBasis.Actual : UsageCostBasis.Unknown, result.Usage.CostBasis);
        Assert.Equal(complete, result.Attempt.ActualProviderCostKnown);
        Assert.Equal(complete ? 0.10m : (decimal?)null, result.Attempt.ActualProviderCostUsd);
        Assert.Equal(complete, result.Attempt.ProviderSpendReceiptVerified);
        Assert.Equal(complete ? GenerationProviderAttemptStatus.Failed : GenerationProviderAttemptStatus.SpendPending, result.Attempt.Status);
        var evidence = ReadCostEvidence(result.Usage.SafeMetadataJson);
        Assert.Equal("actual", evidence.Report.GetProperty("status").GetString());
        Assert.Equal(0.06m, evidence.Report.GetProperty("reportedAmount").GetDecimal());
        Assert.Equal(complete ? "complete" : "incomplete", evidence.Total.GetProperty("status").GetString());
        if (!complete)
        {
            Assert.NotNull(result.Usage.EstimatedProviderCostUsd);
            Assert.Equal(result.Usage.EstimatedProviderCostUsd, result.Attempt.EstimatedProviderCostUsd);
        }
    }

    [Fact]
    public async Task Successful_web_research_records_both_independently_proven_usd_stage_charges_once()
    {
        var result = await RunResearchAsync(ResearchSearchScenario.ActualUsd, failDocx: false);

        Assert.Equal("Succeeded", result.Job.Status);
        Assert.Equal(2, result.Job.Outputs.Count);
        Assert.Equal(UsageTransactionStatus.Completed, result.Usage.Status);
        Assert.True(result.Usage.ProviderCostKnown);
        Assert.Equal(0.10m, result.Usage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, result.Usage.CostBasis);
        Assert.Equal("USD", result.Usage.Currency);
        Assert.Equal(0m, result.Usage.ChargedAmount);
        Assert.True(result.Usage.IsBillable);
        Assert.Equal($"generation:{result.Job.Id:N}", result.Usage.RequestId);
        Assert.True(result.Attempt.ActualProviderCostKnown,
            $"Attempt status={result.Attempt.Status}; actualCost={result.Attempt.ActualProviderCostUsd?.ToString() ?? "<null>"}; attemptId={result.Attempt.Id}");
        Assert.Equal(0.10m, result.Attempt.ActualProviderCostUsd);
        Assert.True(result.Attempt.ProviderSpendReceiptVerified);
        Assert.NotNull(ProviderSpendReceiptValidation.TryGetPersistedReceipt(result.Attempt));

        var evidence = ReadCostEvidence(result.Usage.SafeMetadataJson);
        Assert.Equal("complete", evidence.Total.GetProperty("status").GetString());
        Assert.Equal(0.10m, evidence.Total.GetProperty("amountUsd").GetDecimal());
        Assert.Equal("actual", evidence.Search.GetProperty("status").GetString());
        Assert.Equal(0.04m, evidence.Search.GetProperty("reportedAmount").GetDecimal());
        Assert.Equal("actual", evidence.Report.GetProperty("status").GetString());
        Assert.Equal(0.06m, evidence.Report.GetProperty("reportedAmount").GetDecimal());
    }

    [Fact]
    public async Task Docx_render_failure_after_both_proven_stages_keeps_the_complete_total_without_charging_customer()
    {
        var result = await RunResearchAsync(ResearchSearchScenario.ActualUsd, failDocx: true);

        Assert.Equal("Failed", result.Job.Status);
        Assert.Equal(GenerationJobErrorCodes.ResearchRenderFailed, result.Job.ErrorCode);
        Assert.Equal(UsageTransactionStatus.Failed, result.Usage.Status);
        Assert.True(result.Usage.ProviderCostKnown);
        Assert.Equal(0.10m, result.Usage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, result.Usage.CostBasis);
        Assert.Equal(0m, result.Usage.ChargedAmount);
        Assert.False(result.Usage.IsBillable);
        Assert.Equal($"generation:{result.Job.Id:N}", result.Usage.RequestId);
        Assert.True(result.Attempt.ActualProviderCostKnown);
        Assert.Equal(0.10m, result.Attempt.ActualProviderCostUsd);
        Assert.True(result.Attempt.ProviderSpendReceiptVerified);

        var evidence = ReadCostEvidence(result.Usage.SafeMetadataJson);
        Assert.Equal("complete", evidence.Total.GetProperty("status").GetString());
        Assert.Equal(0.10m, evidence.Total.GetProperty("amountUsd").GetDecimal());
    }

    [Fact]
    public async Task Output_publication_failure_after_both_stages_keeps_the_complete_total()
    {
        var result = await RunResearchAsync(ResearchSearchScenario.ActualUsd, failDocx: false, failOutputPublication: true);

        Assert.Equal("Failed", result.Job.Status);
        Assert.Equal(GenerationJobErrorCodes.ResearchStorageFailed, result.Job.ErrorCode);
        Assert.Equal(UsageTransactionStatus.Failed, result.Usage.Status);
        Assert.True(result.Usage.ProviderCostKnown);
        Assert.Equal(0.10m, result.Usage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Actual, result.Usage.CostBasis);
        Assert.Equal(0m, result.Usage.ChargedAmount);
        Assert.False(result.Usage.IsBillable);
        Assert.Equal(0.10m, result.Attempt.ActualProviderCostUsd);
        Assert.True(result.Attempt.ProviderSpendReceiptVerified);

        var evidence = ReadCostEvidence(result.Usage.SafeMetadataJson);
        Assert.Equal("complete", evidence.Total.GetProperty("status").GetString());
        Assert.Equal(0.10m, evidence.Total.GetProperty("amountUsd").GetDecimal());
    }

    [Theory]
    [InlineData(ResearchSearchScenario.OpenAiEstimatedNoActual)]
    [InlineData(ResearchSearchScenario.MissingUsd)]
    [InlineData(ResearchSearchScenario.EstimatedUsd)]
    [InlineData(ResearchSearchScenario.NonUsdActual)]
    [InlineData(ResearchSearchScenario.WrongStageIdentity)]
    [InlineData(ResearchSearchScenario.CumulativeScope)]
    [InlineData(ResearchSearchScenario.ConflictingProviderAmounts)]
    public async Task Incomplete_or_mixed_stage_evidence_never_promotes_report_only_receipt_to_job_actual(
        ResearchSearchScenario searchScenario)
    {
        var result = await RunResearchAsync(searchScenario, failDocx: true);

        Assert.Equal("Failed", result.Job.Status);
        Assert.Equal(GenerationJobErrorCodes.ResearchRenderFailed, result.Job.ErrorCode);
        Assert.Equal(UsageTransactionStatus.Pending, result.Usage.Status);
        Assert.False(result.Usage.ProviderCostKnown);
        Assert.Equal(0m, result.Usage.ProviderCostUsd);
        Assert.Equal(UsageCostBasis.Unknown, result.Usage.CostBasis);
        Assert.Equal(0m, result.Usage.ChargedAmount);
        Assert.False(result.Usage.IsBillable);
        Assert.Equal("USD", result.Usage.Currency);
        Assert.Equal($"generation:{result.Job.Id:N}", result.Usage.RequestId);
        Assert.NotNull(result.Usage.EstimatedProviderCostUsd);
        Assert.True(result.Attempt.EstimatedProviderCostKnown);
        Assert.Equal(result.Usage.EstimatedProviderCostUsd, result.Attempt.EstimatedProviderCostUsd);
        Assert.False(result.Attempt.ActualProviderCostKnown);
        Assert.Null(result.Attempt.ActualProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, result.Attempt.Status);
        Assert.False(result.Attempt.ProviderSpendReceiptVerified);
        Assert.Null(result.Attempt.ProviderSpendReceiptId);
        Assert.Null(result.Attempt.ProviderSpendReceiptDigest);
        Assert.Null(result.Attempt.ProviderSpendReceiptKind);
        Assert.Null(result.Attempt.ProviderSpendReceiptCurrency);
        Assert.Null(result.Attempt.ProviderSpendReceiptSource);
        Assert.Null(result.Attempt.ProviderSpendReceiptVerifiedAt);

        var evidence = ReadCostEvidence(result.Usage.SafeMetadataJson);
        Assert.Equal("incomplete", evidence.Total.GetProperty("status").GetString());
        Assert.False(evidence.Total.GetProperty("amountUsd").ValueKind == JsonValueKind.Number);
        Assert.Equal("actual", evidence.Report.GetProperty("status").GetString());
        Assert.Equal(0.06m, evidence.Report.GetProperty("reportedAmount").GetDecimal());
        Assert.NotEmpty(evidence.Total.GetProperty("gaps").EnumerateArray());

        if (searchScenario == ResearchSearchScenario.OpenAiEstimatedNoActual)
        {
            Assert.Equal(1, result.SearchHttpRequests);
            Assert.Equal("estimated_only", evidence.Search.GetProperty("status").GetString());
            Assert.Equal("Estimated", evidence.Search.GetProperty("costBasis").GetString());
            Assert.Equal(JsonValueKind.Null, evidence.Search.GetProperty("reportedAmount").ValueKind);
        }
        if (searchScenario == ResearchSearchScenario.NonUsdActual)
            Assert.Equal("EUR", evidence.Search.GetProperty("reportedCurrency").GetString());
        if (searchScenario == ResearchSearchScenario.CumulativeScope)
            Assert.Equal("stage_cost_scope_unproven", evidence.Search.GetProperty("issue").GetString());
        if (searchScenario == ResearchSearchScenario.ConflictingProviderAmounts)
            Assert.Equal("conflicting_actual_amounts", evidence.Search.GetProperty("issue").GetString());
    }

    [Theory]
    [InlineData(ResearchSearchScenario.SearchTimedOut, GenerationJobErrorCodes.ResearchSearchFailed)]
    [InlineData(ResearchSearchScenario.SearchUnauthorized, GenerationJobErrorCodes.ResearchSearchUnavailable)]
    [InlineData(ResearchSearchScenario.SearchRateLimited, GenerationJobErrorCodes.ResearchSearchUnavailable)]
    [InlineData(ResearchSearchScenario.SearchMalformed, GenerationJobErrorCodes.ResearchSearchFailed)]
    public async Task First_search_failure_without_a_receipt_keeps_cost_unknown_and_blocks_a_paid_retry(
        ResearchSearchScenario scenario, string expectedError)
    {
        using var factory = new ResearchMultiStageUsageApiFactory(scenario, false, false);
        using var client = factory.CreateClient();
        var terminal = await RunResearchAndWaitAsync(client);
        Assert.Equal("Failed", terminal.Status);
        Assert.Equal(expectedError, terminal.ErrorCode);
        Assert.Equal(1, factory.SearchHttpRequests);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(row => row.GenerationJobId == terminal.Id);
        Assert.False(attempt.ActualProviderCostKnown);
        Assert.Null(attempt.ActualProviderCostUsd);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        Assert.Null(attempt.ProviderSpendReceiptId);
        Assert.Null(attempt.ProviderSpendReceiptDigest);
        Assert.Null(attempt.ProviderSpendReceiptKind);
        Assert.Null(attempt.ProviderSpendReceiptCurrency);
        Assert.Null(attempt.ProviderSpendReceiptSource);
        Assert.Null(attempt.ProviderSpendReceiptVerifiedAt);
        var reservation = await db.UsageTransactions.AsNoTracking().SingleAsync(row => row.GenerationJobId == terminal.Id);
        Assert.Equal(UsageTransactionStatus.Pending, reservation.Status);
        Assert.False(reservation.ProviderCostKnown);
        Assert.Equal(UsageCostBasis.Unknown, reservation.CostBasis);
        Assert.False(reservation.IsBillable);
        Assert.Equal(0m, reservation.ChargedAmount);
        Assert.NotNull(reservation.EstimatedProviderCostUsd);
        Assert.Equal(GenerationProviderAttemptStatus.SpendPending, attempt.Status);
        Assert.Equal(reservation.EstimatedProviderCostUsd, attempt.EstimatedProviderCostUsd);
        Assert.False(attempt.ProviderSpendReceiptVerified);
        var evidence = ReadCostEvidence(reservation.SafeMetadataJson);
        Assert.Equal("incomplete", evidence.Total.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, evidence.Search.GetProperty("reportedAmount").ValueKind);
        Assert.Equal("report_not_attempted", evidence.Report.GetProperty("issue").GetString());

        client.DefaultRequestHeaders.Add("Idempotency-Key", $"retry-{terminal.Id:N}");
        using var retry = await SendWithCsrfAsync(client, HttpMethod.Post, $"/api/generation/jobs/{terminal.Id}/retry", new {});
        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, (await retry.Content.ReadFromJsonAsync<ErrorEnvelope>())?.Error.Code);
        Assert.False(await db.GenerationJobs.AnyAsync(job => job.RetryOfJobId == terminal.Id));
        Assert.Equal(1, factory.SearchHttpRequests);
    }

    private static async Task<(GenerationJobDto Job, UsageTransaction Usage, GenerationProviderAttempt Attempt, int SearchHttpRequests)> RunResearchAsync(
        ResearchSearchScenario searchScenario,
        bool failDocx,
        bool failOutputPublication = false,
        string? reportResponse = null)
    {
        using var factory = new ResearchMultiStageUsageApiFactory(searchScenario, failDocx, failOutputPublication, reportResponse);
        using var client = factory.CreateClient();
        var terminal = await RunResearchAndWaitAsync(client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var usage = await db.UsageTransactions.AsNoTracking().SingleAsync(item => item.GenerationJobId == terminal.Id);
        var attempt = await db.GenerationProviderAttempts.AsNoTracking().SingleAsync(item => item.GenerationJobId == terminal.Id);
        return (terminal, usage, attempt, factory.SearchHttpRequests);
    }

    private static async Task<GenerationJobDto> RunResearchAndWaitAsync(HttpClient client)
    {
        var auth = await RegisterAsync(client);
        var created = await SendWithCsrfAsync<CreateResearchGenerationResponse>(client, HttpMethod.Post, "/api/research-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            question = "Compare current solar opportunities and risks",
            depth = "standard",
            reportType = "research_report",
            language = "en",
            useWebSources = true,
            attachmentIds = Array.Empty<Guid>(),
        });
        return await WaitForTerminalAsync(client, created.Job.Id);
    }

    private static (JsonElement Search, JsonElement Report, JsonElement Total) ReadCostEvidence(string? safeMetadataJson)
    {
        Assert.False(string.IsNullOrWhiteSpace(safeMetadataJson));
        using var document = JsonDocument.Parse(safeMetadataJson!);
        var evidence = document.RootElement.GetProperty("stageCostEvidence");
        return (evidence.GetProperty("search").Clone(), evidence.GetProperty("report").Clone(), evidence.GetProperty("total").Clone());
    }

    private static async Task<AuthResponse> RegisterAsync(HttpClient client)
    {
        using var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Research Usage Tester",
            email = $"research-usage-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static async Task<GenerationJobDto> WaitForTerminalAsync(HttpClient client, Guid id)
    {
        for (var attempt = 0; attempt < 160; attempt++)
        {
            using var response = await client.GetAsync($"/api/generation/jobs/{id}");
            if (response.IsSuccessStatusCode)
            {
                var current = await response.Content.ReadFromJsonAsync<GenerationJobDto>();
                if (current is not null && current.Status is "Succeeded" or "Failed" or "Cancelled") return current;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("Research job did not reach a terminal state.");
    }

    private static async Task<T> SendWithCsrfAsync<T>(HttpClient client, HttpMethod method, string path, object body)
    {
        using var response = await SendWithCsrfAsync(client, method, path, body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    public enum ResearchSearchScenario
    {
        ActualUsd,
        OpenAiEstimatedNoActual,
        SearchTimedOut,
        SearchUnauthorized,
        SearchRateLimited,
        SearchMalformed,
        MissingUsd,
        EstimatedUsd,
        NonUsdActual,
        WrongStageIdentity,
        CumulativeScope,
        ConflictingProviderAmounts,
    }
}

internal sealed class ResearchMultiStageUsageApiFactory(
    ResearchMultiStageUsageAccountingTests.ResearchSearchScenario searchScenario,
    bool failDocx,
    bool failOutputPublication,
    string? reportResponse = null) : GenerationJobsApiFactory
{
    private HttpClient? searchClient;
    private OpenAiSearchResponseHandler? searchHandler;

    public int SearchHttpRequests => searchHandler?.RequestCount ?? 0;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ResearchGeneration:Enabled", "true");
        builder.UseSetting("ResearchGeneration:MaxSourceCount", "8");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IResearchSearchProvider>();
            services.AddSingleton<IResearchSearchProvider>(provider =>
            {
                if (searchScenario is ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.OpenAiEstimatedNoActual
                    or ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchTimedOut
                    or ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchUnauthorized
                    or ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchRateLimited
                    or ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchMalformed)
                {
                    searchHandler = new OpenAiSearchResponseHandler(searchScenario);
                    searchClient = new HttpClient(searchHandler);
                    return new OpenAiResearchSearchProvider(
                        searchClient,
                        Options.Create(new AiOptions
                        {
                            OpenAI = new OpenAiOptions { Enabled = true, ApiKey = "provider-free-test-key", BaseUrl = "https://unit.test/v1" },
                        }),
                        Options.Create(new ResearchGenerationOptions { SearchModel = "gpt-5.5", MaxSourceCount = 8 }),
                        provider.GetRequiredService<ILogger<OpenAiResearchSearchProvider>>());
                }

                return new StageOnlyResearchSearchProvider(searchScenario);
            });

            services.RemoveAll<IResearchReportProvider>();
            if (reportResponse is null)
                services.AddSingleton<IResearchReportProvider, StageOnlyResearchReportProvider>();
            else
                services.AddSingleton<IResearchReportProvider>(provider => new AiResearchReportProvider(
                    new ReceivedResearchChatResponse(reportResponse), provider.GetRequiredService<IResearchPromptBuilder>()));
            services.RemoveAll<IGenerationJobHandler>();
            services.AddScoped<ResearchGenerationJobHandler>();
            services.AddScoped<IGenerationJobHandler>(provider => new SyntheticResearchAttemptHandler(
                provider.GetRequiredService<ResearchGenerationJobHandler>()));
            services.RemoveAll<IProviderAccountScopeResolver>();
            services.AddSingleton<IProviderAccountScopeResolver, SyntheticResearchAccountScopeResolver>();
            services.RemoveAll<IProviderSpendReceiptVerifier>();
            services.AddSingleton<IProviderSpendReceiptVerifier, SyntheticResearchSpendReceiptVerifier>();
            services.RemoveAll<IDocumentRenderer>();
            if (failDocx) services.AddSingleton<IDocumentRenderer, FailDocxRenderer>();
            else services.AddSingleton<IDocumentRenderer, DocumentRenderer>();
            if (failOutputPublication)
            {
                services.RemoveAll<IGeneratedAssetPublisher>();
                services.AddSingleton<IGeneratedAssetPublisher, FailingResearchOutputPublisher>();
            }
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) searchClient?.Dispose();
    }
}

internal sealed class StageOnlyResearchSearchProvider(
    ResearchMultiStageUsageAccountingTests.ResearchSearchScenario scenario) : IResearchSearchProvider
{
    public Task<ResearchSearchResult> SearchAsync(ResearchSearchRequest request, ResearchGenerationOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sources = new[]
        {
            NewSource("S1", "https://example.gov/solar", "Official energy evidence", 1, request.Plan.SearchQueries[0]),
            NewSource("S2", "https://example.org/market", "Independent market evidence", 2, request.Plan.SearchQueries[0]),
        };
        var evidence = sources.Select(source => new ResearchEvidenceCandidate(source.CitationId, "market evidence", source.ExtractedText!, null, null)).ToArray();
        var (actual, estimated, currency, costBasis, scope, reported) = scenario switch
        {
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.ActualUsd => (0.04m, (decimal?)null, "USD", UsageCostBasis.Actual, "stage", (decimal?)0.04m),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.MissingUsd => ((decimal?)null, (decimal?)null, "USD", UsageCostBasis.Unknown, "stage", (decimal?)null),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.EstimatedUsd => ((decimal?)null, 0.04m, "USD", UsageCostBasis.Estimated, "stage", (decimal?)null),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.NonUsdActual => (0.04m, (decimal?)null, "EUR", UsageCostBasis.Actual, "stage", (decimal?)0.04m),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.WrongStageIdentity => (0.04m, (decimal?)null, "USD", UsageCostBasis.Actual, "stage", (decimal?)0.04m),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.CumulativeScope => (0.04m, (decimal?)null, "USD", UsageCostBasis.Actual, "cumulative", (decimal?)0.04m),
            ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.ConflictingProviderAmounts => (0.04m, (decimal?)null, "USD", UsageCostBasis.Actual, "stage", (decimal?)0.05m),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        var stage = scenario == ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.WrongStageIdentity ? "report" : "search";
        var metadata = JsonSerializer.Serialize(new { researchStage = stage, providerCostScope = scope });
        var usage = new AiUsageMetadata(
            "synthetic-search",
            "synthetic-search-model",
            10,
            null,
            5,
            estimated,
            actual,
            12,
            "completed",
            false,
            Currency: currency,
            CostBasis: costBasis,
            SafeMetadataJson: metadata)
        {
            ProviderReport = reported.HasValue ? (reported, currency) : null,
        };
        return Task.FromResult(new ResearchSearchResult(sources, evidence, usage));
    }

    private static ResearchSourceCandidate NewSource(string id, string url, string text, int rank, string query) =>
        new(id, url, url, text, new Uri(url).Host, "Synthetic publisher", null, DateTime.UtcNow, "web", text, text, query, rank, true, null);
}

internal sealed class StageOnlyResearchReportProvider : IResearchReportProvider
{
    private static readonly ResearchDraft Draft = new()
    {
        Title = "Solar opportunity report",
        Subtitle = "Provider-free accounting qualification",
        Language = "en",
        ExecutiveSummary = "The evidence supports an opportunity while leaving execution risks to review.",
        KeyFindings = [new ResearchReportBlock { Type = ResearchBlockTypes.KeyFinding, Text = "Official evidence identifies the opportunity.", CitationIds = ["S1"] }],
        Sections = [new ResearchSection { Heading = "Evidence and risk", Blocks = [new ResearchReportBlock { Type = ResearchBlockTypes.Paragraph, Text = "Independent evidence adds context.", CitationIds = ["S2"] }] }],
        Conclusion = "Review the source evidence before acting.",
        Sources = ["S1", "S2"],
    };

    public Task<ResearchReportProviderResult> GenerateAsync(ResearchReportPrompt prompt, ResearchGenerationOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var usage = new AiUsageMetadata(
            "synthetic-report",
            "unpriced-synthetic-report-model",
            null,
            null,
            null,
            null,
            0.06m,
            18,
            "stop",
            false,
            Currency: "USD",
            CostBasis: UsageCostBasis.Actual,
            SafeMetadataJson: JsonSerializer.Serialize(new { researchStage = "report", providerCostScope = "stage" }))
        {
            ProviderReport = (0.06m, "USD"),
        };
        return Task.FromResult(new ResearchReportProviderResult(Draft, usage));
    }
}

internal sealed class OpenAiSearchResponseHandler(ResearchMultiStageUsageAccountingTests.ResearchSearchScenario scenario) : HttpMessageHandler
{
    private int requestCount;
    public int RequestCount => Volatile.Read(ref requestCount);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref requestCount);
        Assert.Equal("https://unit.test/v1/responses", request.RequestUri?.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        using (var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult()))
        {
            Assert.Equal(1, payload.RootElement.GetProperty("max_tool_calls").GetInt32());
            Assert.Equal(6_000, payload.RootElement.GetProperty("max_output_tokens").GetInt32());
            Assert.Equal("required", payload.RootElement.GetProperty("tool_choice").GetString());
            Assert.Equal("default", payload.RootElement.GetProperty("tools")[0].GetProperty("return_token_budget").GetString());
        }
        switch (scenario)
        {
            case ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchTimedOut:
                throw new TaskCanceledException("Synthetic timeout after dispatch.");
            case ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchUnauthorized:
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            case ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchRateLimited:
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            case ResearchMultiStageUsageAccountingTests.ResearchSearchScenario.SearchMalformed:
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("malformed") });
        }
        const string response = """
        {"model":"gpt-5.5","usage":{"input_tokens":10,"output_tokens":5},"output":[{"type":"web_search_call","action":{"sources":[{"url":"https://example.gov/solar","title":"Official energy evidence"},{"url":"https://example.org/market","title":"Independent market evidence"}]}}]}
        """;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
    }
}

internal sealed class FailDocxRenderer : IDocumentRenderer
{
    public RenderedDocument RenderDocx(DocumentDraft draft, DocumentGenerationInput input, DocumentGenerationOptions options) =>
        throw new InvalidOperationException("provider-free synthetic DOCX render failure");

    public RenderedDocument RenderPdf(DocumentDraft draft, DocumentGenerationInput input, DocumentGenerationOptions options) =>
        throw new Xunit.Sdk.XunitException("PDF rendering should not run after DOCX rendering fails.");
}

internal sealed class FailingResearchOutputPublisher : IGeneratedAssetPublisher
{
    public Task<PreparedGenerationOutput> PrepareAsync(GenerationJob job, GenerationHandlerOutput output, CancellationToken cancellationToken = default) =>
        Task.FromException<PreparedGenerationOutput>(new InvalidOperationException("provider-free synthetic output publication failure"));

    public Task DiscardAsync(PreparedGenerationOutput publication, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class ReceivedResearchChatResponse(string content) : IChatCompletionService
{
    public IAsyncEnumerable<AiStreamEvent> StreamAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<AiGenerationResult> CompleteAsync(AiChatRequest request, CancellationToken cancellationToken = default)
    {
        var usage = new AiUsageMetadata("synthetic-report", "synthetic-model", null, null, null, null, 0.06m,
            18, "stop", false, Currency: "USD", CostBasis: UsageCostBasis.Actual) { ProviderReport = (0.06m, "USD") };
        return Task.FromResult(new AiGenerationResult(content, usage));
    }
}
