# Chapter 7 reference: locator storage and late-interaction notes

Companion to *Multimodal Evidence from Documents* (second edition, Chapter 7).
The chapter teaches describe-then-embed, the page-and-region locator and the
missing- and contradictory-modality tests. This page holds the storage-level
code and the late-interaction notes it points to.

## How the Qdrant adapter stores an EvidenceLocator

When a parser fills a chunk's `Locator`, the vector store keeps it in the row's
payload. The Qdrant adapter writes it as a nested struct:

```csharp
// from src/SmartDocs.Retrieval/VectorStores/QdrantVectorStore.cs
private static Value LocatorValue(EvidenceLocator locator)
{
    var fields = new Struct();
    fields.Fields["start_offset"] = locator.StartCharOffset;
    fields.Fields["end_offset"] = locator.EndCharOffset;
    if (locator.PageNumber is { } page)
    {
        fields.Fields["page_number"] = page;
    }
    if (locator.Region is { } region)
    {
        var box = new Struct();
        box.Fields["x"] = region.X;
        // ... y, width, height the same way
        fields.Fields["region"] = new Value { StructValue = box };
    }
    // ... section_path is written the same way
    return new Value { StructValue = fields };
}
```

The read path rebuilds the same `EvidenceLocator`. The Azure AI Search adapter
stores the locator as flat retrievable fields (`page_number`, `region_x`,
`region_y`, `region_width`, `region_height`, plus the offsets and section path).
Both round trips are pinned by unit tests:
`tests/SmartDocs.UnitTests/VectorStores/QdrantVectorStoreStampTests.cs` and
`tests/SmartDocs.UnitTests/VectorStores/AzureAiSearchStampTests.cs`.

## Late interaction from C#: what exists

SmartDocs ships no end-to-end C# ColPali path. If you prototype one:

- Qdrant stores multivectors natively with a MaxSim comparator, and
  `Qdrant.Client` exposes `MultivectorConfig`. The usual recipe disables HNSW
  on the multivector field (`m = 0`) and uses it only to rescore candidates
  found through a cheaper single vector. Check Qdrant's per-point multivector
  limits against your model.
- ONNX exports run on `Microsoft.ML.OnnxRuntime`. Two published exports at the
  time of writing: `Qdrant/colmodernvbert` (MIT, about 1 GB) and
  `Qdrant/colpali-v1.3-fp16` (Gemma licence, about 5.9 GB). ColQwen needs a
  Python sidecar or a hosted endpoint.
- Prototype and measure before you commit: a ColPali page is on the order of a
  thousand 128-dimension vectors.

## Vision token arithmetic

By OpenAI's published tile formula, GPT-4o counts a 1024×1024 image at high
detail as 765 input tokens: the short side is scaled to 768 px, and the image
costs 85 tokens plus 170 per 512-px tile. A portrait PDF page lands near 765
tokens whatever its DPI, and a landscape slide near 1,105. Successor models
also count tiles, but re-measure for the model you deploy. Five full-page images
per query add roughly 3,800 to 5,500 input tokens.
