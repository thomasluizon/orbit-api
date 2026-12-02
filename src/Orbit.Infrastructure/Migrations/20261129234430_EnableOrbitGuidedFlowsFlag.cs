using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EnableOrbitGuidedFlowsFlag : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.UpdateData(
                table: "AppFeatureFlags",
                keyColumn: "Key",
                keyValue: "orbit_guided_flows",
                columns: new[] { "Enabled", "UpdatedAtUtc" },
                values: new object[] { true, new DateTime(2026, 11, 29, 0, 0, 0, 0, DateTimeKind.Utc) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.UpdateData(
                table: "AppFeatureFlags",
                keyColumn: "Key",
                keyValue: "orbit_guided_flows",
                columns: new[] { "Enabled", "UpdatedAtUtc" },
                values: new object[] { false, new DateTime(2026, 11, 12, 0, 0, 0, 0, DateTimeKind.Utc) });
        }
    }
}
