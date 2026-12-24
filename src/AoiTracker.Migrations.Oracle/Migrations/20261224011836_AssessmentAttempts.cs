using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.Oracle.Migrations
{
    /// <inheritdoc />
    public partial class AssessmentAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AiAttempts",
                table: "DEFECT_IMAGES",
                type: "NUMBER(10)",
                nullable: false,
                defaultValue: 0);

            // 自動匯入的雜湊改成只記「每一列都沒錯」的檔案；之前記下的、有沒匯入的列（錯誤或重複）的清掉，
            // 修好原因後同一份檔案再丟一次才補得進去（分不出是錯誤還是重複，一起清掉也安全：重丟時重複的列會被略過）
            migrationBuilder.Sql("UPDATE \"INSPECTION_BATCHES\" SET \"SourceFileSha256\" = NULL WHERE \"Source\" = 'Inbox' AND \"AcceptedRows\" < \"TotalRows\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AiAttempts",
                table: "DEFECT_IMAGES");
        }
    }
}
