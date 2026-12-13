using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace AoiTracker.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "INSPECTION_BATCHES",
                columns: table => new
                {
                    Id = table.Column<int>(type: "NUMBER(10)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    FileName = table.Column<string>(type: "NVARCHAR2(260)", maxLength: 260, nullable: false),
                    ImportedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                    TotalRows = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    AcceptedRows = table.Column<int>(type: "NUMBER(10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_INSPECTION_BATCHES", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MACHINES",
                columns: table => new
                {
                    Id = table.Column<int>(type: "NUMBER(10)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    Code = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    Line = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MACHINES", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "INSPECTION_RESULTS",
                columns: table => new
                {
                    Id = table.Column<long>(type: "NUMBER(19)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    BatchId = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    MachineId = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    PanelSerial = table.Column<string>(type: "NVARCHAR2(30)", maxLength: 30, nullable: false),
                    InspectedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                    AoiVerdict = table.Column<string>(type: "NVARCHAR2(10)", maxLength: 10, nullable: false),
                    DefectType = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: true),
                    ReviewStatus = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    ReviewedBy = table.Column<string>(type: "NVARCHAR2(50)", maxLength: 50, nullable: true),
                    ReviewedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: true),
                    ReviewNote = table.Column<string>(type: "NVARCHAR2(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_INSPECTION_RESULTS", x => x.Id);
                    table.ForeignKey(
                        name: "FK_INSPECTION_RESULTS_INSPECTION_BATCHES_BatchId",
                        column: x => x.BatchId,
                        principalTable: "INSPECTION_BATCHES",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_INSPECTION_RESULTS_MACHINES_MachineId",
                        column: x => x.MachineId,
                        principalTable: "MACHINES",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "MACHINES",
                columns: new[] { "Id", "Code", "Line" },
                values: new object[,]
                {
                    { 1, "AOI-01", "L1" },
                    { 2, "AOI-02", "L1" },
                    { 3, "AOI-03", "L2" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_BatchId",
                table: "INSPECTION_RESULTS",
                column: "BatchId");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_InspectedAtUtc",
                table: "INSPECTION_RESULTS",
                column: "InspectedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_MachineId",
                table: "INSPECTION_RESULTS",
                column: "MachineId");

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_PanelSerial_InspectedAtUtc_MachineId",
                table: "INSPECTION_RESULTS",
                columns: new[] { "PanelSerial", "InspectedAtUtc", "MachineId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_RESULTS_ReviewStatus",
                table: "INSPECTION_RESULTS",
                column: "ReviewStatus");

            migrationBuilder.CreateIndex(
                name: "IX_MACHINES_Code",
                table: "MACHINES",
                column: "Code",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "INSPECTION_RESULTS");

            migrationBuilder.DropTable(
                name: "INSPECTION_BATCHES");

            migrationBuilder.DropTable(
                name: "MACHINES");
        }
    }
}
