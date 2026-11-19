// Authorization boundaries (Chapter 13).
//
// Two tenants, contoso and fabrikam, both own a document "doc-1". Contoso also owns a
// finance-only budget and a confidential plan. Each request begins an ambient
// RetrievalContext from a claims principal (ClaimsRetrievalScopeFactory), and every
// trust crossing asks the one DisclosureGuard:
//
//   VectorSearch      AuthorizedVectorStore: pre-filter, exit check, over-fetch
//   RetrievalCache    RetrievalCache: a hit is reauthorized before it is served
//   ExternalReranker  AuthorizingReranker: nothing denied leaves the process
//   Citation          CitationReauthorizer: a replayed answer is checked again
//
// A revoked group is still served inside the entitlement cache TTL (30 s, the
// revocation SLA) and denied after it. Every guard call is printed.
//
// Run:
//   dotnet run --project samples/AuthorizationBoundaries

using RagInDotNet.Samples.AuthorizationBoundaries;

if (args.Length > 0)
{
    Console.Error.WriteLine("usage: AuthorizationBoundaries");
    return 2;
}

var report = await BoundariesDemo.RunAsync().ConfigureAwait(false);
foreach (var line in report.Lines)
{
    Console.WriteLine(line);
}
return 0;
