using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NightCodeForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOpenAiSessionUsageCheckpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OpenAiSessionUsageCheckpoints",
                columns: table => new
                {
                    SessionId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    AccumulatedRequests = table.Column<int>(type: "INTEGER", nullable: false),
                    AccumulatedInputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    AccumulatedCachedInputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    AccumulatedOutputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    AccumulatedElapsedMs = table.Column<double>(type: "REAL", nullable: false),
                    AccumulatedTotalCostUsd = table.Column<decimal>(type: "TEXT", nullable: true),
                    FlushedRequests = table.Column<int>(type: "INTEGER", nullable: false),
                    FlushedInputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    FlushedCachedInputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    FlushedOutputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                    FlushedElapsedMs = table.Column<double>(type: "REAL", nullable: false),
                    FlushedTotalCostUsd = table.Column<decimal>(type: "TEXT", nullable: true),
                    LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OpenAiSessionUsageCheckpoints", x => x.SessionId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OpenAiSessionUsageCheckpoints_LastSeenAtUtc",
                table: "OpenAiSessionUsageCheckpoints",
                column: "LastSeenAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OpenAiSessionUsageCheckpoints");
        }
    }
}
