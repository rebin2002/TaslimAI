using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;
using static Taslim.Api.Tests.MusicOwnerMarginApiIntegrationTests;

namespace Taslim.Api.Tests;

public sealed class FinanceAccessTests
{
    private const string Root = "/api/admin/finance";
    private sealed record Rights(bool CanView = false, bool CanReconcile = false, bool CanCreateDrafts = false);
    private static object Change(Rights desired, Rights expected) => new { desired.CanView, desired.CanReconcile, desired.CanCreateDrafts, expected };

    [Fact]
    public async Task Owner_delegates_finance_without_granting_platform_admin_and_revocation_applies_to_same_session()
    {
        using var factory = new GenerationJobsNoWorkerFactory();
        using var ownerClient = factory.CreateClient();
        using var staffClient = factory.CreateClient();
        using var generalClient = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        var owner = await RegisterAsync(ownerClient, "finance-owner@example.com");
        var staff = await RegisterAsync(staffClient, "finance-staff@example.com");
        var admin = await RegisterAsync(generalClient, "finance-admin@example.com");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        using (var scope = factory.Services.CreateScope())
        {
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, owner.User.Email);
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, admin.User.Email);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await AdminTestUsers.ConfirmEmailAsync(users, (await users.FindByIdAsync(staff.User.Id.ToString()))!);
        }

        var grantPath = $"{Root}/access/{staff.User.Id}";
        var none = new Rights();
        var reader = new Rights(CanView: true);
        var view = Change(reader, none);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Root}/payments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await generalClient.GetAsync($"{Root}/payments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await generalClient.GetAsync($"{Root}/access?email={staff.User.Email}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staffClient.GetAsync($"{Root}/payments")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ownerClient.PutAsJsonAsync(grantPath, view)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendWithCsrfAsync(ownerClient, HttpMethod.Put, grantPath, view)).StatusCode);
        var grant = await ownerClient.GetFromJsonAsync<JsonElement>($"{Root}/access?email={staff.User.Email}");
        Assert.Equal(staff.User.Id, grant.GetProperty("userId").GetGuid());
        Assert.False(grant.GetProperty("isOwner").GetBoolean());
        Assert.True(grant.GetProperty("isEligible").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await staffClient.GetAsync($"{Root}/payments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staffClient.GetAsync("/api/admin/usage/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(staffClient, HttpMethod.Put, grantPath, view)).StatusCode);

        var emptyPayment = $"{Root}/payments/{Guid.NewGuid()}";
        var draft = new { iqdPerUsd = 1500m, rateSource = "Test statement" };
        var payout = new { payoutReference = "test-ref", payoutDate = "2026-01-01", netIqd = 1000m, feeIqd = 0m };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(staffClient, HttpMethod.Post, $"{emptyPayment}/draft", draft)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendWithCsrfAsync(staffClient, HttpMethod.Post, $"{emptyPayment}/reconcile", payout)).StatusCode);

        var reconciliationRights = new Rights(CanView: true, CanReconcile: true);
        var reconciler = Change(reconciliationRights, reader);
        Assert.Equal(HttpStatusCode.OK, (await SendWithCsrfAsync(ownerClient, HttpMethod.Put, grantPath, reconciler)).StatusCode);
        var caps = await staffClient.GetFromJsonAsync<JsonElement>($"{Root}/capabilities");
        Assert.True(caps.GetProperty("canReconcile").GetBoolean());
        Assert.False(caps.GetProperty("canCreateDrafts").GetBoolean());
        Assert.False(caps.GetProperty("canManageAccess").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await staffClient.PostAsJsonAsync($"{emptyPayment}/reconcile", payout)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendWithCsrfAsync(staffClient, HttpMethod.Post, $"{emptyPayment}/reconcile", payout)).StatusCode);

        var revoke = Change(none, reconciliationRights);
        Assert.Equal(HttpStatusCode.Conflict, (await SendWithCsrfAsync(ownerClient, HttpMethod.Put, $"{Root}/access/{owner.User.Id}", revoke)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendWithCsrfAsync(ownerClient, HttpMethod.Put, grantPath, revoke)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staffClient.GetAsync($"{Root}/payments")).StatusCode);

        using var auditScope = factory.Services.CreateScope();
        var finance = auditScope.ServiceProvider.GetRequiredService<FinanceAccessService>();
        var stale = await Assert.ThrowsAsync<FinanceAccessConflictException>(() => finance.SetGrantAsync(staff.User.Id, owner.User.Id,
            new(true, true, true, false), new(true, true, false, false), CancellationToken.None));
        Assert.Equal("FINANCE_ACCESS_CHANGED", stale.Code);
        var db = auditScope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        var audit = await db.AdminOperationAuditEvents.AsNoTracking()
            .Where(x => x.Action == "update_finance_access" && x.ActorUserId == owner.User.Id && x.TargetId == staff.User.Id)
            .ToListAsync();
        Assert.Equal(3, audit.Count);
        Assert.Contains(audit, x => x.BeforeState == "view,reconcile" && x.AfterState == "");
    }

    [Fact]
    public async Task Owner_can_clear_a_suspended_users_grant_before_reactivation()
    {
        using var factory = new GenerationJobsNoWorkerFactory();
        using var ownerClient = factory.CreateClient();
        using var staffClient = factory.CreateClient();
        var owner = await RegisterAsync(ownerClient, "finance-owner3@example.com");
        var staff = await RegisterAsync(staffClient, "finance-staff3@example.com");
        factory.Services.GetRequiredService<IConfiguration>()["Security:PlatformOwnerSubjectId"] = owner.User.Id.ToString("D");
        using (var scope = factory.Services.CreateScope())
        {
            await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, owner.User.Email);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await AdminTestUsers.ConfirmEmailAsync(users, (await users.FindByIdAsync(staff.User.Id.ToString()))!);
        }
        var path = $"{Root}/access/{staff.User.Id}";
        var reader = new Rights(CanView: true);
        Assert.Equal(HttpStatusCode.OK, (await SendWithCsrfAsync(ownerClient, HttpMethod.Put, path, Change(reader, new()))).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var target = (await users.FindByIdAsync(staff.User.Id.ToString()))!;
            target.IsActive = false;
            Assert.True((await users.UpdateAsync(target)).Succeeded);
        }
        var lookup = $"{Root}/access?email={staff.User.Email}";
        var disabledGrant = await ownerClient.GetFromJsonAsync<JsonElement>(lookup);
        Assert.False(disabledGrant.GetProperty("isEligible").GetBoolean());
        Assert.True(disabledGrant.GetProperty("canView").GetBoolean());
        var expand = await SendWithCsrfAsync(ownerClient, HttpMethod.Put, path, Change(new(CanView: true, CanCreateDrafts: true), reader));
        Assert.Equal(HttpStatusCode.Conflict, expand.StatusCode);
        var revoke = await SendWithCsrfAsync(ownerClient, HttpMethod.Put, path, Change(new(), reader));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        var revoked = await revoke.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(revoked.GetProperty("canView").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await ownerClient.GetAsync(lookup)).StatusCode);
    }

    [Fact]
    public async Task Unconfigured_owner_cannot_manage_grants_and_only_confirmed_active_accounts_can_exercise_them()
    {
        using var factory = new GenerationJobsNoWorkerFactory();
        using var ownerClient = factory.CreateClient();
        using var staffClient = factory.CreateClient();
        var owner = await RegisterAsync(ownerClient, "finance-owner2@example.com");
        var staff = await RegisterAsync(staffClient, "finance-staff2@example.com");
        using var scope = factory.Services.CreateScope();
        await AdminTestUsers.GrantConfirmedRoleAsync(scope.ServiceProvider, owner.User.Email);
        var db = scope.ServiceProvider.GetRequiredService<TaslimDbContext>();
        // Model an outstanding historical grant left on a subsequently unconfirmed or suspended account.
        db.UserClaims.Add(new IdentityUserClaim<Guid> { UserId = staff.User.Id, ClaimType = "taslim.finance.permission", ClaimValue = "view" });
        db.UserClaims.Add(new IdentityUserClaim<Guid> { UserId = staff.User.Id, ClaimType = "taslim.finance.permission", ClaimValue = "draft" });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await ownerClient.GetAsync($"{Root}/access?email={staff.User.Email}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staffClient.GetAsync($"{Root}/payments")).StatusCode);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(staff.User.Id.ToString()))!;
        await AdminTestUsers.ConfirmEmailAsync(users, user);
        var caps = await staffClient.GetFromJsonAsync<JsonElement>($"{Root}/capabilities");
        Assert.True(caps.GetProperty("canCreateDrafts").GetBoolean());
        Assert.False(caps.GetProperty("canReconcile").GetBoolean());
        var draftPath = $"{Root}/payments/{Guid.NewGuid()}/draft";
        Assert.Equal(HttpStatusCode.BadRequest, (await staffClient.PostAsJsonAsync(draftPath, new { iqdPerUsd = 1500, rateSource = "Test" })).StatusCode);
        user.IsActive = false;
        await users.UpdateAsync(user);
        var disabled = await staffClient.GetAsync($"{Root}/payments");
        Assert.Contains(disabled.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }
}
