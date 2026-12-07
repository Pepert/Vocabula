using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vocabula.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddVocabularyItemChapterId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "chapter_id",
                table: "vocabulary_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_vocabulary_items_chapter_id",
                table: "vocabulary_items",
                column: "chapter_id");

            migrationBuilder.AddForeignKey(
                name: "fk_vocabulary_items_story_chapters",
                table: "vocabulary_items",
                column: "chapter_id",
                principalTable: "story_chapters",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_vocabulary_items_story_chapters",
                table: "vocabulary_items");

            migrationBuilder.DropIndex(
                name: "IX_vocabulary_items_chapter_id",
                table: "vocabulary_items");

            migrationBuilder.DropColumn(
                name: "chapter_id",
                table: "vocabulary_items");
        }
    }
}
