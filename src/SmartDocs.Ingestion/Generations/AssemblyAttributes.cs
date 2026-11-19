using System.Runtime.CompilerServices;

// The unit tests reach the journal's write-through seam (a stream that fails part-way
// through an append) and nothing else; every other test goes through the public API.
[assembly: InternalsVisibleTo("SmartDocs.UnitTests")]
