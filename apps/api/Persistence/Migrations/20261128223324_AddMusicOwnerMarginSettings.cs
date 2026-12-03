using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicOwnerMarginSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MusicOwnerMarginSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    MinimumMarginPercent = table.Column<decimal>(type: "numeric", nullable: false, defaultValue: 30m)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MusicOwnerMarginSettings", x => x.Id);
                    table.CheckConstraint("CK_MusicOwnerMarginSettings_MinimumMarginPercent", "\"MinimumMarginPercent\" >= 0 AND \"MinimumMarginPercent\" <= 100");
                    table.CheckConstraint("CK_MusicOwnerMarginSettings_Singleton", "\"Id\" = 1");
                });

            migrationBuilder.InsertData(
                table: "MusicOwnerMarginSettings",
                columns: new[] { "Id", "MinimumMarginPercent" },
                values: new object[] { 1, 30m });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MusicOwnerMarginSettings");
        }
    }
}
