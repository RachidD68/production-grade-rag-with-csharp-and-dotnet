# Appendix E reference: Python-to-.NET Rosetta notes

Moved out of Appendix E (Python to .NET Rosetta) of the second edition. The
appendix keeps the mapping and the one-line answer per Python tool; this page
keeps the package history that matters only if you meet the older names.

## Microsoft.Agents.AI.Mem0 is not the GA path

The Microsoft Agent Framework once published a Mem0 provider,
`Microsoft.Agents.AI.Mem0`. It was released a single time, as a preview in
October 2025, and predates the GA `AIContextProvider` contract, so later MAF
fixes (session-state scope validation among them) are not in that binary. The
companion repository no longer wires it.

- If you want Mem0, write a small `AIContextProvider` over Mem0's HTTP API and
  register it in `ChatClientAgentOptions.AIContextProviders`, the slot
  `SmartDocsMemoryProvider` uses (the agents chapter, *Bounded Agents, Workflows,
  and Memory*, Chapter 22 in the second edition).
- If you want a first-party provider, MAF's `ChatHistoryMemoryProvider` works over
  a `Microsoft.Extensions.VectorData` store, not over the SmartDocs `IVectorStore`
  port.
