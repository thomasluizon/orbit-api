using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BackfillAiNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // https://www.postgresql.org/docs/17/explicit-locking.html: each id range commits alone, so a row lock lasts for one range only.
            for (var range = 0; range < 16; range++)
            {
                var after = $"{range:x}0000000-0000-0000-0000-000000000000";
                var upTo = range == 15 ? "ffffffff-ffff-ffff-ffff-ffffffffffff" : $"{range + 1:x}0000000-0000-0000-0000-000000000000";
                migrationBuilder.Sql($"""
                    UPDATE "Users" SET "ProactiveAiEnabled" = "ProactiveAstraEnabled", "HasTriedAi" = "HasTriedAstra"
                    WHERE "Id" > '{after}' AND "Id" <= '{upTo}';
                    """, suppressTransaction: true);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
