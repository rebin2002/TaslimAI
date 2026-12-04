using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWaylSettlementReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FinanceRefunds",
                columns: table => new
                {
                    RefundId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    RefundReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    AmountIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: false),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinanceRefunds", x => x.RefundId);
                    table.ForeignKey(
                        name: "FK_FinanceRefunds_PaymentAttempts_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "PaymentAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinanceRefunds_PaymentEvents_PaymentEventId",
                        column: x => x.PaymentEventId,
                        principalTable: "PaymentEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinanceRefunds_PaymentRefunds_RefundId",
                        column: x => x.RefundId,
                        principalTable: "PaymentRefunds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WaylSettlements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    StatementReference = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    StatementKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    PayoutDate = table.Column<DateOnly>(type: "date", nullable: false),
                    StatementNetIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: false),
                    GrossIqd = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    FeeIqd = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    RefundIqd = table.Column<decimal>(type: "numeric(20,0)", precision: 20, scale: 0, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    BankReference = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    BankKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    BankDate = table.Column<DateOnly>(type: "date", nullable: true),
                    BankNetIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: true),
                    BankMatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BankMatchedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VoidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VoidedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VoidReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    VoidEvidence = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WaylSettlements", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WaylSettlementLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SettlementId = table.Column<Guid>(type: "uuid", nullable: false),
                    CollectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RefundId = table.Column<Guid>(type: "uuid", nullable: true),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    SourceReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    AmountIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: false),
                    FeeIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: false),
                    ReleasedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WaylSettlementLines", x => x.Id);
                    table.CheckConstraint("CK_WaylSettlementLines_OneSource", "(\"CollectionId\" IS NULL AND \"RefundId\" IS NOT NULL) OR (\"CollectionId\" IS NOT NULL AND \"RefundId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_WaylSettlementLines_FinancePayments_CollectionId",
                        column: x => x.CollectionId,
                        principalTable: "FinancePayments",
                        principalColumn: "PaymentId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WaylSettlementLines_FinanceRefunds_RefundId",
                        column: x => x.RefundId,
                        principalTable: "FinanceRefunds",
                        principalColumn: "RefundId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WaylSettlementLines_WaylSettlements_SettlementId",
                        column: x => x.SettlementId,
                        principalTable: "WaylSettlements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FinanceRefunds_PaymentEventId",
                table: "FinanceRefunds",
                column: "PaymentEventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinanceRefunds_PaymentId",
                table: "FinanceRefunds",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_FinanceRefunds_RefundReference",
                table: "FinanceRefunds",
                column: "RefundReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinanceRefunds_VerifiedAt_RefundId",
                table: "FinanceRefunds",
                columns: new[] { "VerifiedAt", "RefundId" });

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlementLines_CollectionId",
                table: "WaylSettlementLines",
                column: "CollectionId",
                unique: true,
                filter: "\"CollectionId\" IS NOT NULL AND \"ReleasedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlementLines_RefundId",
                table: "WaylSettlementLines",
                column: "RefundId",
                unique: true,
                filter: "\"RefundId\" IS NOT NULL AND \"ReleasedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlementLines_SettlementId",
                table: "WaylSettlementLines",
                column: "SettlementId");

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlements_BankKey",
                table: "WaylSettlements",
                column: "BankKey",
                unique: true,
                filter: "\"BankKey\" IS NOT NULL AND \"VoidedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlements_PayoutDate_Id",
                table: "WaylSettlements",
                columns: new[] { "PayoutDate", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlements_RequestId",
                table: "WaylSettlements",
                column: "RequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WaylSettlements_StatementKey",
                table: "WaylSettlements",
                column: "StatementKey",
                unique: true,
                filter: "\"VoidedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WaylSettlementLines");

            migrationBuilder.DropTable(
                name: "FinanceRefunds");

            migrationBuilder.DropTable(
                name: "WaylSettlements");
        }
    }
}
