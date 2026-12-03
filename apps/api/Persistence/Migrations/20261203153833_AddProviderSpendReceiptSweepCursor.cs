using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProviderSpendReceiptSweepCursor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderSpendReceiptLastCheckedAt",
                table: "GenerationProviderAttempts",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc));

            migrationBuilder.CreateIndex(
                name: "IX_GenerationProviderAttempts_Status_ProviderSpendReceiptLastC~",
                table: "GenerationProviderAttempts",
                columns: new[] { "Status", "ProviderSpendReceiptLastCheckedAt", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GenerationProviderAttempts_Status_ProviderSpendReceiptLastC~",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptLastCheckedAt",
                table: "GenerationProviderAttempts");
        }
    }
}
