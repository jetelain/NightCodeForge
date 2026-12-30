using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NightCodeForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSandboxCustomization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SandboxEnvVarDefinitions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<int>(type: "INTEGER", nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    NormalizedName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PlainValue = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                    IsSecret = table.Column<bool>(type: "INTEGER", nullable: false),
                    ExposurePolicy = table.Column<int>(type: "INTEGER", nullable: false),
                    AllowInReadOnlyIdeation = table.Column<bool>(type: "INTEGER", nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SandboxEnvVarDefinitions", x => x.Id);
                    table.CheckConstraint("CK_SandboxEnvVarDefinitions_SecretPlainValueNull", "\"IsSecret\" = 0 OR \"PlainValue\" IS NULL");
                    table.ForeignKey(
                        name: "FK_SandboxEnvVarDefinitions_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SandboxReferenceMounts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<int>(type: "INTEGER", nullable: true),
                    Alias = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NormalizedAlias = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SourceKind = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetWorkspaceUid = table.Column<Guid>(type: "TEXT", nullable: true),
                    HostDirectoryPath = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    Description = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SandboxReferenceMounts", x => x.Id);
                    table.CheckConstraint("CK_SandboxReferenceMounts_SourceKindExclusivity", "(\"SourceKind\" = 0 AND \"TargetWorkspaceUid\" IS NOT NULL AND \"HostDirectoryPath\" IS NULL) OR (\"SourceKind\" = 1 AND \"TargetWorkspaceUid\" IS NULL AND \"HostDirectoryPath\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_SandboxReferenceMounts_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSandboxEnvVarBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WorkspaceId = table.Column<int>(type: "INTEGER", nullable: false),
                    EnvVarDefinitionId = table.Column<int>(type: "INTEGER", nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSandboxEnvVarBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkspaceSandboxEnvVarBindings_SandboxEnvVarDefinitions_EnvVarDefinitionId",
                        column: x => x.EnvVarDefinitionId,
                        principalTable: "SandboxEnvVarDefinitions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WorkspaceSandboxEnvVarBindings_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSandboxReferenceBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    WorkspaceId = table.Column<int>(type: "INTEGER", nullable: false),
                    ReferenceMountId = table.Column<int>(type: "INTEGER", nullable: false),
                    AliasOverride = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    NormalizedAliasOverride = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    DescriptionOverride = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSandboxReferenceBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkspaceSandboxReferenceBindings_SandboxReferenceMounts_ReferenceMountId",
                        column: x => x.ReferenceMountId,
                        principalTable: "SandboxReferenceMounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WorkspaceSandboxReferenceBindings_Workspaces_WorkspaceId",
                        column: x => x.WorkspaceId,
                        principalTable: "Workspaces",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SandboxEnvVarDefinitions_NormalizedName",
                table: "SandboxEnvVarDefinitions",
                column: "NormalizedName",
                unique: true,
                filter: "\"WorkspaceId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SandboxEnvVarDefinitions_Uid",
                table: "SandboxEnvVarDefinitions",
                column: "Uid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SandboxEnvVarDefinitions_WorkspaceId_NormalizedName",
                table: "SandboxEnvVarDefinitions",
                columns: new[] { "WorkspaceId", "NormalizedName" },
                unique: true,
                filter: "\"WorkspaceId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SandboxReferenceMounts_NormalizedAlias",
                table: "SandboxReferenceMounts",
                column: "NormalizedAlias",
                unique: true,
                filter: "\"WorkspaceId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SandboxReferenceMounts_TargetWorkspaceUid",
                table: "SandboxReferenceMounts",
                column: "TargetWorkspaceUid");

            migrationBuilder.CreateIndex(
                name: "IX_SandboxReferenceMounts_Uid",
                table: "SandboxReferenceMounts",
                column: "Uid",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SandboxReferenceMounts_WorkspaceId_NormalizedAlias",
                table: "SandboxReferenceMounts",
                columns: new[] { "WorkspaceId", "NormalizedAlias" },
                unique: true,
                filter: "\"WorkspaceId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSandboxEnvVarBindings_EnvVarDefinitionId",
                table: "WorkspaceSandboxEnvVarBindings",
                column: "EnvVarDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSandboxEnvVarBindings_WorkspaceId_EnvVarDefinitionId",
                table: "WorkspaceSandboxEnvVarBindings",
                columns: new[] { "WorkspaceId", "EnvVarDefinitionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSandboxReferenceBindings_ReferenceMountId",
                table: "WorkspaceSandboxReferenceBindings",
                column: "ReferenceMountId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSandboxReferenceBindings_WorkspaceId_NormalizedAliasOverride",
                table: "WorkspaceSandboxReferenceBindings",
                columns: new[] { "WorkspaceId", "NormalizedAliasOverride" },
                unique: true,
                filter: "\"NormalizedAliasOverride\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSandboxReferenceBindings_WorkspaceId_ReferenceMountId",
                table: "WorkspaceSandboxReferenceBindings",
                columns: new[] { "WorkspaceId", "ReferenceMountId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WorkspaceSandboxEnvVarBindings");

            migrationBuilder.DropTable(
                name: "WorkspaceSandboxReferenceBindings");

            migrationBuilder.DropTable(
                name: "SandboxEnvVarDefinitions");

            migrationBuilder.DropTable(
                name: "SandboxReferenceMounts");
        }
    }
}
