using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFinancePaymentReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FinancePayments",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentReference = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    GrossIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: false),
                    IqdPerUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                    GrossUsd = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    RateSource = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    DraftRequestedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DraftRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DraftName = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: true),
                    DraftLinkedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PayoutReference = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    PayoutDate = table.Column<DateOnly>(type: "date", nullable: true),
                    NetIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: true),
                    FeeIqd = table.Column<decimal>(type: "numeric(18,0)", precision: 18, scale: 0, nullable: true),
                    PayoutMatchedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    PayoutMatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinancePayments", x => x.PaymentId);
                    table.ForeignKey(
                        name: "FK_FinancePayments_PaymentAttempts_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "PaymentAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinancePayments_PaymentEvents_PaymentEventId",
                        column: x => x.PaymentEventId,
                        principalTable: "PaymentEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FinancePayments_PaymentEventId",
                table: "FinancePayments",
                column: "PaymentEventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinancePayments_PaymentReference",
                table: "FinancePayments",
                column: "PaymentReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinancePayments_PayoutReference",
                table: "FinancePayments",
                column: "PayoutReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinancePayments_VerifiedAt_PaymentId",
                table: "FinancePayments",
                columns: new[] { "VerifiedAt", "PaymentId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FinancePayments");
        }
    }
}
