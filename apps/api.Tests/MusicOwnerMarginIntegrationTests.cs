using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Taslim.Api.Authorization;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Music;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class MusicOwnerMarginApiFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;
}

public sealed class PaidMusicOwnerMarginApiFactory : GenerationJobsApiFactory
{
    protected override bool WorkerEnabled => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("MusicGeneration:Enabled", "true");
        builder.UseSetting("MusicGeneration:ProviderKey", "mubert");
        builder.UseSetting("MusicGeneration:Model", "owner-margin-test-model");
    }
}

/// <summary>
/// End-to-end API test for the currently configured immutable-subject + active-admin owner rule.
/// The test-only setting is supplied before the owner policy is first resolved; production code
/// captures the configured subject through IOptions and never derives it from a request or workspace.
/// </summary>
public sealed class MusicOwnerMarginApiIntegrationTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private readonly MusicOwnerMarginApiFactory factory;

    public MusicOwnerMarginApiIntegrationTests(MusicOwnerMarginApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Owner_margin_endpoint_is_owner_only_csrf_protected_validated_audited_and_compare_and_swap_safe()
    {
        using var ownerClient = factory.CreateClient();
        var owner = await RegisterAsync(ownerClient, $"music-margin-owner-{Guid.NewGuid():N}@example.com");
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        await AddAdminRoleAsync(owner.User.Id);

        var initial = await ownerClient.GetFromJsonAsync<JsonElement>("/api/admin/owner/music-margin");
        Assert.Equal(30m, initial.GetProperty("minimumMarginPercent").GetDecimal());
        Assert.Single(initial.EnumerateObject());

        using (var missingCsrf = new HttpRequestMessage(HttpMethod.Put, "/api/admin/owner/music-margin")
        {
            Content = JsonContent.Create(new { minimumMarginPercent = 40m, expectedMarginPercent = 30m }),
        })
        {
            var response = await ownerClient.SendAsync(missingCsrf);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        foreach (var invalid in new[] { -0.01m, 100.01m })
        {
            var response = await PutWithCsrfAsync(ownerClient, new { minimumMarginPercent = invalid, expectedMarginPercent = 30m });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var updated = await PutWithCsrfAsync(ownerClient, new { minimumMarginPercent = 42.5m, expectedMarginPercent = 30m });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var updateBody = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(42.5m, updateBody.GetProperty("minimumMarginPercent").GetDecimal());
        Assert.Single(updateBody.EnumerateObject());

        var stale = await PutWithCsrfAsync(ownerClient, new { minimumMarginPercent = 15m, expectedMarginPercent = 30m });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var staleBody = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(42.5m, staleBody.GetProperty("minimumMarginPercent").GetDecimal());
        Assert.Single(staleBody.EnumerateObject());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            var setting = await db.MusicOwnerMarginSettings.AsNoTracking().SingleAsync();
            Assert.Equal(MusicOwnerMarginDefaults.SingletonId, setting.Id);
            Assert.Equal(42.5m, setting.MinimumMarginPercent);
            var audits = await db.AdminOperationAuditEvents.AsNoTracking()
                .Where(item => item.Action == AdminOperationActions.UpdateMusicOwnerMargin)
                .OrderBy(item => item.CreatedAt)
                .ToListAsync();
            Assert.Equal(2, audits.Count); // invalid and CSRF-rejected requests are not persisted.
            var successful = Assert.Single(audits, item => item.Outcome == AdminOperationOutcomes.Succeeded);
            Assert.Equal(owner.User.Id, successful.ActorUserId);
            Assert.Equal("music_owner_margin_setting", successful.TargetType);
            Assert.Equal("minimumMarginPercent=30", successful.BeforeState);
            Assert.Equal("minimumMarginPercent=42.5", successful.AfterState);
            Assert.Contains(audits, item => item.Outcome == AdminOperationOutcomes.Conflict
                && item.BeforeState == "minimumMarginPercent=42.5"
                && item.AfterState == "minimumMarginPercent=15");
        }

        using var ordinaryWorkspaceOwner = factory.CreateClient();
        await RegisterAsync(ordinaryWorkspaceOwner, $"music-margin-workspace-owner-{Guid.NewGuid():N}@example.com");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ordinaryWorkspaceOwner.GetAsync("/api/admin/owner/music-margin")).StatusCode);

        using var adminClient = factory.CreateClient();
        var generalAdmin = await RegisterAsync(adminClient, $"music-margin-admin-{Guid.NewGuid():N}@example.com");
        await AddAdminRoleAsync(generalAdmin.User.Id);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await adminClient.GetAsync("/api/admin/owner/music-margin")).StatusCode);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/admin/owner/music-margin")).StatusCode);
    }

    private async Task AddAdminRoleAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.RoleManager<Microsoft.AspNetCore.Identity.IdentityRole<Guid>>>();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        if (!await roleManager.RoleExistsAsync(AdminPolicies.Role))
            Assert.True((await roleManager.CreateAsync(new Microsoft.AspNetCore.Identity.IdentityRole<Guid>(AdminPolicies.Role))).Succeeded);
        var user = await userManager.FindByIdAsync(userId.ToString("D"));
        Assert.NotNull(user);
        Assert.True((await userManager.AddToRoleAsync(user!, AdminPolicies.Role)).Succeeded);
    }

    internal static async Task<AuthResponse> RegisterAsync(HttpClient client, string email)
    {
        var response = await SendWithCsrfAsync(client, HttpMethod.Post, "/api/auth/register", new
        {
            displayName = "Music Margin Test",
            email,
            password = "StrongPassword!123",
            preferredLanguage = "en",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private static Task<HttpResponseMessage> PutWithCsrfAsync(HttpClient client, object payload) =>
        SendWithCsrfAsync(client, HttpMethod.Put, "/api/admin/owner/music-margin", payload);

    internal static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient client, HttpMethod method, string path, object payload)
    {
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        using var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        return await client.SendAsync(request);
    }
}

public sealed class MusicOwnerMarginMissingSubjectIntegrationTests : IClassFixture<MusicOwnerMarginApiFactory>
{
    private readonly MusicOwnerMarginApiFactory factory;

    public MusicOwnerMarginMissingSubjectIntegrationTests(MusicOwnerMarginApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Active_general_admin_is_not_a_platform_owner_when_configured_subject_is_missing()
    {
        using var client = factory.CreateClient();
        var auth = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(client, $"music-margin-no-subject-{Guid.NewGuid():N}@example.com");
        using var scope = factory.Services.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.RoleManager<Microsoft.AspNetCore.Identity.IdentityRole<Guid>>>();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        if (!await roleManager.RoleExistsAsync(AdminPolicies.Role))
            Assert.True((await roleManager.CreateAsync(new Microsoft.AspNetCore.Identity.IdentityRole<Guid>(AdminPolicies.Role))).Succeeded);
        var user = await userManager.FindByIdAsync(auth.User.Id.ToString("D"));
        Assert.NotNull(user);
        Assert.True((await userManager.AddToRoleAsync(user!, AdminPolicies.Role)).Succeeded);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.GetAsync("/api/admin/owner/music-margin")).StatusCode);
    }
}

public sealed class MusicPaidOwnerMarginBoundaryIntegrationTests : IClassFixture<PaidMusicOwnerMarginApiFactory>
{
    private readonly PaidMusicOwnerMarginApiFactory factory;

    public MusicPaidOwnerMarginBoundaryIntegrationTests(PaidMusicOwnerMarginApiFactory factory)
    {
        this.factory = factory;
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TaslimDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Real_paid_provider_reservation_and_dispatch_fail_closed_before_provider_transport()
    {
        using var client = factory.CreateClient();
        var auth = await MusicOwnerMarginApiIntegrationTests.RegisterAsync(client, $"music-margin-boundary-{Guid.NewGuid():N}@example.com");
        var created = await MusicOwnerMarginApiIntegrationTests.SendWithCsrfAsync(client, HttpMethod.Post, "/api/music-generation/jobs", new
        {
            workspaceId = auth.PersonalWorkspace.Id,
            title = "Margin gate",
            description = "A focused test of the paid Music owner-margin gate.",
            purpose = "Ensure unproven revenue or maximum never reaches a provider.",
            genre = "cinematic",
            mood = "calm",
            durationSeconds = 30,
            vocalPreference = "instrumental",
            language = "auto",
        });
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var response = (await created.Content.ReadFromJsonAsync<CreateMusicGenerationResponse>())!;
        GenerationJob job;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
            job = await db.GenerationJobs.SingleAsync(item => item.Id == response.Job.Id);
            var budget = scope.ServiceProvider.GetRequiredService<IGenerationBudgetService>();
            var reserveFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => budget.BeginAttemptAsync(
                job,
                "mubert",
                "owner-margin-test-model",
                new GenerationCostEstimate(true, 0.05m, UsageCurrencies.Usd, "test", DateTime.UtcNow, "test", [])));
            Assert.Equal("MUSIC_MARGIN_REVENUE_UNPROVEN", reserveFailure.Code);
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(item => item.GenerationJobId == job.Id));

            // Unknown future adapters must be guarded even before they are registered as known
            // billable vendors. Reject before an attempt is persisted or a provider can be called.
            var futureProvider = new FuturePaidMusicProvider();
            var futureBudget = new GenerationBudgetService(
                db,
                Options.Create(new GenerationBudgetOptions()),
                NullLogger<GenerationBudgetService>.Instance,
                scope.ServiceProvider.GetRequiredService<IMusicOwnerMarginService>(),
                [futureProvider],
                Options.Create(new MusicGenerationOptions { Enabled = true, ProviderKey = futureProvider.Key }));
            var unknownProviderFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => futureBudget.BeginAttemptAsync(
                job,
                "selected",
                "owner-margin-test-model",
                new GenerationCostEstimate(true, 0.05m, UsageCurrencies.Usd, "test", DateTime.UtcNow, "test", [])));
            Assert.Equal("MUSIC_MARGIN_REVENUE_UNPROVEN", unknownProviderFailure.Code);
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(item => item.GenerationJobId == job.Id));

            var futureHandler = new MusicGenerationJobHandler(
                [futureProvider],
                Options.Create(new MusicGenerationOptions { Enabled = true, ProviderKey = futureProvider.Key }),
                NullLogger<MusicGenerationJobHandler>.Instance,
                scope.ServiceProvider.GetRequiredService<IMusicOwnerMarginService>());
            var unknownDispatchFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => futureHandler.ExecuteAsync(
                job,
                new Progress<int>(),
                CancellationToken.None));
            Assert.Equal("MUSIC_MARGIN_REVENUE_UNPROVEN", unknownDispatchFailure.Code);
            Assert.Equal(0, futureProvider.Calls);

            var unwiredBudget = new GenerationBudgetService(
                db,
                Options.Create(new GenerationBudgetOptions()),
                NullLogger<GenerationBudgetService>.Instance);
            var unwiredReserveFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => unwiredBudget.BeginAttemptAsync(
                job,
                "mubert",
                "owner-margin-test-model",
                new GenerationCostEstimate(true, 0.05m, UsageCurrencies.Usd, "test", DateTime.UtcNow, "test", [])));
            Assert.Equal("MUSIC_MARGIN_POLICY_UNAVAILABLE", unwiredReserveFailure.Code);

            var handler = scope.ServiceProvider.GetServices<IGenerationJobHandler>()
                .OfType<MusicGenerationJobHandler>()
                .Single();
            var dispatchFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => handler.ExecuteAsync(
                job,
                new Progress<int>(),
                CancellationToken.None));
            Assert.Equal("MUSIC_MARGIN_REVENUE_UNPROVEN", dispatchFailure.Code);
            Assert.False(await db.GenerationProviderAttempts.AnyAsync(item => item.GenerationJobId == job.Id));

            var unwiredHandler = new MusicGenerationJobHandler(
                scope.ServiceProvider.GetServices<IMusicGenerationProvider>(),
                scope.ServiceProvider.GetRequiredService<IOptions<MusicGenerationOptions>>(),
                NullLogger<MusicGenerationJobHandler>.Instance);
            var unwiredDispatchFailure = await Assert.ThrowsAsync<GenerationBudgetRejectedException>(() => unwiredHandler.ExecuteAsync(
                job,
                new Progress<int>(),
                CancellationToken.None));
            Assert.Equal("MUSIC_MARGIN_POLICY_UNAVAILABLE", unwiredDispatchFailure.Code);

            // A stale job provider must never be written as the provider that received a
            // new submission. Recovery may only query the adapter bound at attempt creation.
            var fake = new NonBillableMusicProbe();
            var safeBudget = new GenerationBudgetService(
                db,
                Options.Create(new GenerationBudgetOptions()),
                NullLogger<GenerationBudgetService>.Instance,
                scope.ServiceProvider.GetRequiredService<IMusicOwnerMarginService>(),
                [fake],
                Options.Create(new MusicGenerationOptions { Enabled = true, ProviderKey = fake.Key }));
            var boundAttempt = await safeBudget.BeginAttemptAsync(
                job, "stale-provider", "test-model",
                new GenerationCostEstimate(true, 0.05m, UsageCurrencies.Usd, "test", DateTime.UtcNow, "test", []));
            Assert.Equal(fake.Key, boundAttempt.Provider);
            Assert.Contains("\"musicProviderBound\":true", boundAttempt.SafeMetadataJson);
            boundAttempt.ProviderExecutionId = "opaque-operation-id";
            await db.SaveChangesAsync();

            var bound = await GenerationJobWorker.ReadMusicSubmissionEvidenceAsync(db, job, job.ConcurrencyToken, CancellationToken.None);
            Assert.Equal(fake.Key, bound.Provider);
            Assert.Equal("opaque-operation-id", bound.OperationId);
            var other = new FuturePaidMusicProvider();
            Assert.Same(fake, GenerationJobWorker.MatchMusicProvider([fake, other], bound.Provider));
            Assert.Null(GenerationJobWorker.MatchMusicProvider([other], bound.Provider));

            // Even a legacy row with a plausible provider name was not reliably bound.
            // It must remain unconfirmed instead of querying today's configured vendor.
            boundAttempt.SafeMetadataJson = "{\"musicDispatchProtocol\":\"durable_marker_v1\"}";
            await db.SaveChangesAsync();
            var legacy = await GenerationJobWorker.ReadMusicSubmissionEvidenceAsync(db, job, job.ConcurrencyToken, CancellationToken.None);
            Assert.True(legacy.DispatchMarkerOnly);
            Assert.Null(legacy.OperationId);
            Assert.Null(legacy.Provider);

            // A vendor ID may share its first 240 characters with a different operation. Never
            // persist or later query that prefix as if it were the submitted operation.
            boundAttempt.ProviderExecutionId = "taslim:dispatch-pending";
            boundAttempt.SafeMetadataJson = "{\"musicDispatchProtocol\":\"durable_marker_v1\",\"musicProviderBound\":true}";
            await db.SaveChangesAsync();
            var worker = new GenerationJobWorker(
                scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new GenerationJobOptions()),
                NullLogger<GenerationJobWorker>.Instance);
            await Assert.ThrowsAsync<MusicProviderSubmissionUnconfirmedException>(() =>
                worker.StampAcceptedSubmissionAsync(db, boundAttempt.Id, job.ConcurrencyToken, new string('x', 241), CancellationToken.None));
            await db.Entry(boundAttempt).ReloadAsync();
            Assert.Equal("taslim:dispatch-pending", boundAttempt.ProviderExecutionId);
            Assert.False(GenerationJobWorker.IsSafeMusicRetryEvidence(boundAttempt.ProviderExecutionId, boundAttempt.SafeMetadataJson));
            var tooLong = await GenerationJobWorker.ReadMusicSubmissionEvidenceAsync(db, job, job.ConcurrencyToken, CancellationToken.None);
            Assert.True(tooLong.DispatchMarkerOnly);
            Assert.Null(tooLong.OperationId);
        }
    }
}

public sealed class MusicOwnerMarginPolicyTests
{
    [Fact]
    public void Maximum_provider_spend_is_net_revenue_after_fees_times_one_minus_margin()
    {
        var evidence = new MusicOwnerMarginEvidence(
            NetRevenueAfterFeesProven: true,
            NetRevenueAfterFeesUsd: 100m,
            CumulativeMaximumProviderCostProven: true,
            CumulativeMaximumProviderCostUsd: 70m,
            IncludesAllPendingAndUnknownOutcomes: true);

        var exactBoundary = MusicOwnerMarginPolicy.Evaluate(30m, evidence);
        Assert.True(exactBoundary.Allowed);
        Assert.Equal(70m, exactBoundary.MaximumAllowedProviderCostUsd);

        var exceeded = MusicOwnerMarginPolicy.Evaluate(30m, evidence with { CumulativeMaximumProviderCostUsd = 70.01m });
        Assert.False(exceeded.Allowed);
        Assert.Equal("MUSIC_MINIMUM_MARGIN_NOT_MET", exceeded.RejectionCode);
    }

    [Fact]
    public void Unknown_revenue_or_unincluded_pending_maximum_is_never_authorized()
    {
        var unknownRevenue = MusicOwnerMarginPolicy.Evaluate(30m, null);
        Assert.False(unknownRevenue.Allowed);
        Assert.Equal("MUSIC_MARGIN_REVENUE_UNPROVEN", unknownRevenue.RejectionCode);

        var missingMaximum = new MusicOwnerMarginEvidence(
            NetRevenueAfterFeesProven: true,
            NetRevenueAfterFeesUsd: 100m,
            CumulativeMaximumProviderCostProven: true,
            CumulativeMaximumProviderCostUsd: 10m,
            IncludesAllPendingAndUnknownOutcomes: false);
        var unknownPending = MusicOwnerMarginPolicy.Evaluate(30m, missingMaximum);
        Assert.False(unknownPending.Allowed);
        Assert.Equal("MUSIC_MARGIN_MAXIMUM_UNPROVEN", unknownPending.RejectionCode);
    }
}


internal sealed class FuturePaidMusicProvider : IMusicGenerationProvider
{
    public string Key => "future-provider";
    public int Calls { get; private set; }

    public Task<MusicProviderResult> GenerateAsync(MusicGenerationInput request, CancellationToken cancellationToken = default)
    {
        Calls++;
        throw new InvalidOperationException("A future paid provider was dispatched without evidence.");
    }
}


internal sealed class NonBillableMusicProbe : IMusicGenerationProvider, INonBillableMusicGenerationProvider
{
    public string Key => "nonbillable-probe";

    public Task<MusicProviderResult> GenerateAsync(MusicGenerationInput request, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("The nonbillable probe should not dispatch in this test.");
}
