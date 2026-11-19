using System.ClientModel.Primitives;
using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// In-process stand-in for the Azure AI Search index service: aliases with ETags
/// (so the If-Match compare-and-swap is observable), index create / delete calls,
/// and one <see cref="FakeSearchClient"/> per index. It derives from the SDK client
/// through its protected mocking constructor and overrides only the members the
/// SmartDocs adapters call.
/// </summary>
internal sealed class FakeSearchIndexClient : SearchIndexClient
{
    private int _etagCounter;

    public Dictionary<string, SearchAlias> Aliases { get; } = new(StringComparer.Ordinal);

    public List<SearchIndex> CreatedIndexes { get; } = [];

    public List<string> DeletedIndexes { get; } = [];

    public Dictionary<string, FakeSearchClient> SearchClients { get; } = new(StringComparer.Ordinal);

    public int AliasReads { get; private set; }

    /// <summary>Seed an alias as if another writer had created it.</summary>
    public SearchAlias SeedAlias(string name, string index)
    {
        var alias = WithETag(name, [index], NextETag());
        Aliases[name] = alias;
        return alias;
    }

    /// <summary>
    /// The service's naming rule for index and alias names (REST naming rules, Index
    /// row): 2 to 128 characters, lowercase letters, digits, dashes and underscores,
    /// starting and ending alphanumeric, no consecutive dashes or underscores. The fake
    /// answers 400 to a name that breaks it, as the service does.
    /// </summary>
    public static bool IsValidServiceName(string name) =>
        name.Length is >= 2 and <= 128
        && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]))
        && (char.IsAsciiLetterLower(name[^1]) || char.IsAsciiDigit(name[^1]))
        && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_')
        && !name.Contains("--", StringComparison.Ordinal)
        && !name.Contains("__", StringComparison.Ordinal);

    private static void RequireValidName(string name)
    {
        if (!IsValidServiceName(name))
        {
            throw new RequestFailedException(400, $"'{name}' is not a valid index or alias name.");
        }
    }

    public override Task<Response<SearchAlias>> GetAliasAsync(string aliasName, CancellationToken cancellationToken = default)
    {
        AliasReads++;
        return Aliases.TryGetValue(aliasName, out var alias)
            ? Task.FromResult(Response.FromValue(Copy(alias), new FakeResponse(200)))
            : throw new RequestFailedException(404, $"Alias '{aliasName}' not found.");
    }

    public override Task<Response<SearchAlias>> CreateAliasAsync(SearchAlias alias, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        RequireValidName(alias.Name);
        foreach (var index in alias.Indexes)
        {
            RequireValidName(index);
        }
        if (Aliases.ContainsKey(alias.Name))
        {
            throw new RequestFailedException(409, $"Alias '{alias.Name}' already exists.");
        }
        var stored = WithETag(alias.Name, alias.Indexes, NextETag());
        Aliases[alias.Name] = stored;
        return Task.FromResult(Response.FromValue(Copy(stored), new FakeResponse(201)));
    }

    public override Task<Response<SearchAlias>> CreateOrUpdateAliasAsync(
        SearchAlias alias, bool onlyIfUnchanged = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        RequireValidName(alias.Name);
        foreach (var index in alias.Indexes)
        {
            RequireValidName(index);
        }
        if (onlyIfUnchanged && (!Aliases.TryGetValue(alias.Name, out var current) || current.ETag != alias.ETag))
        {
            throw new RequestFailedException(412, "The precondition given in one or more of the request headers evaluated to false.");
        }
        var stored = WithETag(alias.Name, alias.Indexes, NextETag());
        Aliases[alias.Name] = stored;
        return Task.FromResult(Response.FromValue(Copy(stored), new FakeResponse(200)));
    }

    public override Task<Response<SearchIndex>> CreateOrUpdateIndexAsync(
        SearchIndex index, bool allowIndexDowntime = false, bool onlyIfUnchanged = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        RequireValidName(index.Name);
        CreatedIndexes.Add(index);
        return Task.FromResult(Response.FromValue(index, new FakeResponse(201)));
    }

    public override Task<Response> DeleteIndexAsync(string indexName, CancellationToken cancellationToken = default)
    {
        if (!CreatedIndexes.Exists(i => i.Name == indexName))
        {
            throw new RequestFailedException(404, $"Index '{indexName}' not found.");
        }
        DeletedIndexes.Add(indexName);
        CreatedIndexes.RemoveAll(i => i.Name == indexName);
        return Task.FromResult<Response>(new FakeResponse(204));
    }

    public override SearchClient GetSearchClient(string indexName)
    {
        if (!SearchClients.TryGetValue(indexName, out var client))
        {
            client = new FakeSearchClient();
            SearchClients[indexName] = client;
        }
        return client;
    }

    private string NextETag() => $"\"0x{++_etagCounter:X4}\"";

    private static SearchAlias Copy(SearchAlias alias) => WithETag(alias.Name, alias.Indexes, alias.ETag!.Value.ToString());

    /// <summary>
    /// <see cref="SearchAlias.ETag"/> has no public setter: only the service assigns it.
    /// The fake builds its aliases the way the SDK does, by reading the service's JSON.
    /// </summary>
    private static SearchAlias WithETag(string name, IEnumerable<string> indexes, string etag) =>
        ModelReaderWriter.Read<SearchAlias>(BinaryData.FromObjectAsJson(new Dictionary<string, object>
        {
            ["name"] = name,
            ["indexes"] = indexes.ToArray(),
            ["@odata.etag"] = etag,
        }))!;
}

/// <summary>Records the document keys a store deletes and the documents it uploads.</summary>
internal sealed class FakeSearchClient : SearchClient
{
    public List<string> DeletedKeys { get; } = [];

    public List<object> Uploaded { get; } = [];

    public List<(string? SearchText, SearchOptions Options)> Searches { get; } = [];

    /// <summary>Records the request, then throws: the tests assert on what was sent, not on results.</summary>
    public override Task<Response<SearchResults<T>>> SearchAsync<T>(
        string searchText, SearchOptions options = null!, CancellationToken cancellationToken = default)
    {
        Searches.Add((searchText, options));
        throw new SearchCapturedException();
    }

    /// <summary>Thrown by <see cref="SearchAsync{T}"/> once the request is captured.</summary>
    public sealed class SearchCapturedException : Exception
    {
        public SearchCapturedException()
            : base("search request captured")
        {
        }
    }

    public override Task<Response<IndexDocumentsResult>> DeleteDocumentsAsync(
        string keyName, IEnumerable<string> keyValues, IndexDocumentsOptions options = null!, CancellationToken cancellationToken = default)
    {
        DeletedKeys.AddRange(keyValues);
        return Task.FromResult(Response.FromValue(SearchModelFactory.IndexDocumentsResult([]), new FakeResponse(200)));
    }

    public override Task<Response<IndexDocumentsResult>> MergeOrUploadDocumentsAsync<T>(
        IEnumerable<T> documents, IndexDocumentsOptions options = null!, CancellationToken cancellationToken = default)
    {
        Uploaded.AddRange(documents.Cast<object>());
        return Task.FromResult(Response.FromValue(SearchModelFactory.IndexDocumentsResult([]), new FakeResponse(200)));
    }
}

/// <summary>A bodiless HTTP response with a status code.</summary>
internal sealed class FakeResponse(int status) : Response
{
    public override int Status { get; } = status;

    public override string ReasonPhrase => Status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public override Stream? ContentStream { get; set; }

    public override string ClientRequestId { get; set; } = "fake";

    public override void Dispose()
    {
    }

    protected override bool ContainsHeader(string name) => false;

    protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

    protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        return false;
    }

    protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
    {
        values = null;
        return false;
    }
}
