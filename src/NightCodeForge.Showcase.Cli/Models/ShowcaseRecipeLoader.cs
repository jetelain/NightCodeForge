using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NightCodeForge.Showcase.Cli.Exceptions;

namespace NightCodeForge.Showcase.Cli.Models;

/// <summary>
/// Loads and validates declarative <c>showcase-recipe.json</c> files.
/// </summary>
public static class ShowcaseRecipeLoader
{
    public static readonly JsonSerializerOptions SerializerOptions = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static ShowcaseRecipe Load(string? recipePath)
    {
        if (string.IsNullOrWhiteSpace(recipePath))
        {
            return new ShowcaseRecipe();
        }

        var fullPath = Path.GetFullPath(recipePath);
        if (!File.Exists(fullPath))
        {
            throw new ShowcaseCliException($"Showcase recipe file was not found: '{fullPath}'.");
        }

        try
        {
            var json = File.ReadAllText(fullPath);
            var recipe = JsonSerializer.Deserialize<ShowcaseRecipe>(json, SerializerOptions)
                ?? throw new ShowcaseCliException($"Showcase recipe '{fullPath}' deserialized to null.");
            ValidateRecipe(recipe, fullPath);
            return recipe;
        }
        catch (JsonException ex)
        {
            throw new ShowcaseCliException($"Malformed showcase recipe JSON in '{fullPath}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ShowcaseCliException($"Failed to read showcase recipe '{fullPath}': {ex.Message}", ex);
        }
    }

    private static void ValidateRecipe(ShowcaseRecipe recipe, string fullPath)
    {
        if (recipe.WorkspaceSelection.MaxWorkspaces <= 0)
        {
            throw new ShowcaseCliException($"Invalid showcase recipe '{fullPath}': workspaceSelection.maxWorkspaces must be positive.");
        }

        if (recipe.TaskSelection.MaxTasksPerWorkspace <= 0)
        {
            throw new ShowcaseCliException($"Invalid showcase recipe '{fullPath}': taskSelection.maxTasksPerWorkspace must be positive.");
        }

        if (recipe.ReferenceNowBufferMinutes < 0)
        {
            throw new ShowcaseCliException($"Invalid showcase recipe '{fullPath}': referenceNowBufferMinutes must be non-negative.");
        }

        foreach (var rule in recipe.Anonymization.StringReplacements)
        {
            if (rule.IsRegex && !string.IsNullOrEmpty(rule.Pattern))
            {
                try
                {
                    _ = new Regex(rule.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                }
                catch (ArgumentException ex)
                {
                    throw new ShowcaseCliException(
                        $"Invalid regex pattern '{rule.Pattern}' in showcase recipe '{fullPath}': {ex.Message}", ex);
                }
            }
        }
    }
}
