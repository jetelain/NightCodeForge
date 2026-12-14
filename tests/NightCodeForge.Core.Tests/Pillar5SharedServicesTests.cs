using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Core.Tests;

public class Pillar5SharedServicesTests
{
    [Fact]
    public void ConfigBootstrapper_GenerateConfigJson_EmitsStrictLfLineEndings()
    {
        var json = ConfigBootstrapper.GenerateConfigJson(CodeStackPresets.DotNet, "main");

        Assert.DoesNotContain("\r\n", json);
        Assert.EndsWith("\n", json);
        Assert.Contains($"\"ncfVersion\": \"{NcfConstants.NcfVersion}\"", json);
        Assert.Contains("\"baseBranch\": \"main\"", json);
    }

    [Fact]
    public void SkillsInstaller_LoadsRequiredSkillsAndAssetsFromCoreAssembly()
    {
        var names = SkillsInstaller.GetEmbeddedSkillNames();
        foreach (var required in SkillsInstaller.GetRequiredSkillNames())
        {
            Assert.Contains(required, names);
            var skillMd = SkillsInstaller.GetEmbeddedSkillContent(required);
            Assert.NotNull(skillMd);
            Assert.Contains($"name: {required}", skillMd);
        }

        var asset = SkillsInstaller.ReadEmbeddedResource("skills/ncf-backlog-migrator/assets/TASK_TEMPLATE.md");
        Assert.NotNull(asset);
        Assert.Contains("## 📋 Requirements & Description", asset);
    }

    [Fact]
    public void SkillsInstaller_InstallSkills_NormalizesTextAssetsToLfWithoutBom()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ncf-skills-lf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            SkillsInstaller.InstallSkills(tempDir);

            var templateAssetPath = Path.Combine(tempDir, ".agents", "skills", "ncf-backlog-migrator", "assets", "TASK_TEMPLATE.md");
            Assert.True(File.Exists(templateAssetPath));

            var bytes = File.ReadAllBytes(templateAssetPath);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "Asset file must not emit UTF-8 BOM.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
