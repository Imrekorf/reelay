using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reelay.Api.Migrations
{
    /// <inheritdoc />
    public partial class JobReplaceExisting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ReplaceExisting",
                table: "DownloadJobs",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReplaceExisting",
                table: "DownloadJobs");
        }
    }
}
