using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TelegramPanel.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261230000000_AddAccountDeviceProfileSnapshot")]
public sealed class AddAccountDeviceProfileSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DeviceProfileSnapshot",
            table: "Accounts",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        if (ActiveProvider?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            migrationBuilder.Sql("ALTER TABLE Accounts DROP COLUMN DeviceProfileSnapshot;");
            return;
        }

        migrationBuilder.DropColumn(name: "DeviceProfileSnapshot", table: "Accounts");
    }
}
