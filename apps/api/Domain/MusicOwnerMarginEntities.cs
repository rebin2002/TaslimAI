namespace Taslim.Api.Domain;

public static class MusicOwnerMarginDefaults
{
    public const int SingletonId = 1;
    public const decimal MinimumMarginPercent = 30m;
}

/// <summary>
/// The single durable platform-wide Music owner margin setting. The row is seeded at 30 percent;
/// mutation is available only through the owner-authorized, audited API.
/// </summary>
public sealed class MusicOwnerMarginSetting
{
    public int Id { get; set; } = MusicOwnerMarginDefaults.SingletonId;
    public decimal MinimumMarginPercent { get; set; } = MusicOwnerMarginDefaults.MinimumMarginPercent;
}
