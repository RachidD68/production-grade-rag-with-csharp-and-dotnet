using System.Collections.Immutable;
using System.Text.Json;
using SmartDocs.Core.Authorization;

namespace SmartDocs.Security.Authorization;

/// <summary>
/// Server-side, revocable entitlements kept in one JSON file. Editing the file IS the
/// revocation: the source reloads when the file changes (a
/// <see cref="FileSystemWatcher"/>) or every <see cref="DefaultReloadInterval"/>,
/// whichever comes first.
/// </summary>
/// <remarks>
/// <para>File shape:</para>
/// <code>
/// { "contoso": { "alice": { "clearance": "Restricted", "office": "Paris", "silo": "hr-policies",
///                           "groups": ["hr"], "disabled": false } } }
/// </code>
/// <para>
/// A file that cannot be parsed (a write caught half way) or that has the wrong shape (a
/// tenant that is not an object, a non-string group) keeps the last good snapshot until the
/// next reload; a deleted file denies everyone. The revocation SLA of a
/// composition on this source is the reload interval plus the guard's entitlement TTL.
/// </para>
/// </remarks>
public sealed class FileEntitlementSource : IEntitlementSource, IDisposable
{
    /// <summary>How stale a read can be when no change notification arrives.</summary>
    public static readonly TimeSpan DefaultReloadInterval = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly FileSystemWatcher? _watcher;
    private readonly Lock _reloadLock = new();
    private ImmutableDictionary<(string Tenant, string Subject), Entitlements> _snapshot;
    private DateTimeOffset _loadedAtUtc;
    private int _dirty;

    private FileEntitlementSource(string path, TimeProvider time)
    {
        _path = path;
        _time = time;
        _snapshot = Parse(File.ReadAllText(path));
        _loadedAtUtc = time.GetUtcNow();
        try
        {
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            _watcher.Changed += MarkDirty;
            _watcher.Created += MarkDirty;
            _watcher.Deleted += MarkDirty;
            _watcher.Renamed += MarkDirty;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // No change notifications on this file system: the reload interval still applies.
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    /// <summary>Open the entitlement file at <paramref name="path"/>; it must exist and parse.</summary>
    /// <param name="path">The <c>entitlements.json</c> path.</param>
    /// <param name="time">Clock for the reload interval; the system clock by default.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="JsonException">The file is not valid JSON, or its root is not an object.</exception>
    /// <exception cref="InvalidOperationException">A tenant or subject entry has the wrong shape.</exception>
    public static FileEntitlementSource Open(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Entitlement file not found.", full);
        }
        return new FileEntitlementSource(full, time ?? TimeProvider.System);
    }

    /// <inheritdoc />
    public ValueTask<Entitlements?> GetAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        ArgumentNullException.ThrowIfNull(subjectId);
        ReloadIfDue();
        return ValueTask.FromResult(Volatile.Read(ref _snapshot).GetValueOrDefault((tenantId, subjectId)));
    }

    /// <inheritdoc />
    public void Dispose() => _watcher?.Dispose();

    private void MarkDirty(object sender, FileSystemEventArgs e) => Interlocked.Exchange(ref _dirty, 1);

    private void ReloadIfDue()
    {
        var now = _time.GetUtcNow();
        if (Volatile.Read(ref _dirty) == 0 && now - _loadedAtUtc < DefaultReloadInterval)
        {
            return;
        }
        lock (_reloadLock)
        {
            if (Volatile.Read(ref _dirty) == 0 && now - _loadedAtUtc < DefaultReloadInterval)
            {
                return;
            }
            Interlocked.Exchange(ref _dirty, 0);
            _loadedAtUtc = now;
            try
            {
                var next = File.Exists(_path)
                    ? Parse(File.ReadAllText(_path))
                    : ImmutableDictionary<(string, string), Entitlements>.Empty;
                Volatile.Write(ref _snapshot, next);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A torn or locked write, or valid JSON of the wrong shape (a tenant that is not
                // an object, a non-string group): keep the last good snapshot and retry at the
                // next interval.
            }
        }
    }

    private static ImmutableDictionary<(string Tenant, string Subject), Entitlements> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The entitlement file must be an object of tenants.");
        }
        var builder = ImmutableDictionary.CreateBuilder<(string, string), Entitlements>();
        foreach (var tenant in document.RootElement.EnumerateObject())
        {
            foreach (var subject in tenant.Value.EnumerateObject())
            {
                builder[(tenant.Name, subject.Name)] = ParseSubject(subject.Value);
            }
        }
        return builder.ToImmutable();
    }

    private static Entitlements ParseSubject(JsonElement e)
    {
        string? Text(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        var groups = e.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.Array
            ? g.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!)
                .ToImmutableHashSet(StringComparer.Ordinal)
            : ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
        var disabled = e.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True;
        var clearance = Text("clearance");
        return new Entitlements(
            new SecurityContext(string.IsNullOrWhiteSpace(clearance) ? nameof(SecurityLevel.Public) : clearance, Text("office"), Text("silo")),
            groups,
            disabled);
    }
}
