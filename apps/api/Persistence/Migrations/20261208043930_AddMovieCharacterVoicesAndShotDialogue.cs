using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMovieCharacterVoicesAndShotDialogue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "MovieClipId",
                table: "MovieDialogueTakes",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "ProviderTaskId",
                table: "MovieDialogueTakes",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "MovieClipId",
                table: "MovieDialogueLines",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "MovieShotId",
                table: "MovieDialogueLines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CastVoiceId",
                table: "MovieCharacters",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MovieDialogueLines_MovieShotId_Sequence",
                table: "MovieDialogueLines",
                columns: new[] { "MovieShotId", "Sequence" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_MovieDialogueLines_Source",
                table: "MovieDialogueLines",
                sql: "((\"MovieClipId\" IS NULL) <> (\"MovieShotId\" IS NULL))");

            migrationBuilder.AddForeignKey(
                name: "FK_MovieDialogueLines_MovieShots_MovieShotId",
                table: "MovieDialogueLines",
                column: "MovieShotId",
                principalTable: "MovieShots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Previous versions require a clip for every line. Abort before changing data if a movie uses shot dialogue.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                  IF EXISTS (SELECT 1 FROM "MovieDialogueLines" WHERE "MovieShotId" IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM "MovieCharacters" WHERE "CastVoiceId" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Preserve shot dialogue and cast assignments before rolling back.';
                  END IF;
                END $$;
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_MovieDialogueLines_MovieShots_MovieShotId",
                table: "MovieDialogueLines");

            migrationBuilder.DropIndex(
                name: "IX_MovieDialogueLines_MovieShotId_Sequence",
                table: "MovieDialogueLines");

            migrationBuilder.DropCheckConstraint(
                name: "CK_MovieDialogueLines_Source",
                table: "MovieDialogueLines");

            migrationBuilder.DropColumn(
                name: "ProviderTaskId",
                table: "MovieDialogueTakes");

            migrationBuilder.DropColumn(
                name: "MovieShotId",
                table: "MovieDialogueLines");

            migrationBuilder.DropColumn(
                name: "CastVoiceId",
                table: "MovieCharacters");

            migrationBuilder.AlterColumn<Guid>(
                name: "MovieClipId",
                table: "MovieDialogueTakes",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "MovieClipId",
                table: "MovieDialogueLines",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
