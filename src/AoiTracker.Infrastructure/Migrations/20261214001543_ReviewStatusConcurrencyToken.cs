using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AoiTracker.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReviewStatusConcurrencyToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 只把 REVIEW_STATUS 設成 EF 的併發權杖，資料表結構不變
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
