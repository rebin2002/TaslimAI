using Microsoft.EntityFrameworkCore.Migrations;

namespace Taslim.Api.Persistence.Migrations;

public partial class RecordChatRegenerationTarget : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Historic requests recorded their result and turn order, but not their target.
        migrationBuilder.AddColumn<Guid>(name: "RegenerationTargetMessageId", table: "ChatMessages", type: "uuid", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RegenerationTargetMessageId", table: "ChatMessages");
    }
}
