using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PhoneNumbers;
using Taslim.Api.Persistence;

namespace Taslim.Api.Registration;

public sealed class PhoneRegistrationOptions
{
    public bool Required { get; set; }
    public bool WhatsAppOnlyConfirmed { get; set; }
    public string? ApiKey { get; set; }
    public string? HashKey { get; set; }
    // No provider calls until the operator explicitly sets a daily allowance.
    public int DailySendLimit { get; set; }
    public bool Ready => Required && WhatsAppOnlyConfirmed && !string.IsNullOrWhiteSpace(ApiKey)
        && DailySendLimit > 0 && HashKey?.Trim().Length >= 32;
}

public sealed class SignupOtpLimit
{
    public const int SingletonId = 1;
    public int Id { get; set; } = SingletonId;
    public int DailyLimit { get; set; }
    public Guid Revision { get; set; }
}

public sealed class SignupChallenge
{
    public Guid Id { get; set; }
    public required string PhoneHash { get; set; }
    public required string EmailHash { get; set; }
    public required byte[] CodeHash { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public bool Delivered { get; set; }
}

// Separate from mutable account details. Removing a login cannot reset the Free allowance.
public sealed class SignupPhoneClaim
{
    public required string PhoneHash { get; set; }
    public required string KeyId { get; set; }
    public Guid UserId { get; set; }
    public DateTime VerifiedAt { get; set; }
}

public enum SendResult { Submitted, InvalidNumber, Limited, Unavailable }
public interface IRegistrationSender
{
    Task<bool> SendAsync(string phone, string code, CancellationToken ct);
}

public sealed class PhoneRegistration(TaslimDbContext db, IOptions<PhoneRegistrationOptions> options,
    TimeProvider clock, IRegistrationSender sender)
{
    private readonly PhoneRegistrationOptions settings = options.Value;
    public bool Required => settings.Required;
    public bool Ready => settings.Ready;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private byte[] Mac(string text) => HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(settings.HashKey!), Encoding.UTF8.GetBytes(text));
    private string KeyId => Convert.ToHexString(Mac("signup-key-v1"));
    private string PhoneHash(string phone) => Convert.ToHexString(Mac("phone:" + phone));
    private string EmailHash(string email) => Convert.ToHexString(Mac("email:" + email.Trim().ToUpperInvariant()));
    private byte[] Proof(Guid id, string code) => Mac($"signup:{id:N}:{code}");

    public static string? Normalize(string? value)
    {
        if (value is null || value.Length > 40) return null;
        var phone = value.Trim();
        if (!phone.StartsWith('+') || phone.Skip(1).Any(c => !char.IsAsciiDigit(c) && c is not (' ' or '-' or '(' or ')'))) return null;
        try
        {
            var parser = PhoneNumberUtil.GetInstance();
            var parsed = parser.Parse(phone, "ZZ");
            if (!parser.IsValidNumber(parsed) || parser.GetNumberType(parsed)
                is not (PhoneNumberType.MOBILE or PhoneNumberType.FIXED_LINE_OR_MOBILE)) return null;
            return parser.Format(parsed, PhoneNumberFormat.E164);
        }
        catch (NumberParseException) { return null; }
    }

    // PostgreSQL serializes just the short database decisions across all API replicas.
    // The SQLite test store serializes writers in its transaction. No network call under a lock.
    internal static async Task LockAsync(TaslimDbContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Registration requires a transaction.");
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(190023, 271013)", ct);
    }

    public async Task<(SendResult Status, Guid Id)> SendAsync(string? number, string email, CancellationToken ct)
    {
        if (!Ready) return (SendResult.Unavailable, default);
        if (Normalize(number) is not { } phone) return (SendResult.InvalidNumber, default);
        var key = PhoneHash(phone);
        var mail = EmailHash(email);
        var id = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(db, ct);
            var now = Now;
            var marker = KeyId;
            if (await db.SignupPhoneClaims.AnyAsync(x => x.KeyId != marker, ct))
                return (SendResult.Unavailable, default);
            var day = now.AddDays(-1);
            var cutoff = now.AddMinutes(-1);
            var recent = db.SignupChallenges.Where(x => x.CreatedAt > day);
            var matching = recent.Where(x => x.PhoneHash == key || x.EmailHash == mail);
            // Read after acquiring the same lock as owner edits. A disabled server
            // configuration still stops sends before the database override is read.
            var limit = await db.SignupOtpLimits.AsNoTracking()
                .Select(x => (int?)x.DailyLimit).SingleOrDefaultAsync(ct) ?? settings.DailySendLimit;
            if (await recent.CountAsync(ct) >= limit
                || await matching.AnyAsync(x => x.CreatedAt > cutoff, ct)
                || await matching.CountAsync(ct) >= 5)
                return (SendResult.Limited, default);

            // Return an opaque challenge for a claimed number without sending a second code.
            if (await db.SignupPhoneClaims.AnyAsync(x => x.PhoneHash == key, ct))
                return (SendResult.Submitted, id);

            await db.SignupChallenges.Where(x => x.CreatedAt <= day).ExecuteDeleteAsync(ct);
            await recent.Where(x => x.PhoneHash == key && x.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, now), ct);
            db.SignupChallenges.Add(new SignupChallenge
            {
                Id = id, PhoneHash = key, EmailHash = mail, CodeHash = Proof(id, code),
                CreatedAt = now, ExpiresAt = now.AddMinutes(5)
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        // Ambiguous provider outcomes count towards the cap. Never retry a paid send here.
        if (!await sender.SendAsync(phone, code, ct)) return (SendResult.Unavailable, default);
        var at = Now;
        var updated = await db.SignupChallenges.Where(x => x.Id == id && x.ExpiresAt > at)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Delivered, true), ct);
        return updated == 1 ? (SendResult.Submitted, id) : (SendResult.Unavailable, default);
    }

    // The caller commits failed guesses. On success the claim, user, workspace and
    // initial credit grant all commit together or roll back together.
    public async Task<bool> ClaimAsync(string? phone, string email, Guid? challengeId, string? code, Guid userId, CancellationToken ct)
    {
        if (!Ready || challengeId is not Guid id || code is not { Length: 6 }
            || !code.All(char.IsAsciiDigit) || Normalize(phone) is not { } normalized) return false;
        await LockAsync(db, ct);
        var now = Now;
        var key = PhoneHash(normalized);
        var mail = EmailHash(email);
        var marker = KeyId;
        var challenge = await db.SignupChallenges.SingleOrDefaultAsync(x =>
            x.Id == id && x.PhoneHash == key && x.EmailHash == mail && x.Delivered && x.ExpiresAt > now && x.Attempts < 5, ct);
        if (challenge is null) return false;
        challenge.Attempts++;
        var valid = CryptographicOperations.FixedTimeEquals(challenge.CodeHash, Proof(id, code));
        if (valid && !await db.SignupPhoneClaims.AnyAsync(x => x.PhoneHash == key || x.KeyId != marker, ct))
        {
            challenge.ExpiresAt = now;
            db.SignupPhoneClaims.Add(new SignupPhoneClaim { PhoneHash = key, UserId = userId, VerifiedAt = now, KeyId = marker });
            await db.SaveChangesAsync(ct);
            return true;
        }
        await db.SaveChangesAsync(ct);
        return false;
    }
}
