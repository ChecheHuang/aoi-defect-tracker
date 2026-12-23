using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class DefectImages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DEFECT_IMAGES",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ResultId = table.Column<long>(type: "bigint", nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    UploadedBy = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    UploadedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AiStatus = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    AiVerdict = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    AiDefectType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    AiConfidence = table.Column<double>(type: "float", nullable: true),
                    AiReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    AiModel = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: true),
                    AiError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    AiAssessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEFECT_IMAGES", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DEFECT_IMAGES_INSPECTION_RESULTS_ResultId",
                        column: x => x.ResultId,
                        principalTable: "INSPECTION_RESULTS",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DEFECT_IMAGES_ResultId_Sha256",
                table: "DEFECT_IMAGES",
                columns: new[] { "ResultId", "Sha256" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DEFECT_IMAGES_StorageKey",
                table: "DEFECT_IMAGES",
                column: "StorageKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DEFECT_IMAGES");
        }
    }
}
