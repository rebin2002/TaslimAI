using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Taslim.Api.Domain;

namespace Taslim.Api.Finance;

// One record per verified Wayl collection. PaymentId is the durable ERP source identity.
public sealed class FinancePayment
{
    public Guid PaymentId { get; set; }
    public Guid PaymentEventId { get; set; }
    public string PaymentReference { get; set; } = string.Empty;
    public DateTime VerifiedAt { get; set; }
    public decimal GrossIqd { get; set; }
    public decimal? IqdPerUsd { get; set; }
    public decimal? GrossUsd { get; set; }
    public string? RateSource { get; set; }
    public Guid? DraftRequestedBy { get; set; }
    public DateTime? DraftRequestedAt { get; set; }
    public string? DraftName { get; set; }
    public DateTime? DraftLinkedAt { get; set; }
    public string? PayoutReference { get; set; }
    public DateOnly? PayoutDate { get; set; }
    public decimal? NetIqd { get; set; }
    public decimal? FeeIqd { get; set; }
    public Guid? PayoutMatchedBy { get; set; }
    public DateTime? PayoutMatchedAt { get; set; }
}

internal sealed class FinancePaymentConfiguration : IEntityTypeConfiguration<FinancePayment>
{
    public void Configure(EntityTypeBuilder<FinancePayment> entity)
    {
        entity.ToTable("FinancePayments");
        entity.HasKey(payment => payment.PaymentId);
        entity.Property(payment => payment.PaymentId).ValueGeneratedNever();
        entity.HasOne<PaymentAttempt>().WithMany().HasForeignKey(payment => payment.PaymentId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<PaymentEvent>().WithMany().HasForeignKey(payment => payment.PaymentEventId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(payment => payment.PaymentEventId).IsUnique();
        entity.HasIndex(payment => payment.PaymentReference).IsUnique();
        entity.HasIndex(payment => new { payment.VerifiedAt, payment.PaymentId });
        entity.HasIndex(payment => payment.PayoutReference).IsUnique();
        entity.Property(payment => payment.PaymentReference).HasMaxLength(240);
        entity.Property(payment => payment.GrossIqd).HasPrecision(18, 0);
        entity.Property(payment => payment.IqdPerUsd).HasPrecision(18, 6);
        entity.Property(payment => payment.GrossUsd).HasPrecision(18, 2);
        entity.Property(payment => payment.RateSource).HasMaxLength(160);
        entity.Property(payment => payment.DraftName).HasMaxLength(140);
        entity.Property(payment => payment.PayoutReference).HasMaxLength(160);
        entity.Property(payment => payment.NetIqd).HasPrecision(18, 0);
        entity.Property(payment => payment.FeeIqd).HasPrecision(18, 0);
    }
}
