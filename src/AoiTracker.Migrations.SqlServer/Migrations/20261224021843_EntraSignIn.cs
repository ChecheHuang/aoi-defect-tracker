using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class EntraSignIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "PasswordHash",
                table: "APP_USERS",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200);

            migrationBuilder.AddColumn<string>(
                name: "ExternalProvider",
                table: "APP_USERS",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalSubject",
                table: "APP_USERS",
                type: "nvarchar(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalTenantId",
                table: "APP_USERS",
                type: "nvarchar(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.UpdateData(
                table: "APP_USERS",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ExternalProvider", "ExternalSubject", "ExternalTenantId" },
                values: new object[] { null, null, null });

            migrationBuilder.UpdateData(
                table: "APP_USERS",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ExternalProvider", "ExternalSubject", "ExternalTenantId" },
                values: new object[] { null, null, null });

            migrationBuilder.UpdateData(
                table: "APP_USERS",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ExternalProvider", "ExternalSubject", "ExternalTenantId" },
                values: new object[] { null, null, null });

            migrationBuilder.CreateIndex(
                name: "IX_APP_USERS_External",
                table: "APP_USERS",
                columns: new[] { "ExternalProvider", "ExternalTenantId", "ExternalSubject" },
                unique: true,
                filter: "[ExternalProvider] IS NOT NULL AND [ExternalTenantId] IS NOT NULL AND [ExternalSubject] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 回滾時 PasswordHash 要改回 NOT NULL，但 Microsoft 登入建立的帳號是 NULL。先填一個「格式正確、永遠比對不到」的雜湊
            // （Base64 的單一 0x00 位元組：PasswordHasher 認得版本、長度不對就回 Failed，不會丟例外），這些帳號回滾後等於停用。
            // 不能填空字串：Oracle 的 '' 就是 NULL，ALTER 一樣會 ORA-02296 失敗；Oracle 的 DDL 又會自動 commit，
            // 失敗時前面已經刪掉的欄位與索引回不來，資料庫會停在半套的狀態，所以這一步一定要放在最前面
            migrationBuilder.Sql("""UPDATE "APP_USERS" SET "PasswordHash" = 'AA==' WHERE "PasswordHash" IS NULL""");

            migrationBuilder.DropIndex(
                name: "IX_APP_USERS_External",
                table: "APP_USERS");

            migrationBuilder.DropColumn(
                name: "ExternalProvider",
                table: "APP_USERS");

            migrationBuilder.DropColumn(
                name: "ExternalSubject",
                table: "APP_USERS");

            migrationBuilder.DropColumn(
                name: "ExternalTenantId",
                table: "APP_USERS");

            migrationBuilder.AlterColumn<string>(
                name: "PasswordHash",
                table: "APP_USERS",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(200)",
                oldMaxLength: 200,
                oldNullable: true);
        }
    }
}
