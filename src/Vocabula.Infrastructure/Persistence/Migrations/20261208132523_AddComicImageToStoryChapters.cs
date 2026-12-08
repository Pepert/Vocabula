using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vocabula.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddComicImageToStoryChapters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "comic_image",
                table: "story_chapters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "comic_image_status",
                table: "story_chapters",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "comic_image",
                table: "story_chapters");

            migrationBuilder.DropColumn(
                name: "comic_image_status",
                table: "story_chapters");
        }
    }
}
