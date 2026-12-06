using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reelay.Api.Migrations
{
    /// <inheritdoc />
    public partial class ExtensionAutoUpdate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoUpdate",
                table: "InstalledExtensions",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AutoUpdate",
                table: "InstalledExtensions");
        }
    }
}
