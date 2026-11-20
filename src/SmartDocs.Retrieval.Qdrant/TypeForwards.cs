using System.Runtime.CompilerServices;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

// Surface the Qdrant adapter through this Qdrant-scoped package while the type
// physically lives in the SmartDocs.Retrieval umbrella assembly (it depends on
// the umbrella's QdrantFilterCompiler, and the umbrella's DI extension depends
// on QdrantVectorStore — a physical move would form a reference cycle). The
// forward gives consumers of SmartDocs.Retrieval.Qdrant a real, resolvable
// QdrantVectorStore type and a genuine dependency edge onto the umbrella.
[assembly: TypeForwardedTo(typeof(QdrantVectorStore))]

// The named dense + sparse layout of a hybrid collection, taken by the store and
// the generation provisioner.
[assembly: TypeForwardedTo(typeof(QdrantHybridVectors))]

// Index generations over Qdrant (alias pointer, per-generation collections and
// their DI helper) live in the umbrella for the same reason.
[assembly: TypeForwardedTo(typeof(QdrantAliasGenerationPointer))]
[assembly: TypeForwardedTo(typeof(QdrantGenerationIndexProvisioner))]
[assembly: TypeForwardedTo(typeof(QdrantGenerationRegistration))]
