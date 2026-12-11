using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NativeOrchestrator.Data.SqlServer.Migrations;

/// <inheritdoc />
public partial class _20261211134636_AddMaintenance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "MaintenanceLeases",
            schema: "saga",
            columns: table => new
            {
                TaskName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Owner = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                Token = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LastCompletedOccurrenceUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                LastCompletedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaintenanceLeases", x => x.TaskName);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Sagas_CompletedAtUtc",
            schema: "saga",
            table: "Sagas",
            column: "CompletedAtUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "MaintenanceLeases",
            schema: "saga");

        migrationBuilder.DropIndex(
            name: "IX_Sagas_CompletedAtUtc",
            schema: "saga",
            table: "Sagas");
    }
}
