using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ResearchSocialHistoricalRetryTests(GenerationJobLeaseRecoveryStateFactory factory)
    : IClassFixture<GenerationJobLeaseRecoveryStateFactory>
{
    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Cancelled, GenerationJobErrorCodes.ResearchCancelled)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Cancelled, GenerationJobErrorCodes.SocialCancelled)]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationJobStatus.Failed, GenerationJobErrorCodes.Poisoned)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationJobStatus.Failed, GenerationJobErrorCodes.Poisoned)]
    public async Task Retry_of_legacy_terminal_job_with_unresolved_provider_attempt_creates_no_child(
        string jobType, GenerationJobStatus status, string errorCode)
    {
        using var client = factory.CreateClient();
        var sourceId = await SeedHistoricalJobAsync(client, jobType, status, errorCode,
            GenerationProviderAttemptStatus.Cancelled, knownZero: false);
        using var retry = await PostAsync(client, $"/api/generation/jobs/{sourceId}/retry",
            idempotencyKey: $"retry-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        var error = await retry.Content.ReadFromJsonAsync<ErrorEnvelope>();
        Assert.Equal(GenerationJobErrorCodes.ProviderOutcomeRetryBlocked, error?.Error.Code);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        Assert.False(await db.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
        var attempt = await db.GenerationProviderAttempts.SingleAsync(row => row.GenerationJobId == sourceId);
        Assert.False(attempt.ActualProviderCostKnown);
        Assert.Null(attempt.ActualProviderCostUsd);
    }

    [Theory]
    [InlineData(GenerationJobTypes.ResearchGenerate, GenerationProviderAttemptStatus.Rejected, false, GenerationJobErrorCodes.ProviderOutcomeRetryBlocked)]
    [InlineData(GenerationJobTypes.SocialGenerate, GenerationProviderAttemptStatus.Cancelled, true, GenerationJobErrorCodes.ProviderOutcomeRetryBlocked)]
    [InlineData(GenerationJobTypes.ResearchGenerate, null, false, GenerationJobErrorCodes.ProviderOutcomeRetryBlocked)]
    [InlineData(GenerationJobTypes.SystemTest, GenerationProviderAttemptStatus.Cancelled, false, GenerationJobErrorCodes.ProviderSpendReceiptRequired)]
    [InlineData(GenerationJobTypes.SystemTest, null, false, null)]
    public async Task Generic_retry_enforces_dedicated_routes_and_receipt_proof_and_allows_an_unattempted_system_job(
        string jobType, GenerationProviderAttemptStatus? attemptStatus, bool knownZero, string? expectedRejection)
    {
        using var client = factory.CreateClient();
        var sourceId = await SeedHistoricalJobAsync(client, jobType, GenerationJobStatus.Failed,
            GenerationJobErrorCodes.Poisoned, attemptStatus, knownZero);
        using var retry = await PostAsync(client, $"/api/generation/jobs/{sourceId}/retry",
            idempotencyKey: $"retry-{Guid.NewGuid():N}");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        if (expectedRejection is not null)
        {
            Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
            var error = await retry.Content.ReadFromJsonAsync<ErrorEnvelope>();
            Assert.Equal(expectedRejection, error?.Error.Code);
            Assert.False(await db.GenerationJobs.AnyAsync(job => job.RetryOfJobId == sourceId));
        }
        else
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
            var child = await retry.Content.ReadFromJsonAsync<GenerationJobDto>();
            Assert.NotNull(child);
            Assert.Equal(child.Id, await db.GenerationJobs.Where(job => job.RetryOfJobId == sourceId)
                .Select(job => job.Id).SingleAsync());
        }
    }

    private async Task<Guid> SeedHistoricalJobAsync(HttpClient client, string jobType,
        GenerationJobStatus status, string errorCode, GenerationProviderAttemptStatus? attemptStatus, bool knownZero)
    {
        using var registration = await PostAsync(client, "/api/auth/register", new
        {
            displayName = "Historical Retry Tester",
            email = $"historical-retry-{Guid.NewGuid():N}@example.com",
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        registration.EnsureSuccessStatusCode();
        var auth = await registration.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        var sourceIdempotencyKey = string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
            ? $"historical-source-{Guid.NewGuid():N}"
            : null;
        var inputJson = string.Equals(jobType, GenerationJobTypes.SocialGenerate, StringComparison.OrdinalIgnoreCase)
            ? SocialGenerationContractMapper.SerializeInput(SocialGenerationContractMapper.ToInput(new SocialGenerationRequest
                { WorkspaceId = auth.PersonalWorkspace.Id, Prompt = "Historical retry Social source" }))
            : "{}";
        using var creation = await PostAsync(client, "/api/generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            jobType,
            inputJson,
            title = "Historical claim recovery",
        }, idempotencyKey: sourceIdempotencyKey);
        creation.EnsureSuccessStatusCode();
        var created = await creation.Content.ReadFromJsonAsync<GenerationJobDto>();
        Assert.NotNull(created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var source = await db.GenerationJobs.SingleAsync(job => job.Id == created.Id);
        var claimToken = source.ConcurrencyToken;
        var now = DateTime.UtcNow;
        source.Status = status;
        source.ErrorCode = errorCode;
        source.CancellationRequested = status == GenerationJobStatus.Cancelled;
        source.StartedAt = now.AddMinutes(-3);
        source.CancelledAt = source.CancellationRequested ? now : null;
        source.FailedAt = status == GenerationJobStatus.Failed ? now : null;
        source.ClaimExpiresAt = null;
        source.ConcurrencyToken = Guid.NewGuid(); // Expired-claim recovery rotates the job token.
        if (attemptStatus.HasValue)
        {
            var rejected = attemptStatus.Value == GenerationProviderAttemptStatus.Rejected;
            var key = $"generation:{source.Id:N}:attempt:1";
            db.GenerationProviderAttempts.Add(new GenerationProviderAttempt
            {
                Id = Guid.NewGuid(), GenerationJobId = source.Id, JobConcurrencyToken = claimToken,
                IdempotencyKey = key, FinalizationKey = key, Capability = jobType, AttemptNumber = 1,
                Provider = "synthetic", ProviderExecutionId = rejected ? null : "synthetic-accepted",
                Status = attemptStatus.Value, ResultClassification = attemptStatus.Value.ToString(),
                ActualProviderCostKnown = knownZero, ActualProviderCostUsd = knownZero ? 0m : null,
                StartedAt = now.AddMinutes(-2), CompletedAt = now.AddMinutes(-1),
            });
        }
        await db.SaveChangesAsync();
        return source.Id;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path,
        object? payload = null, string? idempotencyKey = null)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        return await client.SendAsync(request);
    }
}
