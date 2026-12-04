using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Taslim.Api.Domain;
using Taslim.Api.Operations;
using Taslim.Api.Persistence;

namespace Taslim.Api.Authorization;

public static class FinancePolicies
{
    public const string View = "TaslimFinanceView";
    public const string Draft = "TaslimFinanceDraft";
    public const string Reconcile = "TaslimFinanceReconcile";
    public const string ManageAccess = "TaslimFinanceManageAccess";

    public static IServiceCollection AddFinanceAccess(this IServiceCollection services)
    {
        services.AddScoped<FinanceAccessService>();
        services.AddScoped<IAuthorizationHandler, FinanceAuthorizationHandler>();
        services.AddAuthorization(options =>
        {
            foreach (var permission in new[] { View, Draft, Reconcile })
                options.AddPolicy(permission, policy => policy.RequireAuthenticatedUser()
                    .AddRequirements(new FinanceRequirement(permission)));
            options.AddPolicy(ManageAccess, policy => policy.RequireAuthenticatedUser()
                .AddRequirements(new AdminUsageRequirement(), new ConfiguredPlatformOwnerRequirement()));
        });
        return services;
    }
}

public sealed record FinanceCapabilities(bool CanView, bool CanReconcile, bool CanCreateDrafts, bool CanManageAccess)
{
    public static readonly FinanceCapabilities None = new(false, false, false, false);
    public static readonly FinanceCapabilities Owner = new(true, true, true, true);
}

public sealed record FinanceGrant(Guid UserId, string Email, bool IsOwner, bool IsEligible, bool CanView, bool CanReconcile, bool CanCreateDrafts);

public sealed record FinanceRequirement(string Permission) : IAuthorizationRequirement;

public sealed class FinanceAuthorizationHandler(FinanceAccessService access) : AuthorizationHandler<FinanceRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, FinanceRequirement requirement)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return;
        var ct = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        var rights = await access.GetCapabilitiesAsync(userId, ct);
        if (requirement.Permission switch
        {
            FinancePolicies.View => rights.CanView,
            FinancePolicies.Draft => rights.CanCreateDrafts,
            FinancePolicies.Reconcile => rights.CanReconcile,
            _ => false,
        }) context.Succeed(requirement);
    }
}

public sealed class FinanceAccessService(
    TaslimDbContext db,
    UserManager<ApplicationUser> users,
    IOptions<ConfiguredPlatformOwnerOptions> owner)
{
    private const string GrantType = "taslim.finance.permission";
    private const string View = "view";
    private const string Reconcile = "reconcile";
    private const string Draft = "draft";

    public async Task<FinanceCapabilities> GetCapabilitiesAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || !user.IsActive || !user.EmailConfirmed) return FinanceCapabilities.None;
        if (owner.Value.Matches(userId))
            return await users.IsInRoleAsync(user, AdminPolicies.Role) ? FinanceCapabilities.Owner : FinanceCapabilities.None;

        // Cookie claims can outlive revocation. Resolve these permissions from the grants on every request.
        return await ReadGrantsAsync(userId, ct);
    }

    public async Task<FinanceGrant?> FindGrantAsync(string email, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(email);
        if (user is null) return null;
        var eligible = user.IsActive && user.EmailConfirmed;
        var grants = eligible ? await GetCapabilitiesAsync(user.Id, ct) : await ReadGrantsAsync(user.Id, ct);
        return eligible || grants.CanView ? ToGrant(user, grants) : null;
    }

    public async Task<FinanceGrant?> SetGrantAsync(Guid targetId, Guid actorId, FinanceCapabilities desired,
        FinanceCapabilities expected, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(targetId.ToString());
        if (user is null) return null;
        if (owner.Value.Matches(targetId)) throw new FinanceAccessConflictException("FINANCE_OWNER_PROTECTED");

        var claims = await db.UserClaims.Where(c => c.UserId == targetId && c.ClaimType == GrantType).ToListAsync(ct);
        var previous = FromGrants(claims.Select(c => c.ClaimValue));
        if (!user.IsActive || !user.EmailConfirmed)
        {
            if (!previous.CanView) return null;
            if (desired.CanView) throw new FinanceAccessConflictException("FINANCE_USER_INELIGIBLE");
        }
        if (previous == desired) return ToGrant(user, desired);
        if (previous != expected) throw new FinanceAccessConflictException("FINANCE_ACCESS_CHANGED");

        var desiredValues = Values(desired);
        db.UserClaims.RemoveRange(claims);
        foreach (var value in desiredValues)
            db.UserClaims.Add(new IdentityUserClaim<Guid> { UserId = targetId, ClaimType = GrantType, ClaimValue = value });

        // Serialize concurrent edits against Identity's concurrency token, including when no grant exists yet.
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        db.AdminOperationAuditEvents.Add(new AdminOperationAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = actorId,
            TargetType = "finance_access",
            TargetId = targetId,
            Action = "update_finance_access",
            Outcome = AdminOperationOutcomes.Succeeded,
            BeforeState = string.Join(",", Values(previous)),
            AfterState = string.Join(",", desiredValues),
            CreatedAt = DateTime.UtcNow,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new FinanceAccessConflictException("FINANCE_ACCESS_CHANGED");
        }
        return ToGrant(user, desired);
    }

    private FinanceGrant ToGrant(ApplicationUser user, FinanceCapabilities rights) =>
        new(user.Id, user.Email!, owner.Value.Matches(user.Id), user.IsActive && user.EmailConfirmed, rights.CanView, rights.CanReconcile, rights.CanCreateDrafts);

    private async Task<FinanceCapabilities> ReadGrantsAsync(Guid userId, CancellationToken ct)
    {
        var grants = await db.UserClaims.AsNoTracking().Where(c => c.UserId == userId && c.ClaimType == GrantType)
            .Select(c => c.ClaimValue).ToListAsync(ct);
        return FromGrants(grants);
    }

    private static FinanceCapabilities FromGrants(IEnumerable<string?> grants)
    {
        var values = grants.ToHashSet(StringComparer.Ordinal);
        return values.Contains(View)
            ? new(true, values.Contains(Reconcile), values.Contains(Draft), false)
            : FinanceCapabilities.None;
    }

    private static List<string> Values(FinanceCapabilities rights)
    {
        List<string> values = [];
        if (rights.CanView) values.Add(View);
        if (rights.CanReconcile) values.Add(Reconcile);
        if (rights.CanCreateDrafts) values.Add(Draft);
        return values;
    }
}

public sealed class FinanceAccessConflictException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
