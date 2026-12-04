using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Taslim.Api.Finance;

public sealed class WaylSettlement
{
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public Guid Revision { get; set; }
    public string StatementReference { get; set; } = "";
    public string StatementKey { get; set; } = "";
    public DateOnly PayoutDate { get; set; }
    public decimal StatementNetIqd { get; set; }
    public decimal GrossIqd { get; set; }
    public decimal FeeIqd { get; set; }
    public decimal RefundIqd { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid CreatedBy { get; set; }
    public string? BankReference { get; set; }
    public string? BankKey { get; set; }
    public DateOnly? BankDate { get; set; }
    public decimal? BankNetIqd { get; set; }
    public DateTime? BankMatchedAt { get; set; }
    public Guid? BankMatchedBy { get; set; }
    public DateTime? VoidedAt { get; set; }
    public Guid? VoidedBy { get; set; }
    public string? VoidReason { get; set; }
    public string? VoidEvidence { get; set; }
    public List<WaylSettlementLine> Lines { get; set; } = [];
}

public sealed class WaylSettlementLine
{
    public Guid Id { get; set; }
    public Guid SettlementId { get; set; }
    public Guid? CollectionId { get; set; }
    public Guid? RefundId { get; set; }
    public Guid PaymentId { get; set; }
    public string PaymentReference { get; set; } = "";
    public string SourceReference { get; set; } = "";
    public DateOnly Date { get; set; }
    public decimal AmountIqd { get; set; }
    public decimal FeeIqd { get; set; }
    public DateTime? ReleasedAt { get; set; }
}

internal sealed class WaylSettlementConfiguration : IEntityTypeConfiguration<WaylSettlement>
{
    public void Configure(EntityTypeBuilder<WaylSettlement> batch)
    {
        batch.ToTable("WaylSettlements");
        batch.HasKey(x => x.Id);
        batch.Property(x => x.Revision).IsConcurrencyToken();
        batch.HasIndex(x => x.RequestId).IsUnique();
        batch.HasIndex(x => x.StatementKey).IsUnique().HasFilter("\"VoidedAt\" IS NULL");
        batch.HasIndex(x => x.BankKey).IsUnique().HasFilter("\"BankKey\" IS NOT NULL AND \"VoidedAt\" IS NULL");
        batch.HasIndex(x => new { x.PayoutDate, x.Id });
        batch.Property(x => x.StatementReference).HasMaxLength(160);
        batch.Property(x => x.StatementKey).HasMaxLength(160);
        batch.Property(x => x.BankReference).HasMaxLength(160);
        batch.Property(x => x.BankKey).HasMaxLength(160);
        batch.Property(x => x.VoidReason).HasMaxLength(500);
        batch.Property(x => x.VoidEvidence).HasMaxLength(240);
        batch.Property(x => x.BankNetIqd).HasPrecision(18, 0);
        batch.Property(x => x.StatementNetIqd).HasPrecision(18, 0);
        // A statement can include up to 100 eighteen-digit IQD movements.
        batch.Property(x => x.GrossIqd).HasPrecision(20, 0);
        batch.Property(x => x.FeeIqd).HasPrecision(20, 0);
        batch.Property(x => x.RefundIqd).HasPrecision(20, 0);
        batch.HasMany(x => x.Lines).WithOne().HasForeignKey(x => x.SettlementId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class WaylSettlementLineConfiguration : IEntityTypeConfiguration<WaylSettlementLine>
{
    public void Configure(EntityTypeBuilder<WaylSettlementLine> line)
    {
        line.ToTable("WaylSettlementLines", t => t.HasCheckConstraint("CK_WaylSettlementLines_OneSource",
            "(\"CollectionId\" IS NULL AND \"RefundId\" IS NOT NULL) OR (\"CollectionId\" IS NOT NULL AND \"RefundId\" IS NULL)"));
        line.HasKey(x => x.Id);
        line.HasOne<FinancePayment>().WithMany().HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.Restrict);
        line.HasOne<FinanceRefund>().WithMany().HasForeignKey(x => x.RefundId).OnDelete(DeleteBehavior.Restrict);
        line.HasIndex(x => x.CollectionId).IsUnique().HasFilter("\"CollectionId\" IS NOT NULL AND \"ReleasedAt\" IS NULL");
        line.HasIndex(x => x.RefundId).IsUnique().HasFilter("\"RefundId\" IS NOT NULL AND \"ReleasedAt\" IS NULL");
        line.Property(x => x.PaymentReference).HasMaxLength(240);
        line.Property(x => x.SourceReference).HasMaxLength(240);
        line.Property(x => x.AmountIqd).HasPrecision(18, 0);
        line.Property(x => x.FeeIqd).HasPrecision(18, 0);
    }
}
