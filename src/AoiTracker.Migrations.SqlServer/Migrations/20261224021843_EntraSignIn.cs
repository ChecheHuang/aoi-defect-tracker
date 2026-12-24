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
