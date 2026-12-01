using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnforceMovieTakeUpscaleActiveRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("""
                    DO $upscale_history$
                    BEGIN
                        IF EXISTS (
                            SELECT 1 FROM "__EFMigrationsHistory"
                            WHERE "MigrationId" = '20261024231054_EnforceMovieTakeUpscaleActiveRequest'
                        ) THEN
                            RAISE EXCEPTION 'Reconcile retired migration 20261024231054_EnforceMovieTakeUpscaleActiveRequest and its index before applying the canonical migration';
                        END IF;
                    END;
                    $upscale_history$;
                    """);
            }

            migrationBuilder.CreateIndex(
                name: "UX_MovieTakeUpscaleAudit_Active",
                table: "MovieTakeUpscaleAudits",
                columns: new[] { "MovieTakeId", "TargetMasterResolution" },
                unique: true,
                filter: "\"Status\" IN ('PendingExecution', 'Completed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_MovieTakeUpscaleAudit_Active",
                table: "MovieTakeUpscaleAudits");
        }
    }
}
