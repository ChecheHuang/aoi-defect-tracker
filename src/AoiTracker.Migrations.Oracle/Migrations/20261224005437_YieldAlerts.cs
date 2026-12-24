using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.Oracle.Migrations
{
    /// <inheritdoc />
    public partial class YieldAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "YIELD_ALERTS",
                columns: table => new
                {
                    Id = table.Column<long>(type: "NUMBER(19)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    Rule = table.Column<string>(type: "NVARCHAR2(30)", maxLength: 30, nullable: false),
                    MachineCode = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    TaiwanDate = table.Column<string>(type: "NVARCHAR2(10)", nullable: false),
                    Observed = table.Column<double>(type: "BINARY_DOUBLE", nullable: false),
                    Threshold = table.Column<double>(type: "BINARY_DOUBLE", nullable: false),
                    SampleSize = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    Message = table.Column<string>(type: "NVARCHAR2(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                    DeliveryStatus = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    Attempts = table.Column<int>(type: "NUMBER(10)", nullable: false),
                    NextAttemptAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                    LastError = table.Column<string>(type: "NVARCHAR2(500)", maxLength: 500, nullable: true),
                    DeliveredAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YIELD_ALERTS", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_YIELD_ALERTS_CreatedAtUtc",
                table: "YIELD_ALERTS",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_YIELD_ALERTS_Outbox",
                table: "YIELD_ALERTS",
                columns: new[] { "DeliveryStatus", "NextAttemptAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_YIELD_ALERTS_Rule_MachineCode_TaiwanDate",
                table: "YIELD_ALERTS",
                columns: new[] { "Rule", "MachineCode", "TaiwanDate" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "YIELD_ALERTS");
        }
    }
}
