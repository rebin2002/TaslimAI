using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProviderSpendReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProviderAccountKey",
                table: "GenerationProviderAttempts",
                type: "character varying(180)",
                maxLength: 180,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSpendReceiptCurrency",
                table: "GenerationProviderAttempts",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSpendReceiptDigest",
                table: "GenerationProviderAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSpendReceiptId",
                table: "GenerationProviderAttempts",
                type: "character varying(240)",
                maxLength: 240,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSpendReceiptKind",
                table: "GenerationProviderAttempts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderSpendReceiptSource",
                table: "GenerationProviderAttempts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ProviderSpendReceiptVerified",
                table: "GenerationProviderAttempts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderSpendReceiptVerifiedAt",
                table: "GenerationProviderAttempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GenerationProviderAttempts_Provider_ProviderAccountKey_Prov~",
                table: "GenerationProviderAttempts",
                columns: new[] { "Provider", "ProviderAccountKey", "ProviderSpendReceiptId" },
                unique: true,
                filter: "\"ProviderAccountKey\" IS NOT NULL AND \"ProviderSpendReceiptId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GenerationProviderAttempts_Provider_ProviderAccountKey_Prov~",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderAccountKey",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptCurrency",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptDigest",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptId",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptKind",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptSource",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptVerified",
                table: "GenerationProviderAttempts");

            migrationBuilder.DropColumn(
                name: "ProviderSpendReceiptVerifiedAt",
                table: "GenerationProviderAttempts");
        }
    }
}
