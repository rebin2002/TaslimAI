using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProviderBillReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProviderBills",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    AccountKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    InvoiceReference = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: false),
                    InvoiceKey = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: false),
                    InvoiceDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    EvidenceReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    BilledUsageUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreditUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    TaxUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    OtherChargesUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    UsageSnapshotJson = table.Column<string>(type: "text", nullable: false),
                    InvoiceLinesJson = table.Column<string>(type: "text", nullable: true),
                    ReviewedLinesJson = table.Column<string>(type: "text", nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolutionNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ResolutionEvidence = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    VoidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VoidedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VoidNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    VoidEvidence = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    ErpInvoiceName = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: true),
                    ErpLinkedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ErpLinkedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErpCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErpPaymentStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ErpOutstandingUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderBills", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProviderWalletStatements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    AccountKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    StatementReference = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    EvidenceReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    TopUpEvidenceReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    OpeningUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    CashTopUpsUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    CreditsUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    UsageUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    OtherDebitsUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    ClosingUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderWalletStatements", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBills_CreatedAt_Id",
                table: "ProviderBills",
                columns: new[] { "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBills_ErpInvoiceName",
                table: "ProviderBills",
                column: "ErpInvoiceName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBills_Provider_AccountKey_InvoiceKey",
                table: "ProviderBills",
                columns: new[] { "Provider", "AccountKey", "InvoiceKey" },
                unique: true,
                filter: "\"VoidedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBills_Provider_AccountKey_PeriodStart_PeriodEnd",
                table: "ProviderBills",
                columns: new[] { "Provider", "AccountKey", "PeriodStart", "PeriodEnd" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderWalletStatements_Provider_AccountKey_PeriodStart",
                table: "ProviderWalletStatements",
                columns: new[] { "Provider", "AccountKey", "PeriodStart" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProviderWalletStatements_Provider_AccountKey_StatementRefer~",
                table: "ProviderWalletStatements",
                columns: new[] { "Provider", "AccountKey", "StatementReference" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProviderBills");

            migrationBuilder.DropTable(
                name: "ProviderWalletStatements");
        }
    }
}
