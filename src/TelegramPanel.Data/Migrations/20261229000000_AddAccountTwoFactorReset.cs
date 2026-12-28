using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TelegramPanel.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229000000_AddAccountTwoFactorReset")]
public sealed class AddAccountTwoFactorReset : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>("TwoFactorResetUntilUtc", "Accounts", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<bool>("TwoFactorResetReady", "Accounts", type: "INTEGER", nullable: false, defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            migrationBuilder.Sql("ALTER TABLE Accounts DROP COLUMN TwoFactorResetReady;");
            migrationBuilder.Sql("ALTER TABLE Accounts DROP COLUMN TwoFactorResetUntilUtc;");
            return;
        }

        migrationBuilder.DropColumn("TwoFactorResetReady", "Accounts");
        migrationBuilder.DropColumn("TwoFactorResetUntilUtc", "Accounts");
    }
}
