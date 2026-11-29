using RenzoBackend.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System;

#nullable disable

namespace RenzoBackend.EFMigrations
{
    /// <summary>Auto-buy's button presses (per-day limit), and a refused site password held back.</summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261128200000_AddAutoBuyPurchases")]
    public partial class AddAutoBuyPurchases : Microsoft.EntityFrameworkCore.Migrations.Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AutoBuyPurchases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SeriesId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChapterNumber = table.Column<decimal>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", nullable: false),
                    Price = table.Column<decimal>(type: "TEXT", nullable: true),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                },
                constraints: table => table.PrimaryKey("PK_AutoBuyPurchases", x => x.Id));
            migrationBuilder.AddColumn<bool>(
                name: "PasswordRejected", table: "SiteCredentials", type: "INTEGER", nullable: false, defaultValue: false);
            migrationBuilder.CreateIndex(
                name: "IX_AutoBuyPurchases_UserId_At",
                table: "AutoBuyPurchases",
                columns: new[] { "UserId", "At" });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "AutoBuyPurchases");
            migrationBuilder.DropColumn(name: "PasswordRejected", table: "SiteCredentials");
        }
    }
}
