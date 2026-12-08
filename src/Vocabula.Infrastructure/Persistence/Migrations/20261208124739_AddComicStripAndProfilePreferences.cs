using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vocabula.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddComicStripAndProfilePreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

            migrationBuilder.AddColumn<string>(
                name: "comic",
                table: "story_chapters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "preferred_format",
                table: "learning_profiles",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "preferred_genre",
                table: "learning_profiles",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            // Move the user-level genre preference onto each learning
            // profile (per-language from now on), then drop the old column.
            migrationBuilder.Sql(
                "UPDATE learning_profiles lp SET preferred_genre = u.preferred_genre FROM app_users u WHERE lp.user_id = u.id AND u.preferred_genre IS NOT NULL");

            migrationBuilder.DropColumn(
                name: "preferred_genre",
                table: "app_users");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "preferred_genre",
                table: "app_users",
                type: "text",
                maxLength: 16,
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE app_users u SET preferred_genre = lp.preferred_genre FROM learning_profiles lp WHERE lp.user_id = u.id AND lp.language_code = u.learning_language AND lp.preferred_genre IS NOT NULL");

            migrationBuilder.DropColumn(
                name: "comic",
                table: "story_chapters");

            migrationBuilder.DropColumn(
                name: "preferred_format",
                table: "learning_profiles");

            migrationBuilder.DropColumn(
                name: "preferred_genre",
                table: "learning_profiles");

            migrationBuilder.AddColumn<string>(
                name: "preferred_genre",
                table: "app_users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }
    }
}
