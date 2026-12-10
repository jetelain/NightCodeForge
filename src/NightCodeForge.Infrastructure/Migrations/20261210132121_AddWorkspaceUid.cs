using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NightCodeForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceUid : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "Uid",
                table: "Workspaces",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.Sql(@"
UPDATE ""Workspaces""
SET ""Uid"" = printf('4E434657-%04X-4000-8000-%012X', (""Id"" >> 48) & 65535, ""Id"" & 281474976710655)
WHERE ""Uid"" IS NULL OR ""Uid"" = '' OR ""Uid"" = '00000000-0000-0000-0000-000000000000';
");

            migrationBuilder.CreateIndex(
                name: "IX_Workspaces_Uid",
                table: "Workspaces",
                column: "Uid",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Workspaces_Uid",
                table: "Workspaces");

            migrationBuilder.DropColumn(
                name: "Uid",
                table: "Workspaces");
        }
    }
}
