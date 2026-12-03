using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCreditLedgerSplitAllocations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CreditLedgerAllocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreditLedgerEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreditEntitlementId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditLedgerAllocations", x => x.Id);
                    table.CheckConstraint("CK_CreditLedgerAllocations_NonZeroAmount", "\"Amount\" <> 0");
                    table.ForeignKey(
                        name: "FK_CreditLedgerAllocations_CreditEntitlements_CreditEntitlemen~",
                        column: x => x.CreditEntitlementId,
                        principalTable: "CreditEntitlements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CreditLedgerAllocations_CreditLedgerEntries_CreditLedgerEnt~",
                        column: x => x.CreditLedgerEntryId,
                        principalTable: "CreditLedgerEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CreditLedgerAllocations_CreditEntitlementId_CreditLedgerEnt~",
                table: "CreditLedgerAllocations",
                columns: new[] { "CreditEntitlementId", "CreditLedgerEntryId" });

            migrationBuilder.CreateIndex(
                name: "IX_CreditLedgerAllocations_CreditLedgerEntryId_CreditEntitleme~",
                table: "CreditLedgerAllocations",
                columns: new[] { "CreditLedgerEntryId", "CreditEntitlementId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CreditLedgerAllocations");
        }
    }
}
