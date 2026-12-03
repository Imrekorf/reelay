using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reelay.Api.Migrations
{
    /// <inheritdoc />
    public partial class RequestMinHeight : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MinHeight",
                table: "MediaRequests",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MinHeight",
                table: "MediaRequests");
        }
    }
}
