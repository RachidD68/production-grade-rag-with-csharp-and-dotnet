# Chapter 2 reference: the solution layout, project by project

*Moved out of the book on 2026-11-25. The source of truth is the `src/` folder
and `RAG-in-DotNet.slnx`; if this list and the solution disagree, the solution
wins.*

Chapter 2 (*The .NET Toolkit and Reproducible Environments*) prints the top
level of the repository. This page keeps the full tree it used to print: 19
source projects plus tests, tools, deployment files and one sample per topic.

```
RAG-in-DotNet/
  global.json                SDK selection and roll-forward policy
  Directory.Build.props      net10.0, LangVersion 14, warnings as errors
  Directory.Packages.props   every package version, set once
  src/
    SmartDocs.Core/          domain models, ports, AddSmartDocsCore, offline clients
    SmartDocs.Ingestion/     parsing, chunking, embeddings, publication
    SmartDocs.Retrieval/     dense/sparse/hybrid retrievers, vector stores, graph
      + .Qdrant .Postgres .AzureSearch      backend adapters
    SmartDocs.Reranking/     LLM and cross-encoder rerankers
      + .Cohere .Onnx                       reranker adapters
    SmartDocs.Routing/       metadata filters, routers, query rewriting
    SmartDocs.Generation/    RagPipeline, prompt templates, citations
    SmartDocs.Agents/        SmartDocsAgent and the multi-agent workflow
    SmartDocs.Mcp/           MCP server tools
    SmartDocs.Security/      authorization guard, sanitizer, content filters
    SmartDocs.Evaluation/    retrieval and generation evaluators, eval records
    SmartDocs.Operations/    index generations, dedup, erasure
    SmartDocs.Performance/   caching and resilience wiring
    SmartDocs.Api/           ASP.NET Core 10 Minimal API, SSE, compositions
    SmartDocs.Dashboard/     Blazor Server client for the streaming Ask endpoint
  tests/                     unit, security, integration, eval, failure labs
  samples/                   one runnable project per topic
  tools/                     eval-runner, reindex, smoke and load tests, dataset
  docs/                      local-setup.md, ADRs, runbooks, sample-map.json
```

The dependency graph is acyclic: `SmartDocs.Core` depends on nothing else in the
solution, the pipeline libraries depend on Core, and the hosts (`SmartDocs.Api`,
`SmartDocs.Dashboard`, the tools) depend on the libraries.
