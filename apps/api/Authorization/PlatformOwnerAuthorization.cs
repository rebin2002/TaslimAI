using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Taslim.Api.Authorization;

/// <summary>
/// The configured subject is captured once through IOptions for the process lifetime. It is never
/// read from a workspace membership, request field, database-editable profile, or bootstrap list.
/// </summary>
public sealed class ConfiguredPlatformOwnerOptions
{
    public string? SubjectId { get; set; }
}

public sealed class ConfiguredPlatformOwnerRequirement : IAuthorizationRequirement;

public sealed class ConfiguredPlatformOwnerAuthorizationHandler(
    IOptions<ConfiguredPlatformOwnerOptions> options) : AuthorizationHandler<ConfiguredPlatformOwnerRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ConfiguredPlatformOwnerRequirement requirement)
    {
        var configuredText = options.Value.SubjectId;
        var principalText = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(configuredText, out var configuredSubjectId)
            && configuredSubjectId != Guid.Empty
            && Guid.TryParse(principalText, out var principalSubjectId)
            && principalSubjectId == configuredSubjectId)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
