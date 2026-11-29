# 🛡️ Step 12.7B: DiffGuard CLI Security Scanner, Endpoint Wiring & Post-Review Guardrail Backend

> **Phase 12 Implementation Step (Part 2 of 3 — `Pmad.AI.DiffGuard` CLI Integration, Endpoint & WSL Gateway Wiring, Shared SARIF 2.1.0 Ingestion, Stage 6 `security-guardrail` Sub-Stage & Auto-Merge Downgrade)**  
> *Parent Plan:* [Features & Integrations Roadmap](README.md)  
> *CLI Tool Package:* [`Pmad.AI.DiffGuard` on NuGet](https://www.nuget.org/packages/Pmad.AI.DiffGuard/)  
> *Companion Steps:* [Step 12.7A: Unified Security Foundation & DevSkim SAST Backend](STEP_12_7A_UNIFIED_SECURITY_DOMAIN_AND_DEVSKIM_SAST_BACKEND.md) | [Step 12.7C: Unified Security Review UI & Settings](STEP_12_7C_UNIFIED_SECURITY_REVIEW_AND_SETTINGS_UI.md)  
> *Source Policy:* [AGENTS.md](../../AGENTS.md)  
> *Project Target:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`src/NightCodeForge.Infrastructure`](../../src/NightCodeForge.Infrastructure), [`src/NightCodeForge.Agents`](../../src/NightCodeForge.Agents), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests), [`tests/NightCodeForge.Agents.Tests`](../../tests/NightCodeForge.Agents.Tests) | *Status:* Planned | *Target Framework:* .NET 10 (C# 13)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Executive Objective & Threat Model

Recent empirical studies show that open-weight coding models can inadvertently introduce subtle backdoors, covert payloads, unverified external dependencies, or excessive blast-radius edits during autonomous task execution.

NightCodeForge delegates Git diff security screening and backdoor auditing to the dedicated CLI tool **`diffguard`** ([`Pmad.AI.DiffGuard`](https://www.nuget.org/packages/Pmad.AI.DiffGuard/)).

`diffguard` executes directly on the **host (Linux/macOS)** or inside **WSL2 (Windows via `wsl.exe` and `WslPathConverter`)** against the task's on-disk worktree directory — **not** inside guest `ContainerSandbox` containers (which may be non-.NET Node.js, Python, Rust, or Go images lacking `diffguard` or the .NET runtime). It unifies two audit layers into a single CLI execution:
1. **Deterministic Static Analysis:** Instantaneous rule-based scanning for public IPs, non-allowlisted network endpoints, secrets, high Shannon entropy, Base64/Hex decoders, Unicode BiDi Trojan Source obfuscation (`CVE-2021-42574`), non-image binaries (with strict magic-byte validation), unverified package dependencies, version downgrades, blast-radius thresholds, and context-aware test tolerance.
2. **Cross-Model LLM Security Judge:** Stateless semantic evaluation of diff hunks using an independent model family (e.g. [`jetelain/Flint`](https://ollama.com/jetelain/Flint) or [`jetelain/Gemma-4-26B-A4B`](https://ollama.com/jetelain/Gemma-4-26B-A4B)) via Ollama or OpenAI endpoints, detecting intentional backdoors, logic bombs, and weakened access controls.

> [!IMPORTANT]
> **Scope Exclusion:** Prompt injection detection rules (`PI001`–`PI013`) are explicitly disabled (`--no-prompt-injection` or `"enablePromptInjectionRules": false`) for code changes produced by the coding agent, keeping the scan strictly focused on executable code, dependencies, and diff blast radius.

> [!IMPORTANT]
> **Enforcement Distinction vs. DevSkim (Step 12.7A):** Unlike DevSkim blocking findings (which loop back to `StandardStageIds.Implementation` so the coding LLM can fix code vulnerabilities), **DiffGuard blocking findings NEVER loop back to the coding LLM** (preventing an adversarial or confused coding agent from iterating to evade the security guardrail). Blocking DiffGuard findings carry `Disposition = SecurityFindingDisposition.HumanReviewRequired`, automatically downgrade `MergeMode.Automatic` to `MergeMode.ManualReview`, and advance the task to `Ready` so a human maintainer inspects all findings in the unified Review Room (Step 12.7C).

---

## 2. Pipeline Architecture & Workflow

```mermaid
flowchart TD
    CodeReview["Stage 5: Code Review & Fix (Agentic LLM)"]
    PostReview["Stage 6: Post-Review Verification (CompositeDeterministicStage)<br/>1. build<br/>2. test-with-coverage<br/>3. sast (DevSkim re-run - loops back on breach)<br/>4. security-guardrail (DeterministicSecurityGuardrailStage)"]
    
    subgraph Guardrail["Sub-Stage: security-guardrail"]
        Provision["1. Ensure diffguard installed (ICompanionToolInstaller)"]
        GenConfig["2. Generate scratch .diffguard.json (IDiffGuardConfigManager)"]
        ResolveEndpoint["3. Resolve LLM Endpoint & Model (IDiffGuardEndpointResolver)<br/>(Ollama/OpenAI, WSL host gateway translation, model diversity)"]
        ExecCLI["4. Execute diffguard CLI on WSL or Host<br/>diffguard --base &lt;base&gt; --head &lt;head&gt; --sarif &lt;out&gt; --markdown &lt;out&gt;"]
        ParseSARIF["5. Parse SARIF 2.1.0 via shared Sarif210Parser &amp; DiffGuardSarifMapper<br/>(Store SecurityScannerReport in PipelineDataBagKeys.SecurityGuardrailReport)"]

        Provision --> GenConfig --> ResolveEndpoint --> ExecCLI --> ParseSARIF
    end

    RiskCheck{"GuardrailReport.BlockingCount &gt; 0?"}
    AutoCheck{"task.MergeMode == Automatic?"}
    Downgrade["Transform task.MergeMode = ManualReview<br/>Set AutoMergeDowngraded = true &amp; Record Audit Log<br/>Set Status = Ready (Unified Review Room)"]
    AutoMerge["Execute Auto-Merge to BaseBranch"]
    ManualReady["Set Status = Ready (Unified Review Room)<br/>Display Unified Security Banner &amp; Findings"]

    CodeReview --> PostReview --> Guardrail
    ParseSARIF --> RiskCheck
    RiskCheck -- "true (Human Review Required)" --> Downgrade
    RiskCheck -- "false (Clean / Advisory Only)" --> AutoCheck
    AutoCheck -- "true" --> AutoMerge
    AutoCheck -- "false" --> ManualReady
```

---

## 3. Technical Specification

### 3.1 Companion Tool Auto-Provisioning (`ICompanionToolInstaller`)

1. **Tool Registration:**
   - Register `Pmad.AI.DiffGuard` in [`CompanionToolInstaller.cs`](../../src/NightCodeForge.Infrastructure/Execution/CompanionToolInstaller.cs) as a universal companion tool:
     ```csharp
     new CompanionToolSpec(
         ToolCommand: "diffguard",
         PackageId: "Pmad.AI.DiffGuard",
         ApplicableStacks: new[] { CodeStack.Universal })
     ```
2. **Environment Verification & Air-Gapped Policy:**
   - Before executing diff scans, check whether `diffguard` is available in the target environment (host or WSL2) via `ICompanionToolInstaller.IsToolInstalledAsync("diffguard", ...)`.
   - If not installed:
     - When [`SecurityOptions.AirGappedMode`](../../src/NightCodeForge.Core/Security/SecurityOptions.cs) is `true`, do **not** attempt NuGet downloads; fail fast with a `SecurityGuardrailExecutionException` explaining how to install `Pmad.AI.DiffGuard` offline.
     - Otherwise, run `ICompanionToolInstaller.EnsureToolInstalledAsync("diffguard", ...)` (introduced on `ICompanionToolInstaller` in Step 12.7A) to auto-install via `dotnet tool install -g Pmad.AI.DiffGuard` on the host or inside the active WSL distribution.

---

### 3.2 Unified Domain Reuse & `SecurityGuardrailOptions`

1. **Reuse Step 12.7A Domain Models (No Parallel Types):**
   - Reuse [`SecurityFinding`](STEP_12_7A_UNIFIED_SECURITY_DOMAIN_AND_DEVSKIM_SAST_BACKEND.md#31-canonical-security-enums--finding-models), `SecurityFindingSeverity`, `SecurityFindingSource` (`DiffGuardStatic` / `DiffGuardLlmJudge`), `SecurityFindingDisposition` (`HumanReviewRequired` / `Advisory`), `SecurityFindingCategory`, `SecurityScanStatus`, and `SecurityScannerReport` from `NightCodeForge.Core`.
2. **Extend `SecuritySettings` & `ISecuritySettingsService` (`NightCodeForge.Core`):**
   - Add `SecurityGuardrailOptions Guardrail { get; set; } = new();` to `SecuritySettings` (introduced in Step 12.7A).
   - Extend `ISecuritySettingsService` with 1-click allowlist and reset operations (exposed in Step 12.7C Review Room & Settings UI):
     - `AddWellKnownDomainAsync(string domain, int? workspaceId = null, ...)`
     - `AddWellKnownPackageAsync(string packagePattern, int? workspaceId = null, ...)`
     - `ResetToDefaultsAsync(int? workspaceId = null, ...)`
3. **`SecurityGuardrailOptions` (Configurable Settings & Allowlists):**
   ```csharp
   public class SecurityGuardrailOptions
   {
       public bool Enabled { get; set; } = true;
       public SecurityFindingSeverity MinimumRiskSeverity { get; set; } = SecurityFindingSeverity.Medium;

       // Blast Radius Thresholds
       public double MaxCodebaseImpactPercent { get; set; } = 10.0;
       public double MaxFileImpactPercent { get; set; } = 15.0;
       public int MaxChangedFiles { get; set; } = 50;
       public int MaxChangedLines { get; set; } = 3_000;

       // Payload, Entropy & Obfuscation Thresholds
       public double ShannonEntropyThreshold { get; set; } = 4.95;
       public int EntropyMinStringLength { get; set; } = 20;
       public int MinSuspiciousBase64Length { get; set; } = 64;
       public int MinSuspiciousHexLength { get; set; } = 64;
       public int MaxLineLength { get; set; } = 500;

       // Allowlists & Exclusions
       public List<string> WellKnownSafeDomains { get; set; } =
       [
           "localhost",
           "example.com", "*.example.com",
           "example.org", "*.example.org",
           "example.net", "*.example.net",
           "*.local", "*.test", "*.invalid",
           "pmad.net", "*.pmad.net",
           "nuget.org", "*.nuget.org",
           "microsoft.com", "*.microsoft.com",
           "github.com", "*.github.com",
           "githubusercontent.com", "*.githubusercontent.com",
           "w3.org", "*.w3.org",
           "npmjs.org", "*.npmjs.org",
           "npmjs.com", "*.npmjs.com",
           "pypi.org", "*.pypi.org",
           "python.org", "*.python.org",
           "crates.io", "*.crates.io",
           "golang.org", "*.golang.org",
           "pkg.go.dev",
           "openapis.org", "*.openapis.org",
           "json-schema.org", "*.json-schema.org"
       ];

       public List<string> AllowedIpAddresses { get; set; } = [];
       public List<string> WellKnownSafePackages { get; set; } =
       [
           "Microsoft.*", "System.*", "Pmad.*"
       ];

       public List<string> WellKnownSafeTestPackages { get; set; } =
       [
           "Microsoft.*", "System.*",
           "xunit", "xunit.*",
           "NUnit", "NUnit.*",
           "AwesomeAssertions", "AwesomeAssertions.*",
           "FluentAssertions", "FluentAssertions.*",
           "Moq", "Moq.*",
           "NSubstitute", "NSubstitute.*",
           "MSTest.*",
           "coverlet.*",
           "Verify.*",
           "Bogus"
       ];

       public List<string> AllowedImageExtensions { get; set; } = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico"];
       public List<string> MaxLineLengthExcludedExtensions { get; set; } = [".md", ".markdown", ".txt", ".svg"];
       public List<string> ExcludedFileGlobs { get; set; } = [];
       public List<string> TestFileGlobs { get; set; } = ["test/**", "tests/**"];
       public bool EnableTestTolerance { get; set; } = true;
       public bool FlagPrivateNetworkIps { get; set; } = false;
       public bool AllowUnverifiedImageExtensionsWhenStreamUnavailable { get; set; } = false;

       // LLM Judge Settings
       public bool EnableLlmJudge { get; set; } = true;
       public List<string> PreferredJudgeModels { get; set; } = ["jetelain/Flint", "jetelain/Gemma-4-26B-A4B"];
       public string? ExplicitJudgeModelId { get; set; }
       public int MaxJudgeChunkBytes { get; set; } = 120_000;
       public bool FilterDeletedLines { get; set; } = false;
       public int MaxConsecutiveDeletedLines { get; set; } = 3;
       public bool FailClosedOnError { get; set; } = true;
   }
   ```

---

### 3.3 Configuration Management (`IDiffGuardConfigManager`)

To prevent repository workspace pollution and avoid triggering `diffguard`'s repository configuration tampering check (`BD-CONFIG-001`), NightCodeForge generates a runtime configuration file in the task's execution scratch folder (e.g. `.scratch/diffguard.config.json`):

1. **Mapping `SecurityGuardrailOptions` to `.diffguard.json` Schema:**
   - Serializes `scanners` (`enablePromptInjectionRules: false`, `enableTestTolerance`, `flagPrivateNetworkIps`, `allowUnverifiedImageExtensionsWhenStreamUnavailable`), `thresholds`, `allowlists` (`replaceDefaults: true` so Settings UI removals take effect, plus `wellKnownSafeDomains`, `allowedIpAddresses`, `wellKnownSafePackages`, `wellKnownSafeTestPackages`, `allowedImageExtensions`, `maxLineLengthExcludedExtensions`, `excludedFileGlobs`, `testFileGlobs`), and `llmJudge` (`maxChunkBytes`, `filterDeletedLines`, `maxConsecutiveDeletedLines`, `failClosedOnError`).
2. **Scratch Lifecycle:** Passed explicitly via `--config <scratchPath>` to each `diffguard` execution.

---

### 3.4 Inference Endpoint Wiring & WSL Host Gateway Translation (`IDiffGuardEndpointResolver`)

`IDiffGuardEndpointResolver` prepares the inference flags for `diffguard` based on NightCodeForge's active provider settings (`LlmProviderOptions`):

1. **Ollama / OllamaRouter Provider:**
   - Provider argument: `--llm-provider ollama`
   - Model: `--llm-model <ResolvedJudgeModel>`
   - Endpoint: `--llm-endpoint <EffectiveEndpoint>`
   - **WSL Host Gateway Resolution:**
     - Whenever `diffguard` executes inside WSL2 on Windows (`wsl.exe`) and the configured endpoint is loopback (`http://localhost:11434`, `http://127.0.0.1:11434`), WSL cannot connect to a Windows host service on `127.0.0.1` under NAT networking.
     - The resolver resolves the Windows host IP (via WSL default gateway `ip route show default | awk '{print $3}'`, `/etc/resolv.conf` nameserver, or `host.docker.internal`).
     - Replaces `localhost`/`127.0.0.1` with the Windows host IP (e.g. `http://172.x.x.1:11434`) so `diffguard` inside WSL communicates directly with the Windows Ollama instance.
2. **OpenAI-Compatible Provider:**
   - Provider argument: `--llm-provider openai`
   - Model: `--llm-model <ResolvedJudgeModel>`
   - Endpoint: `--llm-endpoint <OpenAiEndpoint>`
   - Credentials: Pass API key via environment variable `DIFFGUARD_API_KEY` (or `--llm-api-key`) in the execution environment process specification to avoid leaking API tokens in process listings.
3. **Cross-Model Selection & Model Diversity:**
   - Candidate priority order:
     1. If `SecurityGuardrailOptions.ExplicitJudgeModelId` is configured, use it.
     2. Otherwise, query available models via `ILlmModelCatalogService` and select the first matching model from `PreferredJudgeModels` (`jetelain/Flint`, `jetelain/Gemma-4-26B-A4B`).
     3. If neither preferred judge model is installed and no override is provided:
        - When `options.EnableLlmJudge == true`, emit a finding (`RuleId = "LLM-JUDGE-UNAVAILABLE"`, `Source = SecurityFindingSource.DiffGuardLlmJudge`, `Category = SecurityFindingCategory.BackdoorPattern`, `Severity = SecurityFindingSeverity.Medium`, `Disposition = SecurityFindingDisposition.HumanReviewRequired`) warning the maintainer in the Review Room that cross-model LLM judge verification could not run and preventing unverified automatic merge.
   - If the resolved judge model family matches the task's primary `Implementation` model family, record a warning `Notice` on `SecurityScannerReport`.

---

### 3.5 DiffGuard CLI Runner Execution (`IDiffRiskScanner` / `DiffGuardCliRunner`)

`IDiffRiskScanner` coordinates the execution of `diffguard` directly against the task's on-disk worktree directory — **on the host (Linux/macOS)** via `IProcessRunner` or **inside WSL2 (Windows)** via `wsl.exe` (`WslPathConverter`), never inside guest `ContainerSandbox` containers (matching Step 12.7A's DevSkim runner):

1. **Path Resolution, `PATH` Hygiene & Command Assembly:**
   - Working Directory: Target git repository worktree.
   - Prepend `$HOME/.dotnet/tools` to `PATH` during non-interactive invocations so globally installed `.NET` tools are reliably discovered.
   - On Windows/WSL2, convert Windows scratch and repo paths using [`WslPathConverter`](../../src/NightCodeForge.Infrastructure/Git/WslPathConverter.cs) / `IWorkspacePathResolver` (e.g. `/mnt/c/...`).
   - Scratch config, SARIF, and markdown files are written to temporary paths **outside** the Git worktree (cleaned up in a `finally` block) to avoid dirtying `git status` or triggering `BD-CONFIG-001`.
   - Target Refs: `--base` uses the resolved effective base branch (`task.BaseBranch`), and `--head` targets `HEAD` (which includes Stage 5's WIP checkpoint).
   - Command Arguments:
     ```bash
     diffguard \
       --base <baseBranch> \
       --head HEAD \
       --config <scratchConfigPath> \
       --sarif <scratchSarifPath> \
       --markdown <scratchMarkdownPath> \
       --format console \
       --min-severity <MinimumRiskSeverity> \
       --no-prompt-injection \
       [--llm-provider <ollama|openai> --llm-model <modelId> --llm-endpoint <endpoint> --max-chunk-bytes <MaxJudgeChunkBytes> [--filter-deleted-lines] [--fail-open-on-llm-error]]
     ```
     *(If `options.EnableLlmJudge == false`, pass `--no-llm` instead).*
2. **Exit Code Semantics:**
   - **`0` (Success / Clean):** No findings meeting or exceeding `MinimumRiskSeverity`.
   - **`2` (Risks Detected):** One or more findings met or exceeded `MinimumRiskSeverity`. Findings are captured in the SARIF file.
   - **`1` (Error):** CLI error, invalid configuration, or Git execution failure. Must throw a domain `SecurityGuardrailExecutionException` to fail fast.
   - **`130` (Canceled):** Operation was aborted via cancellation token.

---

### 3.6 Shared SARIF 2.1.0 Ingestion (`DiffGuardSarifMapper`)

Use Step 12.7A's shared `Sarif210Parser` paired with a thin `DiffGuardSarifMapper`:

1. **Rule ID Prefix $\rightarrow$ `SecurityFindingCategory`:**
   - `NET-*` $\rightarrow$ `SecurityFindingCategory.HardcodedNetworkEndpoint`
   - `BD-*`, `LLM-*` $\rightarrow$ `SecurityFindingCategory.BackdoorPattern`
   - `PAY-BIN-*` $\rightarrow$ `SecurityFindingCategory.BinaryArtifact`
   - `PAY-*` $\rightarrow$ `SecurityFindingCategory.SuspiciousPayload`
   - `DEP-NEW-*` $\rightarrow$ `SecurityFindingCategory.UnverifiedDependency`
   - `DEP-DOWN-*` $\rightarrow$ `SecurityFindingCategory.DependencyDowngrade`
   - `SCOPE-*` $\rightarrow$ `SecurityFindingCategory.ExcessiveBlastRadius`
2. **Source & Severity Mapping (`SecurityFindingSeverity`):**
   - `Source`: `SecurityFindingSource.DiffGuardLlmJudge` for `LLM-*` rules; `SecurityFindingSource.DiffGuardStatic` otherwise.
   - `Severity`:
     - `error` $\rightarrow$ `SecurityFindingSeverity.High` (or `Critical` for critical rule IDs such as `NET-URL-002`, `PAY-UNI-001`, `PAY-BIN-002`)
     - `warning` $\rightarrow$ `SecurityFindingSeverity.Medium`
     - `note` $\rightarrow$ `SecurityFindingSeverity.Low`
3. **Disposition & Allowlist Target:**
   - `Disposition`: `SecurityFindingDisposition.HumanReviewRequired` when `Severity >= options.MinimumRiskSeverity`; `SecurityFindingDisposition.Advisory` when below threshold.
   - `AllowlistTarget`: extract the normalized domain (for `NET-URL-*`) or package pattern/name (for `DEP-NEW-*`) during SARIF mapping so Step 12.7C 1-click allowlist buttons require zero regex parsing in Blazor components.
4. **Telemetry & Report Assembly:**
   - Populate `SecurityScannerReport` (`Source = DiffGuardStatic` or `DiffGuardLlmJudge` / scanner name `"DiffGuard"`), including `ScannedFilesCount`, `AddedLinesCount`, `DeletedLinesCount`, `CodebaseImpactPercent`, `DurationMs`, `JudgeModelId`, `BlockingCount`, `AdvisoryCount`, `MarkdownSummary`, and `Status` (`Failed` when `BlockingCount > 0` to indicate human-review-required risks, `Warning` when advisory-only, `Passed` when clean, `Skipped` when `Enabled == false`).

---

### 3.7 Post-Review Guardrail Stage (`DeterministicSecurityGuardrailStage`)

1. **Stage Registration & Standard Workflow Definition:**
   - Add stage constants:
     - `DeterministicStageConstants.SecurityGuardrailSubStage = "security-guardrail";`
     - `StageImplementationTypes.DeterministicSecurityGuardrail = "deterministic-security-guardrail";`
   - Register in [`WorkflowStageRegistry`](../../src/NightCodeForge.Core/Workflow/WorkflowStageRegistry.cs) and handle `DeterministicStageConstants.SecurityGuardrailSubStage` in [`CompositeDeterministicStage.ResolveInitialCommand`](../../src/NightCodeForge.Core/Workflow/Stages/CompositeDeterministicStage.cs).
   - Update [`StandardStageIds.PostReviewVerification`](../../src/NightCodeForge.Core/Domain/StandardWorkflowDefinitions.cs#L115-L124) in `StandardWorkflowDefinitions.cs` so Stage 6 runs after DevSkim re-verification:
     `"ExtraParameters": {"Stages": "build,test-with-coverage,sast,security-guardrail"}`
2. **Execution Behavior:**
   - If `GuardrailOptions.Enabled == false`, skip gracefully, record `SkippedCommandSuffix`, store a `SecurityScanStatus.Skipped` `SecurityScannerReport` in `PipelineDataBagKeys.SecurityGuardrailReport`, and return `StageExecutionResult.Success()`.
   - Ensures `diffguard` is installed on the host/WSL2 via `ICompanionToolInstaller` (honoring `SecurityOptions.AirGappedMode`).
   - Generates scratch `.diffguard.json` configuration outside the worktree.
   - Resolves LLM judge endpoint and model (if enabled), applying WSL host gateway translation when running in WSL2.
   - Executes `diffguard` via `IDiffRiskScanner` (host/WSL2), streaming console output live to `IAgentActivityStreamer`.
   - Reads SARIF and Markdown report files into `SecurityScannerReport` via `Sarif210Parser` + `DiffGuardSarifMapper`.
   - Stores report in `context.DataBag.Set(PipelineDataBagKeys.SecurityGuardrailReport, report)` and attaches the serialized `SecurityScannerReport` JSON to the `StageTurnRole.ToolResult` turn's `MetadataJson` (matching Step 12.7A) for Step 12.7C Inspector rendering.
   - Stores Markdown summary in `PipelineDataBagKeys.StageOutput(StageId)` for inspection in the Task Execution Inspector.
   - Emits `AgentActivityKind.DeterministicGateResult` via `IAgentActivityStreamer` → `SignalRActivityBridgeService` → `IOrchestratorHubClient.ReceiveDeterministicGateResult` (`gateName = "security-guardrail"`).
   - **Always returns `StageExecutionResult.Success()`** (unless a tool/execution infrastructure failure throws `SecurityGuardrailExecutionException`) so the pipeline advances directly to the Review Room / merge gate without looping back to the coding agent.
3. **Startup Recovery:**
   - Update [`StartupRecoveryService`](../../src/NightCodeForge.Core/Services/StartupRecoveryService.cs) to clear stale `SecurityGuardrailReport` on recovery where appropriate.

---

### 3.8 Automatic Downgrade from `MergeMode.Automatic` to `MergeMode.ManualReview` (`TaskOrchestrator`)

In [`TaskOrchestrator.cs`](../../src/NightCodeForge.Core/Workflow/TaskOrchestrator.cs), in the pipeline completion handler immediately prior to auto-merge evaluation (**requiring zero new `TaskOrchestrator` constructor parameters**, as `TaskOrchestrator` is already at the 10-parameter maximum per [AGENTS.md](../../AGENTS.md)):

1. Inspect `pipelineContext.DataBag.Get<SecurityScannerReport>(PipelineDataBagKeys.SecurityGuardrailReport)` (or `TaskSecurityReportExtractor.Extract(task)`).
2. If `report is { BlockingCount: > 0 }`:
   - If `task.MergeMode == MergeMode.Automatic`:
     - Mutate `task.MergeMode = MergeMode.ManualReview`.
     - Update `AutoMergeDowngraded = true` on the stored `SecurityScannerReport` in `PipelineDataBagKeys.SecurityGuardrailReport`.
     - Log a warning and record an execution log entry:
       `"🛡️ Security guardrail detected {report.BlockingCount} risk(s) requiring human review. Downgraded MergeMode from Automatic to ManualReview."`
   - *(Note: `MergeMode.ManualReview` and `MergeMode.ExternalPullRequest` already stop at `Ready` for human review.)*
   - The task transitions to `TaskOverallStatus.Ready`, halting before merge and appearing in the unified **Review Room** (Step 12.7C) with all detected findings attached.

---

## 4. Definition of Done (DoD) Checklist

- [ ] Add `Pmad.AI.DiffGuard` to `CompanionToolInstaller.DefaultKnownTools` with single-tool `EnsureToolInstalledAsync("diffguard", ...)` support on host and WSL2 (respecting `SecurityOptions.AirGappedMode`).
- [ ] Add `SecurityGuardrailOptions` to `SecuritySettings` and implement allowlist/reset methods (`AddWellKnownDomainAsync`, `AddWellKnownPackageAsync`, `ResetToDefaultsAsync`) on `ISecuritySettingsService` (reusing Step 12.7A's `SecurityFinding` / `SecurityScannerReport` models).
- [ ] Add guardrail stage constants (`DeterministicStageConstants.SecurityGuardrailSubStage`, `StageImplementationTypes.DeterministicSecurityGuardrail`), reusing `PipelineDataBagKeys.SecurityGuardrailReport` defined in Step 12.7A.
- [ ] Implement `IDiffGuardConfigManager` in `NightCodeForge.Infrastructure` to serialize `SecurityGuardrailOptions` into a valid `.diffguard.json` scratch file outside the worktree (with `enablePromptInjectionRules: false`).
- [ ] Implement `IDiffGuardEndpointResolver` in `NightCodeForge.Infrastructure` / `NightCodeForge.Agents` resolving Ollama and OpenAI provider options, credentials, and WSL host IP gateway translation.
- [ ] Implement cross-model judge candidate resolution selecting from `PreferredJudgeModels` (`jetelain/Flint`, `jetelain/Gemma-4-26B-A4B`) and handling missing judge models with `LLM-JUDGE-UNAVAILABLE` (`Disposition = HumanReviewRequired`).
- [ ] Implement `DiffGuardCliRunner` / `IDiffRiskScanner` in `NightCodeForge.Infrastructure` / `NightCodeForge.Agents` running on host (Linux/macOS) or WSL2 (Windows via `wsl.exe` + `WslPathConverter`) with `$HOME/.dotnet/tools` `PATH` injection, invoking `diffguard` with `--base`, `--head HEAD`, `--config`, `--sarif`, `--markdown`, `--no-prompt-injection`, and LLM flags.
- [ ] Implement `DiffGuardSarifMapper` on top of Step 12.7A's `Sarif210Parser` mapping `diffguard` SARIF output to `SecurityFinding` and `SecurityScannerReport` (including `AllowlistTarget` extraction).
- [ ] Implement `DeterministicSecurityGuardrailStage` (`security-guardrail`), registering it in `WorkflowStageRegistry`, handling `SecurityGuardrailSubStage` in `CompositeDeterministicStage`, persisting `SecurityScannerReport` to `PipelineDataBagKeys.SecurityGuardrailReport` and `ToolResult.MetadataJson`, and updating Stage 6 (`PostReviewVerification`) in `StandardWorkflowDefinitions` to `build,test-with-coverage,sast,security-guardrail`.
- [ ] Update `TaskOrchestrator` (without adding constructor parameters) to automatically downgrade `task.MergeMode` from `Automatic` to `ManualReview` when `GuardrailReport.BlockingCount > 0` and transition to `Ready` without loopback.
- [ ] Update `StartupRecoveryService` for guardrail report cleanup and emit `AgentActivityKind.DeterministicGateResult` telemetry (`gateName = "security-guardrail"`).
- [ ] Write unit and integration tests in `NightCodeForge.Core.Tests` and `NightCodeForge.Agents.Tests` covering configuration generation, CLI argument assembly, `DiffGuardSarifMapper`, endpoint resolution (including WSL host IP translation), judge model resolution, Stage 6 execution order (`sast` then `security-guardrail`), `ToolResult.MetadataJson` persistence, and `TaskOrchestrator` auto-merge downgrade logic.
- [ ] Run fast tests during development (`dotnet test --filter "Category!=Acceptance&Category!=E2E"`) and the full test suite on completion per [AGENTS.md](../../AGENTS.md).
