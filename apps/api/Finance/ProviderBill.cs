using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Taslim.Api.Finance;

public sealed class ProviderBill
{
    public Guid Id { get; set; }
    public string Provider { get; set; } = "";
    public string AccountKey { get; set; } = "";
    public string InvoiceReference { get; set; } = "";
    public string InvoiceKey { get; set; } = "";
    public DateOnly InvoiceDate { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public string EvidenceReference { get; set; } = "";
    public decimal BilledUsageUsd { get; set; }
    public decimal CreditUsd { get; set; }
    public decimal TaxUsd { get; set; }
    public decimal OtherChargesUsd { get; set; }
    [NotMapped] public decimal InvoiceTotalUsd => BilledUsageUsd - CreditUsd + TaxUsd + OtherChargesUsd;
    public string UsageSnapshotJson { get; set; } = "";
    public string? InvoiceLinesJson { get; set; }
    public string? ReviewedLinesJson { get; set; }
    public Guid Revision { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public Guid? ResolvedBy { get; set; }
    public string? ResolutionNote { get; set; }
    public string? ResolutionEvidence { get; set; }
    public DateTime? VoidedAt { get; set; }
    public Guid? VoidedBy { get; set; }
    public string? VoidNote { get; set; }
    public string? VoidEvidence { get; set; }
    public string? ErpInvoiceName { get; set; }
    public Guid? ErpLinkedBy { get; set; }
    public DateTime? ErpLinkedAt { get; set; }
    public DateTime? ErpCheckedAt { get; set; }
    public string? ErpPaymentStatus { get; set; }
    public decimal? ErpOutstandingUsd { get; set; }
}

internal sealed class ProviderBillConfiguration : IEntityTypeConfiguration<ProviderBill>
{
    public void Configure(EntityTypeBuilder<ProviderBill> bill)
    {
        bill.ToTable("ProviderBills");
        bill.HasKey(x => x.Id);
        bill.Property(x => x.Provider).HasMaxLength(80);
        bill.Property(x => x.AccountKey).HasMaxLength(160);
        bill.Property(x => x.InvoiceReference).HasMaxLength(140);
        bill.Property(x => x.InvoiceKey).HasMaxLength(140);
        bill.Property(x => x.EvidenceReference).HasMaxLength(240);
        bill.Property(x => x.BilledUsageUsd).HasPrecision(18, 2);
        bill.Property(x => x.CreditUsd).HasPrecision(18, 2);
        bill.Property(x => x.TaxUsd).HasPrecision(18, 2);
        bill.Property(x => x.OtherChargesUsd).HasPrecision(18, 2);
        bill.Property(x => x.ResolutionNote).HasMaxLength(500);
        bill.Property(x => x.ResolutionEvidence).HasMaxLength(240);
        bill.Property(x => x.VoidNote).HasMaxLength(500);
        bill.Property(x => x.VoidEvidence).HasMaxLength(240);
        bill.Property(x => x.ErpInvoiceName).HasMaxLength(140);
        bill.Property(x => x.ErpOutstandingUsd).HasPrecision(18, 2);
        bill.Property(x => x.ErpPaymentStatus).HasMaxLength(32);
        bill.Property(x => x.Revision).IsConcurrencyToken();
        // Void and ERP linking are mutually exclusive even if both began on the same revision.
        bill.Property(x => x.ErpInvoiceName).IsConcurrencyToken();
        bill.HasIndex(x => new { x.Provider, x.AccountKey, x.InvoiceKey }).IsUnique()
            .HasFilter("\"VoidedAt\" IS NULL");
        bill.HasIndex(x => new { x.Provider, x.AccountKey, x.PeriodStart, x.PeriodEnd });
        bill.HasIndex(x => new { x.CreatedAt, x.Id });
        bill.HasIndex(x => x.ErpInvoiceName).IsUnique();
    }
}
