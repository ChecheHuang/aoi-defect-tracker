using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class QueryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_INSPECTION_RESULTS_InspectedAtUtc",
                table: "INSPECTION_RESULTS");

            migrationBuilder.DropIndex(
                name: "IX_INSPECTION_RESULTS_ReviewStatus",
                table: "INSPECTION_RESULTS");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_ReviewQueue",
                table: "INSPECTION_RESULTS",
                columns: new[] { "ReviewStatus", "AoiVerdict", "InspectedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_TimeRange",
                table: "INSPECTION_RESULTS",
                columns: new[] { "InspectedAtUtc", "Id", "MachineId", "AoiVerdict", "DefectType", "ReviewStatus" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_INSPECTION_RESULTS_ReviewQueue",
                table: "INSPECTION_RESULTS");

            migrationBuilder.DropIndex(
                name: "IX_INSPECTION_RESULTS_TimeRange",
                table: "INSPECTION_RESULTS");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_InspectedAtUtc",
                table: "INSPECTION_RESULTS",
                column: "InspectedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_ReviewStatus",
                table: "INSPECTION_RESULTS",
                column: "ReviewStatus");
        }
    }
}
