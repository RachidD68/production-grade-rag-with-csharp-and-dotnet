# Appendix D reference: the embedding landscape, November 2026

Moved out of Appendix D (Embedding Experiment Protocol) of the second edition. The
appendix keeps the protocol; this page keeps the dated snapshot used to build a
shortlist, so it can be updated without a new printing. Every quality claim behind
these models is vendor-reported; the table makes none. Re-check each row against the
provider's model page (current version, deprecation notice, license) and write the
date you checked into the experiment record.

| Model family | Dated | What it means for your experiment |
|---|---|---|
| text-embedding-3-small / -large (OpenAI, Azure OpenAI) | 2024 | 1536 and 3072 dimensions, shortenable through the dimensions parameter (OpenAI's own example goes down to 256). The Azure default for SmartDocs. Microsoft's Foundry model retirement schedule (page dated 2026-11-18, checked 2026-11-25) lists text-embedding-3-small and -large for retirement on 2028-02-09: budget the re-embed now. |
| Voyage 4 family (Voyage AI) | 2026-01-15 | Three sizes (voyage-4-large, voyage-4, voyage-4-lite) sharing one embedding space, 1024 dimensions by default with 256 to 2048 available, and int8 and binary outputs. Index with the large model, query with a smaller one. Vectors from voyage-3 and earlier live in a different space. |
| Cohere Embed v4 (Cohere) | 2025 | Embed v4 is 1536 dimensions by default, multilingual and multimodal. The Foundry schedule retires embed-v-4-0 on 2027-06-01 and names Embed v5 as its replacement. Confirm Embed v5's specifications in Cohere's own documentation before you plan on them. |
| Gemini Embedding 2 (Google) | GA 2026-04-22 | Natively multimodal, truncatable from 3072 down to 128 dimensions. A candidate when images and text must share one space. |
| jina-embeddings-v5-text (Elastic / Jina AI) | 2026-02-23 | Small text models (0.2B and 0.6B parameters) with truncatable output. Worth a run when you need a local model that fits modest hardware; read the license terms first. |
| Qwen3-Embedding (Alibaba) | 2025-06 | Open weights under Apache-2.0, in 0.6B, 4B and 8B sizes. The 8B model sits near the top of public multilingual rankings; the small one runs on a laptop through Ollama. |
| EmbeddingGemma (Google) | 2025-09 | A 308M-parameter open-weights model built for on-device use, under Google's Gemma terms. |
| BGE-M3 (BAAI) | 2024 | 1024 dimensions, an 8,192-token window and broad multilingual coverage. The usual open-weights multilingual baseline. |
| Llama-Embed-Nemotron-8B (NVIDIA) | 2025 | 4096 dimensions and strong public scores, but research and non-commercial terms: benchmark against it, do not ship it. |
| nomic-embed-text, mxbai-embed-large (Ollama) | 2024 | 768 and 1024 dimensions. The benchmark sample's local models, kept because they run anywhere and make the protocol reproducible offline. |

## Sources

Sources, as consulted in November 2026: the Voyage AI announcement of the Voyage 4 family (2026-01-15); Google's general-availability post for Gemini Embedding 2 (2026-04-22); Elastic's announcement of jina-embeddings-v5 (2026-02-23); the Qwen3 Embedding report (arXiv 2506.05176, June 2025); the EmbeddingGemma report (arXiv 2509.20354, September 2025); and Microsoft's Foundry model retirement schedule (page dated 2026-11-18, checked 2026-11-25; it lists Cohere-Embed-V5-Fast and -Pro in Preview as embed-v-4-0's replacements). The Voyage 4 compatibility statement and the Llama-Embed-Nemotron-8B non-commercial terms were re-checked against docs.voyageai.com and NVIDIA's Hugging Face model card on 2026-11-25. Beyond its role as the named replacement, the table prints nothing about Cohere Embed v5, because Cohere's own documentation was the only source this page would accept for it.
