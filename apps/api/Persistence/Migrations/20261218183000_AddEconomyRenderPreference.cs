using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

[DbContext(typeof(TaslimDbContext))]
[Migration("20261218183000_AddEconomyRenderPreference")]
public partial class AddEconomyRenderPreference : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MovieEconomyRenderOptIns",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                OptedInAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MovieEconomyRenderOptIns", x => x.UserId);
                table.ForeignKey("FK_MovieEconomyRenderOptIns_AspNetUsers_UserId", x => x.UserId,
                    "AspNetUsers", "Id", onDelete: ReferentialAction.Cascade);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "MovieEconomyRenderOptIns");
    }
}
