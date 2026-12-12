using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orbit.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ExpandAiNames : Migration
    {
        private const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";
        private const string BlockColumns = "\"Id\", \"UserId\", \"Form\", \"DefinitionJson\", \"CreatedAtUtc\", \"ExpiresAtUtc\", "
            + "\"AnsweredAtUtc\", \"InvalidatedAtUtc\", \"AnswerJson\", \"ResponseJson\", \"CommittedResponseJson\", \"ReservedAllowanceDate\"";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var postgres = migrationBuilder.ActiveProvider != Sqlite;
            // https://www.postgresql.org/docs/17/explicit-locking.html: this lock stops each block write between the row copy and the mirror triggers.
            if (postgres)
                migrationBuilder.Sql("""SET LOCAL lock_timeout = '5s'; LOCK TABLE "IssuedAstraBlocks" IN SHARE ROW EXCLUSIVE MODE;""");

            migrationBuilder.AddColumn<bool>(name: "ProactiveAiEnabled", table: "Users", type: "boolean", nullable: false, defaultValue: true);
            migrationBuilder.AddColumn<bool>(name: "HasTriedAi", table: "Users", type: "boolean", nullable: false, defaultValue: false);
            migrationBuilder.CreateTable(
                name: "IssuedAiBlocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Form = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DefinitionJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AnsweredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AnswerJson = table.Column<string>(type: "jsonb", nullable: true),
                    ResponseJson = table.Column<string>(type: "text", nullable: true),
                    CommittedResponseJson = table.Column<string>(type: "text", nullable: true),
                    ReservedAllowanceDate = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuedAiBlocks", x => x.Id);
                    table.ForeignKey("FK_IssuedAiBlocks_Users_UserId", x => x.UserId, "Users", "Id", onDelete: ReferentialAction.Cascade);
                });
            migrationBuilder.CreateIndex(name: "IX_IssuedAiBlocks_ExpiresAtUtc", table: "IssuedAiBlocks", column: "ExpiresAtUtc");
            migrationBuilder.CreateIndex(name: "IX_IssuedAiBlocks_UserId_CreatedAtUtc", table: "IssuedAiBlocks", columns: ["UserId", "CreatedAtUtc"]);
            migrationBuilder.Sql($"""INSERT INTO "IssuedAiBlocks" ({BlockColumns}) SELECT {BlockColumns} FROM "IssuedAstraBlocks";""");
            migrationBuilder.Sql("""
                INSERT INTO "AppConfigs" ("Key", "Value", "Description")
                SELECT 'AiGroundingEnforce', "Value", "Description" FROM "AppConfigs" WHERE "Key" = 'AstraGroundingEnforce'
                ON CONFLICT DO NOTHING;
                """);

            if (!postgres) return;
            // https://www.postgresql.org/docs/17/sql-createtrigger.html: triggers fire in name order, so each Normalize trigger runs before the sync.
            migrationBuilder.Sql("""
                CREATE FUNCTION "NormalizeUsersProactiveAiEnabled"() RETURNS trigger AS $normalize$
                BEGIN
                    NEW."ProactiveAiEnabled" := COALESCE(NEW."ProactiveAiEnabled", TRUE);
                    RETURN NEW;
                END;
                $normalize$ LANGUAGE plpgsql;
                CREATE TRIGGER "NormalizeProactiveAiEnabledOnWrite" BEFORE INSERT OR UPDATE ON "Users"
                FOR EACH ROW EXECUTE FUNCTION "NormalizeUsersProactiveAiEnabled"();

                CREATE FUNCTION sync_users_ai_columns_expand() RETURNS trigger LANGUAGE plpgsql AS $sync$
                BEGIN
                    IF TG_OP = 'INSERT' THEN
                        NEW."ProactiveAiEnabled" := NEW."ProactiveAiEnabled" AND NEW."ProactiveAstraEnabled";
                        NEW."HasTriedAi" := NEW."HasTriedAi" OR NEW."HasTriedAstra";
                        RETURN NEW;
                    END IF;
                    IF NEW."ProactiveAstraEnabled" IS DISTINCT FROM OLD."ProactiveAstraEnabled"
                        AND NEW."ProactiveAiEnabled" IS NOT DISTINCT FROM OLD."ProactiveAiEnabled" THEN
                        NEW."ProactiveAiEnabled" := NEW."ProactiveAstraEnabled";
                    END IF;
                    IF NEW."HasTriedAstra" IS DISTINCT FROM OLD."HasTriedAstra"
                        AND NEW."HasTriedAi" IS NOT DISTINCT FROM OLD."HasTriedAi" THEN
                        NEW."HasTriedAi" := NEW."HasTriedAstra";
                    END IF;
                    RETURN NEW;
                END;
                $sync$;
                CREATE TRIGGER sync_users_ai_columns_expand_on_write BEFORE INSERT OR UPDATE ON "Users"
                FOR EACH ROW EXECUTE FUNCTION sync_users_ai_columns_expand();
                """);
            migrationBuilder.Sql(MirrorSql("mirror_issued_blocks_to_ai", "IssuedAstraBlocks", "IssuedAiBlocks"));
            migrationBuilder.Sql(MirrorSql("mirror_issued_blocks_from_ai", "IssuedAiBlocks", "IssuedAstraBlocks"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (migrationBuilder.ActiveProvider != Sqlite)
                migrationBuilder.Sql("""
                    SET LOCAL lock_timeout = '5s';
                    DROP TRIGGER IF EXISTS mirror_issued_blocks_to_ai_on_write ON "IssuedAstraBlocks";
                    DROP FUNCTION IF EXISTS mirror_issued_blocks_to_ai();
                    DROP TRIGGER IF EXISTS mirror_issued_blocks_from_ai_on_write ON "IssuedAiBlocks";
                    DROP FUNCTION IF EXISTS mirror_issued_blocks_from_ai();
                    DROP TRIGGER IF EXISTS sync_users_ai_columns_expand_on_write ON "Users";
                    DROP FUNCTION IF EXISTS sync_users_ai_columns_expand();
                    DROP TRIGGER IF EXISTS "NormalizeProactiveAiEnabledOnWrite" ON "Users";
                    DROP FUNCTION IF EXISTS "NormalizeUsersProactiveAiEnabled"();
                    """);
            migrationBuilder.DropTable(name: "IssuedAiBlocks");
            migrationBuilder.DropColumn(name: "ProactiveAiEnabled", table: "Users");
            migrationBuilder.DropColumn(name: "HasTriedAi", table: "Users");
            migrationBuilder.Sql("""DELETE FROM "AppConfigs" WHERE "Key" = 'AiGroundingEnforce';""");
        }

        private static string MirrorSql(string function, string source, string target)
        {
            var columns = BlockColumns.Split(", ");
            return $"""
                CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $mirror$
                BEGIN
                    IF pg_trigger_depth() = 1 THEN
                        IF TG_OP = 'DELETE' THEN
                            DELETE FROM "{target}" WHERE "Id" = OLD."Id";
                        ELSE
                            INSERT INTO "{target}" ({BlockColumns})
                            VALUES ({string.Join(", ", columns.Select(column => "NEW." + column))})
                            ON CONFLICT ("Id") DO UPDATE SET {string.Join(", ", columns.Skip(1).Select(column => $"{column} = EXCLUDED.{column}"))};
                        END IF;
                    END IF;
                    RETURN NULL;
                END;
                $mirror$;
                CREATE TRIGGER {function}_on_write AFTER INSERT OR UPDATE OR DELETE ON "{source}"
                FOR EACH ROW EXECUTE FUNCTION {function}();
                """;
        }
    }
}
