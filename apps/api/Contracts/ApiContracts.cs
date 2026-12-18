using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Taslim.Api.Domain;

namespace Taslim.Api.Contracts;

public sealed record ErrorEnvelope(ErrorBody Error);

public sealed record ErrorBody(
    string Code,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string[]>? Fields = null);

public sealed record PasswordPolicyDto(
    int RequiredLength,
    bool RequireUppercase,
    bool RequireLowercase,
    bool RequireDigit,
    bool RequireNonAlphanumeric,
    int RequiredUniqueChars,
    bool PhoneRequired = false,
    bool PhoneAvailable = false);

public sealed record UserDto(
    Guid Id,
    string Email,
    string DisplayName,
    string PreferredLanguage,
    Guid PersonalWorkspaceId,
    DateTime CreatedAt,
    string DefaultGenerationLanguage = LanguageCodes.English,
    string TimeZone = "UTC",
    string OutputPreference = OutputPreferences.Balanced,
    bool IncludeSourceLinks = true,
    DateTime? OnboardingCompletedAt = null,
    string? OnboardingIntent = null,
    bool IsAdmin = false,
    bool AllowEconomyRender = false);

public sealed record WorkspaceSummaryDto(Guid Id, string Name, string Slug, string Type, string Role);

public sealed record AuthResponse(UserDto User, WorkspaceSummaryDto PersonalWorkspace);

public sealed class SendRegistrationCodeRequest
{
    [Required, StringLength(40)]
    public string Phone { get; set; } = string.Empty;

    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;
}

public sealed class RegisterRequest
{
    [StringLength(40)]
    public string? Phone { get; set; }

    public Guid? ChallengeId { get; set; }

    [StringLength(6)]
    public string? VerificationCode { get; set; }

    [Required, StringLength(120, MinimumLength = 2)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;

    [StringLength(32)]
    public string? PreferredLanguage { get; set; }
}

public sealed class LoginRequest
{
    [Required, EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string Password { get; set; } = string.Empty;
}

public sealed class UpdateProfileRequest
{
    [Required, StringLength(120, MinimumLength = 2)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, StringLength(32)]
    public string PreferredLanguage { get; set; } = LanguageCodes.English;

    [StringLength(5)]
    public string? DefaultGenerationLanguage { get; set; }

    [StringLength(100)]
    public string? TimeZone { get; set; }

    [StringLength(32)]
    public string? OutputPreference { get; set; }

    public bool? IncludeSourceLinks { get; set; }
    public bool? AllowEconomyRender { get; set; }
}

public sealed class CompleteOnboardingRequest
{
    [StringLength(120)]
    public string? DisplayName { get; set; }

    [Required, StringLength(32)]
    public string PreferredLanguage { get; set; } = LanguageCodes.English;

    [Required, StringLength(5)]
    public string DefaultGenerationLanguage { get; set; } = LanguageCodes.English;

    [StringLength(50)]
    public string? Intent { get; set; }
}

public sealed class ChangePasswordRequest
{
    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    public string NewPassword { get; set; } = string.Empty;
}

public sealed class ConfirmAdminEmailRequest
{
    [Required, StringLength(4096)]
    public string Token { get; set; } = string.Empty;
}

public sealed class ForgotPasswordRequest
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;
}

public sealed class ResetPasswordRequest
{
    [Required, EmailAddress, StringLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, StringLength(4096)]
    public string Token { get; set; } = string.Empty;

    [Required, StringLength(128)]
    public string NewPassword { get; set; } = string.Empty;
}

public sealed record ProjectDto(
    Guid Id,
    Guid WorkspaceId,
    string Name,
    string? Description,
    string? Instructions,
    string? ContextNotes,
    string Type,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ArchivedAt);

public sealed record ProjectOverviewCountsDto(
    int Files,
    int Assets,
    int Conversations,
    int Activity);

public sealed record ProjectOverviewDto(
    ProjectDto Project,
    WorkspaceSummaryDto Workspace,
    ProjectOverviewCountsDto Counts,
    IReadOnlyList<ConversationDto> Conversations,
    IReadOnlyList<ActivityItemDto> RecentActivity);

public sealed class CreateProjectRequest
{
    [Required, StringLength(160, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Description { get; set; }

    [StringLength(4000)]
    public string? Instructions { get; set; }

    [StringLength(8000)]
    public string? ContextNotes { get; set; }

    [StringLength(50)]
    public string? Type { get; set; }
}

public sealed class UpdateProjectRequest
{
    [Required, StringLength(160, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Description { get; set; }

    [StringLength(4000)]
    public string? Instructions { get; set; }

    [StringLength(8000)]
    public string? ContextNotes { get; set; }

    [StringLength(50)]
    public string? Type { get; set; }
}
