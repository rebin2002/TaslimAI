using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Taslim.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMovieClipIdempotencyClaim : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                table: "MovieClips",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IdempotencyUserId",
                table: "MovieClips",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingGenerationJobJson",
                table: "MovieClips",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MovieClips_IdempotencyUserId_IdempotencyKey",
                table: "MovieClips",
                columns: new[] { "IdempotencyUserId", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MovieClips_IdempotencyUserId_IdempotencyKey",
                table: "MovieClips");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                table: "MovieClips");

            migrationBuilder.DropColumn(
                name: "IdempotencyUserId",
                table: "MovieClips");

            migrationBuilder.DropColumn(
                name: "PendingGenerationJobJson",
                table: "MovieClips");
        }
    }
}
