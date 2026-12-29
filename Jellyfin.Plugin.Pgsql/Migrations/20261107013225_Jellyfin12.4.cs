using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Jellyfin.Plugin.Pgsql.Migrations
{
    /// <inheritdoc />
    public partial class Jellyfin124 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Only replaces the full indexes from 12.1. Databases whose indexes are partial already are left alone.
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('public."IX_BaseItems_ExtraType_OwnerId"') AND indpred IS NULL) THEN
                        DROP INDEX public."IX_BaseItems_ExtraType_OwnerId";
                    END IF;
                    IF EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('public."IX_BaseItems_OwnerId"') AND indpred IS NULL) THEN
                        DROP INDEX public."IX_BaseItems_OwnerId";
                    END IF;
                END $$;
                CREATE INDEX IF NOT EXISTS "IX_BaseItems_ExtraType_OwnerId" ON public."BaseItems" ("ExtraType", "OwnerId") WHERE "ExtraType" IS NOT NULL;
                CREATE INDEX IF NOT EXISTS "IX_BaseItems_OwnerId" ON public."BaseItems" ("OwnerId") WHERE "OwnerId" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BaseItems_ExtraType_OwnerId",
                table: "BaseItems");

            migrationBuilder.DropIndex(
                name: "IX_BaseItems_OwnerId",
                table: "BaseItems");

            migrationBuilder.CreateIndex(
                name: "IX_BaseItems_ExtraType_OwnerId",
                table: "BaseItems",
                columns: new[] { "ExtraType", "OwnerId" });

            migrationBuilder.CreateIndex(
                name: "IX_BaseItems_OwnerId",
                table: "BaseItems",
                column: "OwnerId");
        }
    }
}
