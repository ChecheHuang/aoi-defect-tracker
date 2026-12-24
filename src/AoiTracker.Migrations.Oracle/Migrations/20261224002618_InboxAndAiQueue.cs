using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.Oracle.Migrations
{
    /// <inheritdoc />
    public partial class InboxAndAiQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "INSPECTION_BATCHES",
                type: "NVARCHAR2(10)",
                maxLength: 10,
                nullable: false,
                // 既有的匯入紀錄都是從網頁上傳的
                defaultValue: "Upload");

            migrationBuilder.AddColumn<string>(
                name: "SourceFileSha256",
                table: "INSPECTION_BATCHES",
                type: "NVARCHAR2(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_INSPECTION_BATCHES_SourceFileSha256",
                table: "INSPECTION_BATCHES",
                column: "SourceFileSha256",
                unique: true,
                filter: "\"SourceFileSha256\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DEFECT_IMAGES_AiQueue",
                table: "DEFECT_IMAGES",
                columns: new[] { "AiStatus", "AiRequestedAtUtc" });

            // AI 初判改成背景佇列：原本的「處理中」（Pending）改名為 Processing，另外多了排隊中（Queued）
            migrationBuilder.Sql("UPDATE \"DEFECT_IMAGES\" SET \"AiStatus\" = 'Processing' WHERE \"AiStatus\" = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE \"DEFECT_IMAGES\" SET \"AiStatus\" = 'Pending' WHERE \"AiStatus\" IN ('Queued', 'Processing')");

            migrationBuilder.DropIndex(
                name: "IX_INSPECTION_BATCHES_SourceFileSha256",
                table: "INSPECTION_BATCHES");

            migrationBuilder.DropIndex(
                name: "IX_DEFECT_IMAGES_AiQueue",
                table: "DEFECT_IMAGES");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "INSPECTION_BATCHES");

            migrationBuilder.DropColumn(
                name: "SourceFileSha256",
                table: "INSPECTION_BATCHES");
        }
    }
}
