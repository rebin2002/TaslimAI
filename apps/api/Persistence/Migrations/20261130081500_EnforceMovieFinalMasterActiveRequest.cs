using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    public partial class EnforceMovieFinalMasterActiveRequest : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "UX_MovieFinalMasters_ActiveTakeProfile",
                table: "MovieFinalMasters",
                columns: new[] { "SourceTakeId", "TargetProfile" },
                unique: true,
                filter: "\"SupersededByMasterId\" IS NULL");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_MovieFinalMasters_ActiveTakeProfile",
                table: "MovieFinalMasters");
        }
    }
}
