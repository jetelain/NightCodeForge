using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NightCodeForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceVerificationFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LastVerificationStatus",
                table: "Workspaces",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastVerificationSummary",
                table: "Workspaces",
                type: "TEXT",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastVerifiedAtUtc",
                table: "Workspaces",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastVerifiedCommitSha",
                table: "Workspaces",
                type: "TEXT",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastVerificationStatus",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "LastVerificationSummary",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "LastVerifiedAtUtc",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "LastVerifiedCommitSha",
                table: "Workspaces");
        }
    }
}
