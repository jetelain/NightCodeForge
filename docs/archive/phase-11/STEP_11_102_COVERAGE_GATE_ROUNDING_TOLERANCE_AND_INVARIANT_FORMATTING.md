# 📊 Step 11.102: Coverage Gate Rounding-Noise Tolerance & Invariant Culture Formatting

> **Bug Fix & Resiliency Step (Sub-`0.01%` Rounding Tolerance, Negative-Zero Normalization & Invariant Percentage Formatting)**  
> *Parent Plan:* [Bug Fixes & Resiliency Roadmap](README.md)  
> *Target Release:* `v0.2` (Wave 8 — Multi-Repository Onboarding, Submodules & Sandbox Verification)  
> *Target Framework:* .NET 10 (C# 13) | *Status:* Planned (`v0.2`)  
> *Target Projects:* [`src/NightCodeForge.Core`](../../src/NightCodeForge.Core), [`tests/NightCodeForge.Core.Tests`](../../tests/NightCodeForge.Core.Tests)  
> *Aligns With:* [AGENTS.md](../../AGENTS.md), [docs/PLAN.md](../PLAN.md)

> This document is a **specification**: it states required behaviors and constraints, not implementations. Implementation choices (signatures, code structure) are left to the implementer, within the constraints of the documents.

---

## 1. Problem Statement & Motivation

During live `v0.2` validation on `ComicGenCLI`, Task `#322` (*Drop unused story connects front-matter key with soft deprecation*) triggered a spurious ~16-minute `implementation` loopback retry with the following deterministic gate failure:

```text
Deterministic gate 'Post-Implementation Gates' failed: Coverage regression detected: line coverage decreased from 85,47 % to 85,47 % (Delta: -0,00 %). Quality gate requires Delta >= 0.0%.
```

Inspection of [`DeterministicTestWithCoverageGate.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestWithCoverageGate.cs) (lines 135, 151–173) and [`QualityGateMetricsExtractor.cs`](../../src/NightCodeForge.Core/Workflow/QualityGateMetricsExtractor.cs) (lines 110–112) revealed three interacting defects:

1. **Zero-Tolerance Unrounded Floating-Point Comparison:** `currentLineRate < baselineLineRate` rejects sub-`0.01` percentage-point floating-point / aggregation jitter (e.g., `0.854701` → `0.854699`, delta `-0.0002%`) even when baseline and current round to the exact same `P2` percentage (`85.47%` vs `85.47%`).
2. **Gate vs. Display Precision Mismatch & Negative Zero (`-0.00%`):** Evaluating regressions at raw `double` precision while formatting at `P2` produces self-contradictory failure messages (`"decreased from 85.47% to 85.47% (Delta: -0.00%)"`). `QualityGateMetricsExtractor` can also surface `-0.0` for tiny negative deltas after `Math.Round(..., 2)`.
3. **Locale-Dependent `CurrentCulture` Formatting:** Unqualified `{baselineLineRate:P2}`, `{currentLineRate:P2}`, and `{delta:P2}` interpolations emit host-locale decimals and spacing (`85,47 %`, `-0,00 %` under `fr-FR`) inside English invariant diagnostic messages (`"Quality gate requires Delta >= 0.0%."`).

---

## 2. Required Behaviors & Constraints

### 2.1 Rounding-Noise Tolerance Aligned With Reported Precision
- **Affected Files:**
  [`DeterministicTestWithCoverageGate.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestWithCoverageGate.cs),
  [`QualityGateMetricsExtractor.cs`](../../src/NightCodeForge.Core/Workflow/QualityGateMetricsExtractor.cs)
- **Requirements:**
  1. **Named Tolerance Constant (No Magic Numbers) & Floating-Point Boundary Safety:** Define a named constant tolerance (e.g., `0.0001` line-rate = `0.01` percentage points, or precision-aligned 2-decimal percentage / basis-point comparison) so sub-`0.01%` drops that round to `0.00%` do **not** fail the quality gate or trigger loopbacks. Note that naive raw IEEE 754 `double` subtraction hits boundary error (e.g., `0.8548 - 0.8547 == 0.00009999999999998899 < 0.0001`), so compare at rounded percentage/basis-point precision (or equivalent `decimal` / rounded delta) so exact `0.01%` drops deterministically fail.
  2. **Preserve Genuine Regression Enforcement:** Genuine drops (`>= 0.01` percentage points, e.g., `0.8547` → `0.8545` or `0.85` → `0.80`) must still fail immediately and loop back to `targetStage`.
  3. **Non-Contradictory Failure Messages:** Whenever the gate **does** fail, the formatted failure message must never display identical `baseline` and `current` percentages or `Delta: -0.00%`. If a boundary case ever formats equal values at `P2`, increase displayed precision (e.g., `P4`) or align the threshold so the displayed regression is visibly negative.
  4. **Accurate Stored Delta & No `-0.0`:** Keep raw `CoverageDelta` stored in `PipelineDataBag` accurate, and normalize negative zero (`-0.0`) to `0.0` in rounded display metrics produced by `QualityGateMetricsExtractor.Extract`.

### 2.2 Invariant Culture Formatting
- **Affected Files:**
  [`DeterministicTestWithCoverageGate.cs`](../../src/NightCodeForge.Core/Workflow/Stages/DeterministicTestWithCoverageGate.cs)
- **Requirements:**
  1. **Format Percentages With `CultureInfo.InvariantCulture`:** All percentage values in gate failure, missing-coverage, and verification summary messages must use `CultureInfo.InvariantCulture` (e.g., `85.47%`, `-0.05%`, `0.00%` — never host-locale commas/spaces such as `85,47 %` or `-0,00 %`).
  2. **Preserve Existing Diagnostic Phrasing:** Retain canonical prefixes/phrases (`"Coverage regression detected"`, `"Coverage gate failure"`, `"Code coverage verified"`) so existing tests and log consumers continue matching cleanly.

### 2.3 Preserve Existing Anti-Cheating, Missing-Coverage & `AGENTS.md` Constraints
- Test-count decrease (`currentTests < baselineTests`) remains a hard failure (`Anti-cheating violation`).
- Missing current coverage when a baseline exists remains a hard failure; missing coverage with no baseline remains a non-blocking warning.
- Respect `AGENTS.md`: no optional constructor parameters, `<= 10` constructor parameters, constants for tolerances/formats, and no bare `catch { }` blocks.

---

## 3. Non-Goals / Out of Scope

- Changing Coverlet/Cobertura XML parsing (`CoverletCoverageParser`).
- Relaxing the non-regression policy for genuine coverage drops (`>= 0.01` percentage points).
- Adding per-workspace configurable coverage-drop allowances.

---

## 4. Verification Expectations

- Unit tests in [`DifferentialGateTests.cs`](../../tests/NightCodeForge.Core.Tests/DifferentialGateTests.cs) and [`QualityGateMetricsExtractorTests.cs`](../../tests/NightCodeForge.Core.Tests/Workflow/QualityGateMetricsExtractorTests.cs) verifying:
  - Tiny negative noise (`0.854701` → `0.854699`, `-0.0002%`) **passes** the gate with no loopback and no `-0.00%` display artifact.
  - Boundary behavior around `0.01%` (`0.0001`) drop fails cleanly with a strictly negative formatted delta and distinct displayed baseline/current values.
  - Formatting under a non-invariant `CurrentCulture` (e.g., `fr-FR`, restored in `finally`) emits invariant dot-decimal percentages (`85.47%`, not `85,47 %`) for regression failure, missing-coverage failure, and success summary messages.
  - Negative zero (`-0.0`) is normalized to `0.0` in `QualityGateMetricsExtractor.Extract`.
  - Existing regression (`0.85` → `0.80`), anti-cheating, and missing-coverage tests remain green.
- `dotnet test --filter "Category!=Acceptance&Category!=E2E"` passes with zero failures.
