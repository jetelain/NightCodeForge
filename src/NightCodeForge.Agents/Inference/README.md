# NightCodeForge.Agents.Inference

> **Assembly:** `NightCodeForge.Agents` | **Layer:** Agents / Model Inference  
> **Role:** Provides LLM chat client integrations, streaming adapters, reasoning token extraction, and capability resolvers.

---

## 1. Core Responsibility

`NightCodeForge.Agents.Inference` encapsulates communication with local and OpenAI-compatible language model runtimes. It implements `Microsoft.Extensions.AI.IChatClient` adapters, wraps clients with pipeline middleware (such as `ThinkingAndActivityTracingChatClient` for capturing structured `TextReasoningContent` traces and `LenientToolCallChatClient` for forgiving syntax errors), and resolves model capabilities based on model families.

## 2. Key Types & Contracts

| Type | Kind | Description |
| :--- | :--- | :--- |
| `ILlmChatClientFactory` | Interface | Factory contract for generating configured `IChatClient` instances for target models. |
| `OllamaChatClientFactory` | Class | Factory instantiating `OllamaApiClient` instances configured with normalized endpoint URIs and retry handlers. |
| `OpenAiReasoningNormalizationChatClient` | Class | `Pmad.AI.OpenAI` middleware wired exclusively for `OpenAiCompatibleChatClientFactory` to normalize provider `delta.reasoning`/`message.reasoning`/`reasoning_content` patches into `TextReasoningContent` without interpreting inline thinking tags. |
| `ThinkingAndActivityTracingChatClient` | Class | Middleware capturing thinking traces and emitting agent activity events. |
| `LenientToolCallChatClient` | Class | Middleware detecting and repairing unstructured tool calls emitted in standard message content. |
| `ModelCapabilityResolver` | Class | Detects model features (native tool calling, context window sizes, optimal temperature). |
| `LlmProviderOptions` | Class | Strongly-typed configuration options for endpoints, timeouts, and fallback policies. |

## 3. Dependencies & Interaction Graph

- **Inbound (Who uses this):** `CrucibleAgentHarness`, `IdeationConversationCoordinator`, `TriageService`.
- **Outbound (What this relies on):** `Microsoft.Extensions.AI`, `NightCodeForge.Core.Interfaces.ILlmGatewayService`.

## 4. Invariants & Architectural Rules

- **Rule 1 (Streaming Integrity):** All chat calls must stream incremental chunks to avoid blocking threads on long generational responses.
- **Rule 2 (Reasoning Trace Separation):** Structured reasoning content (`TextReasoningContent` parsed by the provider or OpenAI patch extractor) must be published separately from final conversational output; literal `<think>` tags in assistant text are preserved verbatim.
- **Rule 3 (Fail Fast on Missing Endpoint):** If the inference endpoint is unreachable, fail fast rather than hanging indefinitely.

## 5. Usage Example

```csharp
// Creating a chat client configured with telemetry and reasoning tracing
var chatClient = chatClientFactory.CreateClient("Qwen4-35B-A3B:latest");
await foreach (var update in chatClient.CompleteStreamingAsync(chatMessages, options, cancellationToken))
{
    Console.Write(update.Text);
}
```
