using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NightCodeForge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemapThinkingEffortAndDropThinkingTokenBudget : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Align persisted ThinkingEffort ordinals with Microsoft.Extensions.AI.ReasoningEffort:
            // remap legacy High (3) -> ExtraHigh (4) while preserving existing CustomBudget (4) as ExtraHigh (4).
            migrationBuilder.Sql(@"
UPDATE ""AgentProfiles""
SET ""ThinkingEffort"" = 4
WHERE ""ThinkingEffort"" = 3;");

            // Remap DifficultyOverrides JSON entries (serialized with default System.Text.Json:
            // PascalCase properties and integer enum values): 3 -> 4, preserving 4, and strip ThinkingTokenBudget.
            migrationBuilder.Sql(@"
UPDATE ""AgentProfiles""
SET ""DifficultyOverrides"" = (
    SELECT json_group_object(
        je.key,
        CASE
            WHEN je.type = 'object' AND json_type(je.value, '$.ThinkingEffort') = 'integer' AND json_extract(je.value, '$.ThinkingEffort') = 3
                THEN json_set(json_remove(je.value, '$.ThinkingTokenBudget'), '$.ThinkingEffort', 4)
            WHEN je.type = 'object'
                THEN json_remove(je.value, '$.ThinkingTokenBudget')
            WHEN je.type = 'array' THEN json(je.value)
            WHEN je.type = 'true' THEN json('true')
            WHEN je.type = 'false' THEN json('false')
            WHEN je.type = 'null' THEN json('null')
            ELSE je.value
        END
    )
    FROM json_each(""AgentProfiles"".""DifficultyOverrides"") AS je
)
WHERE CASE
        WHEN ""DifficultyOverrides"" IS NOT NULL AND json_valid(""DifficultyOverrides"")
          THEN CASE
                 WHEN json_type(""DifficultyOverrides"") = 'object'
                   THEN (SELECT COUNT(*) FROM json_each(""AgentProfiles"".""DifficultyOverrides"")) > 0
                 ELSE 0
               END
        ELSE 0
      END = 1;");

            migrationBuilder.DropColumn(
                name: "ThinkingTokenBudget",
                table: "AgentProfiles");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ThinkingTokenBudget",
                table: "AgentProfiles",
                type: "INTEGER",
                nullable: true);

            // Best-effort reverse mapping: both legacy High (3) and CustomBudget (4) merged into ExtraHigh (4).
            migrationBuilder.Sql(@"
UPDATE ""AgentProfiles""
SET ""ThinkingEffort"" = 3
WHERE ""ThinkingEffort"" = 4;");

            migrationBuilder.Sql(@"
UPDATE ""AgentProfiles""
SET ""DifficultyOverrides"" = (
    SELECT json_group_object(
        je.key,
        CASE
            WHEN je.type = 'object' AND json_type(je.value, '$.ThinkingEffort') = 'integer' AND json_extract(je.value, '$.ThinkingEffort') = 4
                THEN json_set(je.value, '$.ThinkingEffort', 3)
            WHEN je.type = 'object' THEN json(je.value)
            WHEN je.type = 'array' THEN json(je.value)
            WHEN je.type = 'true' THEN json('true')
            WHEN je.type = 'false' THEN json('false')
            WHEN je.type = 'null' THEN json('null')
            ELSE je.value
        END
    )
    FROM json_each(""AgentProfiles"".""DifficultyOverrides"") AS je
)
WHERE CASE
        WHEN ""DifficultyOverrides"" IS NOT NULL AND json_valid(""DifficultyOverrides"")
          THEN CASE
                 WHEN json_type(""DifficultyOverrides"") = 'object'
                   THEN (SELECT COUNT(*) FROM json_each(""AgentProfiles"".""DifficultyOverrides"")) > 0
                 ELSE 0
               END
        ELSE 0
      END = 1;");
        }
    }
}
