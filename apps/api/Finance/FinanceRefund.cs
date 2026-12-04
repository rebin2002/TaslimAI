using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Taslim.Api.Domain;

namespace Taslim.Api.Finance;

// One receipt for the first signed delivery whose authenticated Wayl readback confirms this refund.
public sealed class FinanceRefund
{
    public Guid RefundId { get; init; }
    public Guid PaymentId { get; init; }
    public Guid PaymentEventId { get; init; }
    public string RefundReference { get; init; } = string.Empty;
    public string PaymentReference { get; init; } = string.Empty;
    public decimal AmountIqd { get; init; }
    // An observation time. The refund readback does not supply a provider settlement date.
    public DateTime VerifiedAt { get; init; }
}

internal sealed class FinanceRefundConfiguration : IEntityTypeConfiguration<FinanceRefund>
{
    public void Configure(EntityTypeBuilder<FinanceRefund> entity)
    {
        entity.ToTable("FinanceRefunds");
        entity.HasKey(row => row.RefundId);
        entity.Property(row => row.RefundId).ValueGeneratedNever();
        entity.HasOne<PaymentRefund>().WithMany().HasForeignKey(row => row.RefundId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<PaymentAttempt>().WithMany().HasForeignKey(row => row.PaymentId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<PaymentEvent>().WithMany().HasForeignKey(row => row.PaymentEventId).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(row => row.RefundReference).IsUnique();
        entity.HasIndex(row => row.PaymentEventId).IsUnique();
        entity.HasIndex(row => new { row.VerifiedAt, row.RefundId });
        entity.Property(row => row.RefundReference).HasMaxLength(240);
        entity.Property(row => row.PaymentReference).HasMaxLength(240);
        entity.Property(row => row.AmountIqd).HasPrecision(18, 0);
    }
}
