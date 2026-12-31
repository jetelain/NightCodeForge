namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Canonical implementation type identifiers registered in <see cref="IWorkflowStageRegistry"/>.
/// </summary>
public static class StageImplementationTypes
{
    public const string Agentic = "agentic";
    public const string DeterministicBuild = "deterministic-build";
    public const string DeterministicTest = "deterministic-test";
    public const string DeterministicTestWithCoverage = "deterministic-test-with-coverage";
    public const string DeterministicFormat = "deterministic-format";
    public const string DeterministicSast = "deterministic-sast";
    public const string DeterministicSecurityGuardrail = "deterministic-security-guardrail";
    public const string DeterministicPathScope = "deterministic-path-scope";
    public const string DeterministicRatchet = "deterministic-ratchet";
    public const string DeterministicComposite = "deterministic-composite";
    public const string DeterministicScript = "deterministic-script";
}
