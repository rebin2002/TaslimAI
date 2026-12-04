using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Taslim.Api.Finance;

public sealed class ProviderWalletStatement
{
    public Guid Id { get; set; }
    public string Provider { get; set; } = "";
    public string AccountKey { get; set; } = "";
    public string StatementReference { get; set; } = "";
    public string EvidenceReference { get; set; } = "";
    public string? TopUpEvidenceReference { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public decimal OpeningUsd { get; set; }
    public decimal CashTopUpsUsd { get; set; }
    public decimal CreditsUsd { get; set; }
    public decimal UsageUsd { get; set; }
    public decimal OtherDebitsUsd { get; set; }
    public decimal ClosingUsd { get; set; }
    public int Revision { get; set; }
    public Guid UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

internal sealed class ProviderWalletStatementConfiguration : IEntityTypeConfiguration<ProviderWalletStatement>
{
    public void Configure(EntityTypeBuilder<ProviderWalletStatement> entity)
    {
        entity.ToTable("ProviderWalletStatements");
        entity.HasKey(x => x.Id);
        entity.Property(x => x.Provider).HasMaxLength(80);
        entity.Property(x => x.AccountKey).HasMaxLength(160);
        entity.Property(x => x.StatementReference).HasMaxLength(160);
        entity.Property(x => x.EvidenceReference).HasMaxLength(240);
        entity.Property(x => x.TopUpEvidenceReference).HasMaxLength(240);
        entity.Property(x => x.Revision).IsConcurrencyToken();
        entity.HasIndex(x => new { x.Provider, x.AccountKey, x.StatementReference }).IsUnique();
        entity.HasIndex(x => new { x.Provider, x.AccountKey, x.PeriodStart }).IsUnique();
        entity.Property(x => x.OpeningUsd).HasPrecision(18, 6);
        entity.Property(x => x.CashTopUpsUsd).HasPrecision(18, 6);
        entity.Property(x => x.CreditsUsd).HasPrecision(18, 6);
        entity.Property(x => x.UsageUsd).HasPrecision(18, 6);
        entity.Property(x => x.OtherDebitsUsd).HasPrecision(18, 6);
        entity.Property(x => x.ClosingUsd).HasPrecision(18, 6);
    }
}
