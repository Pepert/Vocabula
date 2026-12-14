using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Vocabula.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropEmailFromAppUsers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_app_users_normalized_email",
                table: "app_users");

            migrationBuilder.DropColumn(
                name: "email",
                table: "app_users");

            migrationBuilder.DropColumn(
                name: "normalized_email",
                table: "app_users");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "email",
                table: "app_users",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "normalized_email",
                table: "app_users",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_app_users_normalized_email",
                table: "app_users",
                column: "normalized_email",
                unique: true);
        }
    }
}
