# Chapter 26 reference: security frameworks, approval guarantees and keyless wiring

Companion to *Security Testing and Incident Response* (Chapter 26 of the second
edition). The chapter keeps the four defense layers, the red-team suite, the
boundary tests and the incident playbook; this page keeps the framework mapping,
the release-by-release approval detail and the configuration notes that moved
out of it.

## The four layers against the reference frameworks

The chapter's four layers (input, embedding, retrieval, output) are its own
decomposition by pipeline stage. Use this mapping as a coverage check against the
OWASP Top 10 for LLM Applications (2025), the OWASP AI Security Verification
Standard (AISVS) and the OWASP Top 10 for Agentic Applications (December 2025):

- **Input:** the AISVS Input Validation and Adversarial Robustness chapters;
  OWASP LLM01 (Prompt Injection), LLM07 (System-Prompt Leakage); agentic ASI01
  (Agent Goal Hijack).
- **Embedding:** the AISVS Memory, Embeddings and Vector Database Security
  chapter; OWASP LLM04 (Data and Model Poisoning), LLM08 (Vector and Embedding
  Weaknesses); agentic ASI06 (Memory and Context Poisoning).
- **Retrieval:** the AISVS Access Control and Identity chapter; OWASP LLM02
  (Sensitive-Information Disclosure); agentic ASI03 (Identity and Privilege
  Abuse).
- **Output:** the AISVS Model Behavior and Output Control chapter and its
  Monitoring and Logging chapter; OWASP LLM02 and LLM05 (Improper Output
  Handling).

The agentic-action, infrastructure and supply-chain sections of the chapter add
the remaining AISVS chapters plus agentic ASI02 (tool misuse) and ASI04 (supply
chain).

## What MAF guarantees about approvals, release by release

Several MAF releases between 1.22 and 1.26 closed ways to turn one approval into
more than one execution ([ADR-0018](../decisions/0018-maf-1.27.md), "What MAF
1.21 – 1.27 changes for this codebase"). The tests in
`tests/SmartDocs.UnitTests/Agents/ApprovalPermissionTests.cs` assert them on
observable output only:

- **Approval binding (since MAF 1.22):** an approval response is bound to the call
  it answers. The same approval sent twice in one message runs the tool once;
  replayed in a later message it runs nothing. MAF 1.23 closed a path through
  which an invoke-function tool could bypass approval altogether.
- **Unanswered approvals are rejected (since MAF 1.25):** when a new user message
  arrives while an approval is pending, the framework answers the pending call
  itself with a rejection `FunctionResultContent`. The tool never runs.
- **Duplicate approval ids are rejected (since MAF 1.26):** the request ids come
  from the call ids (an observed one reads `ficc_call-3`), and a second response
  under the same id is refused.
- **Standing approvals stay in one session:** an "always approve" answer lives in
  that session's state only, and within it is evaluated before the policy's
  rules. So `UseToolPermissions` records each request the agent issues, keeps a
  standing rule only for an answer to an issued request for a `Write` tool, and
  downgrades any other "always approve" to a one-time approval. Once an answer is
  judged, the session forgets that request, so replaying the same "always
  approve" downgrades too. Never offer "always approve" for a `Destructive` tool.

### The auto-approval ceiling

A `ToolApprovalAgent` stops auto-approving after
`ToolApprovalAgentOptions.MaxAutoApprovalIterations` rounds in one run and
surfaces the next request to a person, which guards against a looping agent
burning through a permissive rule set. The default is
`ToolApprovalAgent.DefaultMaxAutoApprovalIterations`, read at runtime as 40 on
MAF 1.20.0 and 1.27.0 (ADR-0018, "Corrections to ADR-0016").
`ToolPermissionPolicy.CreateApprovalOptions` keeps the default
(`src/SmartDocs.Agents/Approvals/ToolPermissionPolicy.cs`). An agent that
legitimately fans out dozens of auto-approved writes in one turn will hit it, so
raise the cap deliberately for that agent.

## Keyless wiring notes (`samples/SecureAzureRag`)

- The sample reaches Azure OpenAI through the plain OpenAI SDK on the resource's
  `/openai/v1/` endpoint with a `BearerTokenPolicy` for the
  `https://ai.azure.com/.default` scope; MAF 1.21.0 removed `Azure.AI.OpenAI`
  from its dependency graph (ADR-0018).
- The `OPENAI001` pragma around that constructor is needed because the OpenAI
  SDK pinned in `Directory.Packages.props` still marks this documented keyless
  constructor experimental.
- Prompt Shields gets the same credential as a bearer token for the
  `https://cognitiveservices.azure.com/.default` scope on the
  `PromptShieldDetector`'s `HttpClient`. The detector itself never references
  `Azure.Identity`: the `HttpClient` you hand it already carries the endpoint and
  auth header.
- Without the endpoint variables the sample prints its secure-configuration
  checklist and exits 0.
- The reference composition offers the same choice: set
  `SmartDocs:Llm:UseEntraId` to `true` and register an
  `AuthenticationTokenProvider` (`DefaultAzureCredential` is one) in DI, and
  `AddSmartDocsCore` builds the client with a `BearerTokenPolicy` instead of an
  `ApiKeyCredential` (`src/SmartDocs.Core/Configuration/LlmClientOptions.cs`,
  `src/SmartDocs.Core/DependencyInjection/ServiceCollectionExtensions.cs`).

## Agent identity in the directory: Entra Agent ID and Agent 365

Microsoft Entra Agent ID (GA since April 2026, with Agent 365 as its control
plane since May 2026) gives the agent itself a first-class identity, with
on-behalf-of (OBO) flows so it acts with the caller's authority and is audited
under its own identity. Check status per feature before you design around it;
Conditional Access for agents acting with their own access was still in preview
as of November 2026. None of this replaces the `RetrievalContext`: the directory
tells you who the agent is, and SmartDocs still decides per row what it may see.
These are product-status statements as of November 2026, not something this
repository tests.

## Vendor and advisory facts the chapter cites (checked 2026-11-25)

- **Prompt Shields** (Azure AI Content Safety) detects *user prompt attacks* and
  *document attacks*. The standalone API (`text:shieldPrompt`) analyzes one
  `userPrompt` and up to five `documents` and returns `attackDetected` per item.
  Microsoft's page states that Prompt Shields does not judge groundedness;
  groundedness is a separate concern (the chapter routes it to the faithfulness
  assessment). Scanning tool responses for agents, and **Spotlighting** (a
  Foundry-side base-64 re-encoding of documents for Chat Completions models),
  were both marked preview. Source:
  https://learn.microsoft.com/en-us/azure/ai-services/content-safety/concepts/jailbreak-detection
  (page dated 2026-08-28, updated 2026-11-24).
- **GHSA-x863-g495-4cjc**, ModelContextProtocol C# SDK, published 2026-11-03:
  "Missing user ID claims collapse authenticated principals and allow MCP session
  hijacking". Affected `>= 0.1.0-preview.9, < 1.4.2` and
  `>= 2.0.0-preview.1, < 2.3.1`; patched in 1.4.2 and 2.3.1. The repository pin
  in `Directory.Packages.props` (2.4.0 on 2026-11-25) includes the fix. Source:
  the advisory in `modelcontextprotocol/csharp-sdk` (GitHub security advisories).
- **OWASP Top 10 for Agentic Applications** was first published on 2025-12-09
  (https://genai.owasp.org/resource/owasp-top-10-for-agentic-applications-for-2026/).
  The chapter cites ASI01 (Agent Goal Hijack), ASI02 (Tool Misuse and
  Exploitation), ASI04 (supply chain) and ASI06 (memory and context poisoning).

## Details that moved out of the chapter (2026-11-25)

- **Red-team case 8b** asserts that the sixth request inside the
  `RateLimiter`'s sliding window is refused.
- **Retrieval-layer internals** (the `TenantGuard` ownership loop over one
  batched `GetOwnersAsync` call, `RequireOwnershipIndex`, and
  `DisclosureGuard.Classify`'s fixed order of denial reasons, with an unknown
  confidentiality string mapping to the most restrictive level) are the
  canonical material of Chapter 13; see `ch13-authorization-reference.md`.
- **History:** in the first edition the `TenantGuard` was a tested class that no
  request path invoked. The second edition composes it through
  `AuthorizedVectorStore`, `AuthorizingRetriever` and `AuthorizingReranker` in
  the API, the MCP HTTP host and the stdio host.
- **Approval hardening** landed across MAF 1.22 to 1.26 (see the release-by-release
  section above).
