using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class ImageAssessmentClaim : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AiRequestedAtUtc",
                table: "DEFECT_IMAGES",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AiRequestedAtUtc",
                table: "DEFECT_IMAGES");
        }
    }
}
