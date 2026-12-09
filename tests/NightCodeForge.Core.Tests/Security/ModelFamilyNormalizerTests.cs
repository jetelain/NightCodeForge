using NightCodeForge.Core.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public class ModelFamilyNormalizerTests
{
    [Theory]
    [InlineData("jetelain/Flint", "flint")]
    [InlineData("jetelain/Gemma-4-26B-A4B", "gemma")]
    [InlineData("gemma3:27b", "gemma")]
    [InlineData("qwen3.8-27b:latest", "qwen")]
    [InlineData("Qwen2.5-Coder:32b", "qwen")]
    [InlineData("o1-mini", "o1")]
    [InlineData("o3", "o3")]
    [InlineData("o4-mini:latest", "o4")]
    [InlineData("gpt-4.1", "gpt")]
    [InlineData("gpt-4o", "gpt")]
    [InlineData("deepseek-r1", "deepseek")]
    [InlineData("hf.co/unsloth/Llama-3.1-70B:Q4", "llama")]
    [InlineData("meta-llama/Meta-Llama-3.1-70B-Instruct", "llama")]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    public void ExtractFamily_NormalizesModelIdentifiers(string? modelId, string? expectedFamily)
    {
        Assert.Equal(expectedFamily, ModelFamilyNormalizer.ExtractFamily(modelId));
    }

    [Theory]
    [InlineData("jetelain/Gemma-4-26B-A4B", "gemma3:27b", true)]
    [InlineData("qwen3.8-27b:latest", "Qwen2.5-Coder:32b", true)]
    [InlineData("o1-mini", "o1-preview", true)]
    [InlineData("o1-mini", "o3-mini", false)]
    [InlineData("meta-llama/Meta-Llama-3.1-70B-Instruct", "llama3.1:70b", true)]
    [InlineData("jetelain/Flint", "qwen3.8-27b:latest", false)]
    [InlineData(null, "gemma3:27b", false)]
    [InlineData("   ", "", false)]
    public void IsSameFamily_DetectsSharedAndDistinctFamilies(string? modelA, string? modelB, bool expectedSame)
    {
        Assert.Equal(expectedSame, ModelFamilyNormalizer.IsSameFamily(modelA, modelB));
    }
}
