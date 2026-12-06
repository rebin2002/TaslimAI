using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

[DbContext(typeof(TaslimDbContext))]
[Migration("20261206210000_AddRunwayNativeDraftPricing")]
public sealed class AddRunwayNativeDraftPricing : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Runway WAN 3.0 native 480p: 5 credits/second at USD 0.01/credit.
        // Leave any existing operator-managed route, including an inactive one, alone.
        migrationBuilder.Sql("""
            INSERT INTO "ProviderCapabilityPricings"
                ("Id", "CapabilityKey", "ProviderKey", "ModelKey", "SourceResolution", "TargetResolution",
                 "QualityTier", "ProcessingPath", "SupportsUpscaling", "MaxDurationSeconds", "MaxRetryAttempts",
                 "MaxUpscalePasses", "BasePriceUsdPerSecondMin", "BasePriceUsdPerSecondMax",
                 "BasePriceUsdFixedMin", "BasePriceUsdFixedMax", "Currency", "PricingVersion",
                 "EffectiveAtUtc", "Source", "IsActive", "CreatedAt", "UpdatedAt")
            SELECT 'a66a324b-96ec-48c4-9143-948d90edfb75', 'movie.video', 'runway', 'wan3', '480p', '480p',
                   'Fast', 'native', FALSE, 10, 8, 0, 0.05, 0.05, 0, 0, 'USD', 'runway-wan3-480p-20261206',
                   CURRENT_TIMESTAMP, 'https://docs.dev.runwayml.com/guides/pricing/', TRUE, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP
             WHERE NOT EXISTS (
                SELECT 1 FROM "ProviderCapabilityPricings" WHERE "CapabilityKey" = 'movie.video'
                   AND LOWER("ProviderKey") = 'runway' AND LOWER("ModelKey") = 'wan3'
                   AND LOWER("SourceResolution") = '480p' AND LOWER("TargetResolution") = '480p'
                   AND LOWER("QualityTier") = 'fast' AND LOWER("ProcessingPath") = 'native');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DELETE FROM "ProviderCapabilityPricings"
            WHERE "Id" = 'a66a324b-96ec-48c4-9143-948d90edfb75' AND "PricingVersion" = 'runway-wan3-480p-20261206';
            """);
}
