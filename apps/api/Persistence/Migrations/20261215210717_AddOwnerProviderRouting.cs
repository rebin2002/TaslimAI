using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOwnerProviderRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ProviderRoutingRevision",
                table: "GenerationJobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProviderRouteAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Department = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    Route = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Succeeded = table.Column<bool>(type: "boolean", nullable: true),
                    ReservedUsd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    ActualUsd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: true),
                    QuotedUsd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderRouteAttempts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProviderRoutePolicies",
                columns: table => new
                {
                    Department = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false),
                    LockVersion = table.Column<long>(type: "bigint", nullable: false),
                    SettingsJson = table.Column<string>(type: "text", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderRoutePolicies", x => x.Department);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderRouteAttempts_Department_StartedUtc",
                table: "ProviderRouteAttempts",
                columns: new[] { "Department", "StartedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProviderRouteAttempts");

            migrationBuilder.DropTable(
                name: "ProviderRoutePolicies");

            migrationBuilder.DropColumn(
                name: "ProviderRoutingRevision",
                table: "GenerationJobs");
        }
    }
}
