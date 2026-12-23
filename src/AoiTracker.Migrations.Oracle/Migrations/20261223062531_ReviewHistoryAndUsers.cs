using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace AoiTracker.Migrations.Oracle.Migrations
{
    /// <inheritdoc />
    public partial class ReviewHistoryAndUsers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "APP_USERS",
                columns: table => new
                {
                    Id = table.Column<int>(type: "NUMBER(10)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    Username = table.Column<string>(type: "NVARCHAR2(50)", maxLength: 50, nullable: false),
                    DisplayName = table.Column<string>(type: "NVARCHAR2(50)", maxLength: 50, nullable: false),
                    PasswordHash = table.Column<string>(type: "NVARCHAR2(200)", maxLength: 200, nullable: false),
                    Role = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_APP_USERS", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "REVIEW_EVENTS",
                columns: table => new
                {
                    Id = table.Column<long>(type: "NUMBER(19)", nullable: false)
                        .Annotation("Oracle:Identity", "START WITH 1 INCREMENT BY 1"),
                    ResultId = table.Column<long>(type: "NUMBER(19)", nullable: false),
                    FromStatus = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    ToStatus = table.Column<string>(type: "NVARCHAR2(20)", maxLength: 20, nullable: false),
                    ReviewedBy = table.Column<string>(type: "NVARCHAR2(50)", maxLength: 50, nullable: false),
                    ReviewedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                    Note = table.Column<string>(type: "NVARCHAR2(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_REVIEW_EVENTS", x => x.Id);
                    table.ForeignKey(
                        name: "FK_REVIEW_EVENTS_INSPECTION_RESULTS_ResultId",
                        column: x => x.ResultId,
                        principalTable: "INSPECTION_RESULTS",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "APP_USERS",
                columns: new[] { "Id", "DisplayName", "PasswordHash", "Role", "Username" },
                values: new object[,]
                {
                    { 1, "檢視者", "AQAAAAIAAYagAAAAEP5en8ar8ATz/3cOeBNpu3UUYIfskxYfXYWnbjTcbJY890z69dL5iQqVes+gJDcCyw==", "Viewer", "viewer" },
                    { 2, "品管一", "AQAAAAIAAYagAAAAECU7UrdkuzwMeiCP2iBRX4AG1wLLyN5VDDHF9gfG+xbopKetaXuS9+QH0ZmxpNCJKA==", "Qa", "qa" },
                    { 3, "品管二", "AQAAAAIAAYagAAAAEBvnKJct4JrjgoUDyphftpd2AftnUf3p9HJTS8daGqH3OGHASWZT7NgNs59VksOoog==", "Qa", "qa2" }
                });

            // 這次 migration 之前就複判過的面板也要有歷史，不然歷史表會跟目前狀態對不起來
            migrationBuilder.Sql("""
                INSERT INTO "REVIEW_EVENTS" ("ResultId", "FromStatus", "ToStatus", "ReviewedBy", "ReviewedAtUtc", "Note")
                SELECT "Id", 'Pending', "ReviewStatus", "ReviewedBy", "ReviewedAtUtc", "ReviewNote"
                FROM "INSPECTION_RESULTS"
                WHERE "ReviewStatus" IN ('ConfirmedDefect', 'FalseCall') AND "ReviewedBy" IS NOT NULL AND "ReviewedAtUtc" IS NOT NULL
                """);

            migrationBuilder.CreateIndex(
                name: "IX_APP_USERS_Username",
                table: "APP_USERS",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_REVIEW_EVENTS_ResultId",
                table: "REVIEW_EVENTS",
                column: "ResultId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "APP_USERS");

            migrationBuilder.DropTable(
                name: "REVIEW_EVENTS");
        }
    }
}
