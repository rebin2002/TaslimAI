using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;

namespace Taslim.Api.Operations;

// Only non-secret policy values and model identifiers. Credentials remain with each adapter.
public sealed class ProviderRoutePolicy
{
    [Key, MaxLength(48)] public string Department { get; set; } = "";
    [ConcurrencyCheck] public Guid Revision { get; set; }
    public long LockVersion { get; set; }
    public string SettingsJson { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
}

[Index(nameof(Department), nameof(StartedUtc))]
public sealed class ProviderRouteAttempt
{
    public Guid Id { get; set; }
    [MaxLength(48)] public string Department { get; set; } = "";
    [MaxLength(200)] public string Route { get; set; } = "";
    public Guid Revision { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public bool? Succeeded { get; set; }
    [Precision(18,8)] public decimal ReservedUsd { get; set; }
    [Precision(18,8)] public decimal? ActualUsd { get; set; }
    [Precision(18,8)] public decimal QuotedUsd { get; set; }
}
