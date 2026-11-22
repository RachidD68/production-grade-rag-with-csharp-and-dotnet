# Chapter 2 reference: the package map

Chapter 2 (*The .NET Toolkit and Reproducible Environments*) introduces the
dependency cohort. This page holds the package map the chapter used to print:
each package's pin, what it is for, and the chapter that first uses it.

The versions below are the pins of the 1.28.0 freeze
([ADR-0019](../decisions/0019-maf-1.28-mcp-2.4.md)). The source of truth is
always [`Directory.Packages.props`](../../Directory.Packages.props); if this
table and that file disagree, the file wins.

You don't need every package on day one.

| Package | Pinned | Purpose / first chapter used |
|---|---|---|
| Microsoft.Extensions.AI | 10.11.1 | `IChatClient` / `IEmbeddingGenerator`. First used: Chapter 1. |
| Microsoft.Extensions.AI.OpenAI | 10.11.1 | `AsIChatClient()` / `AsIEmbeddingGenerator()` over the OpenAI SDK. First used: Chapter 2. |
| OpenAI | 2.14.0 | The OpenAI .NET SDK, paired with the adapter above. First used: Chapter 2. |
| OllamaSharp | 5.5.2 | `OllamaApiClient` for local chat and embeddings. First used: Chapter 2. |
| Azure.Identity | 1.21.0 | `DefaultAzureCredential` and managed identity for keyless Azure access. First used: Chapter 26. |
| Microsoft.ML.Tokenizers | 2.0.1 | `TiktokenTokenizer` behind `TokenCounter`. First used: Chapter 2 (heavily from Chapter 12). |
| Microsoft.Extensions.Http.Resilience | 10.11.1 | `AddStandardResilienceHandler()`. First used: Chapter 2 (tuned in Chapter 24). |
| Microsoft.Extensions.VectorData.Abstractions | 10.11.1 | Microsoft's vector-store contract, present transitively. First seen: Chapter 8. |
| CommunityToolkit.VectorData.InMemory | 1.0.1 | In-memory `VectorStore` for MAF's memory providers. First used: Chapter 22. |
| Qdrant.Client | 1.20.0 | Qdrant vector database client. First used: Chapter 8. |
| Neo4j.Driver | 6.5.1 | Graph database driver. First used: Chapter 16. |
| Microsoft.Agents.AI | 1.28.0 | `ChatClientAgent`, sessions, tool approval. First used: Chapter 2 (heavily from Chapter 22). |
| Microsoft.Agents.AI.Workflows | 1.28.0 | Multi-agent orchestration and workflows. First used: Chapter 22. |
| ModelContextProtocol | 2.4.0 | MCP server and client. First used: Chapter 21. |

You won't touch `ChatClientAgent` in earnest until Chapter 22. Plain retrieval
and generation, the spine of the book, needs only `IChatClient` and
`IEmbeddingGenerator`. Add the agent and workflow packages when the chapters
that use them arrive.

## MAF packages this repository deliberately does not pin

No project uses them. Know their status before you adopt one (status as read at
the 1.28.0 freeze):

- `Microsoft.Agents.AI.AzureAI` is deprecated. It never reached a stable
  release; don't start new code on it.
- `Microsoft.Agents.AI.Foundry`, `.Foundry.Hosting`,
  `.Hosting.AGUI.AspNetCore` and `.DevUI` are previews; `.Hosting.OpenAI` is
  alpha.
- Foundry hosting code (`builder.AddFoundryResponses(...)` with
  `MapFoundryResponses()`) makes an app speak the hosted-agent protocol; it does
  not deploy anything.
