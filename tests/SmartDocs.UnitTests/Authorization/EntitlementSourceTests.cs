using System.Security.Claims;
using SmartDocs.Core.Authorization;
using SmartDocs.Security.Authorization;

namespace SmartDocs.UnitTests.Authorization;

/// <summary><see cref="ClaimsEntitlementSource"/> (token-only) and <see cref="FileEntitlementSource"/> (server-side, revocable).</summary>
public sealed class EntitlementSourceTests
{
    [Fact]
    public async Task Claims_source_reads_clearance_scope_and_groups_from_the_current_principal()
    {
        var principal = Principal(("tid", "tenant-a"), ("sub", "alice"), ("clearance", "Restricted"),
            ("office", "Paris"), ("groups", "hr"), ("groups", "finance"));
        var source = new ClaimsEntitlementSource(() => principal);

        var e = await source.GetAsync("tenant-a", "alice");

        Assert.NotNull(e);
        Assert.Equal(new SecurityContext("Restricted", "Paris"), e.Security);
        Assert.Equal(["finance", "hr"], e.Groups.Order(StringComparer.Ordinal));
        Assert.False(e.Disabled);
    }

    [Fact]
    public async Task Claims_source_never_answers_for_another_subject_or_tenant()
    {
        var principal = Principal(("tid", "tenant-a"), (ClaimTypes.NameIdentifier, "alice"), ("clearance", "Internal"));
        var source = new ClaimsEntitlementSource(() => principal);

        Assert.NotNull(await source.GetAsync("tenant-a", "alice"));
        Assert.Null(await source.GetAsync("tenant-a", "bob"));
        Assert.Null(await source.GetAsync("tenant-b", "alice"));
        Assert.Null(await new ClaimsEntitlementSource(() => null).GetAsync("tenant-a", "alice"));
        Assert.Null(await new ClaimsEntitlementSource(() => new ClaimsPrincipal(new ClaimsIdentity())).GetAsync("tenant-a", "alice"));
    }

    [Fact]
    public async Task Claims_source_without_a_clearance_claim_grants_the_lowest_level()
    {
        var source = new ClaimsEntitlementSource(() => Principal(("tid", "tenant-a"), ("sub", "alice")));

        var e = await source.GetAsync("tenant-a", "alice");

        Assert.Equal("Public", e!.Security.ClearanceLevel);
        Assert.Empty(e.Groups);
    }

    [Fact]
    public async Task File_source_reads_subjects_and_denies_unknown_ones()
    {
        var dir = Directory.CreateTempSubdirectory("smartdocs-entitlements-");
        try
        {
            var path = Path.Combine(dir.FullName, "entitlements.json");
            await File.WriteAllTextAsync(path, """
                {
                  "tenant-a": {
                    "alice": { "clearance": "Restricted", "office": "Paris", "silo": "hr-policies", "groups": ["hr"] },
                    "carol": { "clearance": "Internal", "disabled": true }
                  }
                }
                """);
            using var source = FileEntitlementSource.Open(path);

            var alice = await source.GetAsync("tenant-a", "alice");
            var carol = await source.GetAsync("tenant-a", "carol");

            Assert.Equal(new SecurityContext("Restricted", "Paris", "hr-policies"), alice!.Security);
            Assert.Equal(["hr"], alice.Groups);
            Assert.True(carol!.Disabled);
            Assert.Null(await source.GetAsync("tenant-a", "mallory"));
            Assert.Null(await source.GetAsync("tenant-b", "alice"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task File_source_reloads_after_the_interval_and_keeps_the_last_good_file_on_a_torn_write()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var dir = Directory.CreateTempSubdirectory("smartdocs-entitlements-");
        try
        {
            var path = Path.Combine(dir.FullName, "entitlements.json");
            await File.WriteAllTextAsync(path, EntitlementFile("finance"));
            using var source = FileEntitlementSource.Open(path, time);
            var before = (await source.GetAsync("tenant-a", "alice"))!.PolicyVersion;

            await File.WriteAllTextAsync(path, "{ \"tenant-a\": { \"alice\": ");   // a half-written file
            time.Advance(FileEntitlementSource.DefaultReloadInterval);
            Assert.Equal(before, (await source.GetAsync("tenant-a", "alice"))!.PolicyVersion);

            await File.WriteAllTextAsync(path, EntitlementFile());
            time.Advance(FileEntitlementSource.DefaultReloadInterval);
            var after = await source.GetAsync("tenant-a", "alice");

            Assert.Empty(after!.Groups);
            Assert.NotEqual(before, after.PolicyVersion);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "tenant-a": ["alice"] }""")]
    [InlineData("""{ "tenant-a": { "alice": "Internal" } }""")]
    [InlineData("""{ "tenant-a": { "alice": { "clearance": "Internal", "groups": [42] } } }""")]
    public async Task File_source_keeps_the_last_good_snapshot_on_structurally_wrong_json(string wrong)
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var dir = Directory.CreateTempSubdirectory("smartdocs-entitlements-");
        try
        {
            var path = Path.Combine(dir.FullName, "entitlements.json");
            await File.WriteAllTextAsync(path, EntitlementFile("finance"));
            using var source = FileEntitlementSource.Open(path, time);
            var before = await source.GetAsync("tenant-a", "alice");

            await File.WriteAllTextAsync(path, wrong);
            time.Advance(FileEntitlementSource.DefaultReloadInterval);
            var after = await source.GetAsync("tenant-a", "alice");

            Assert.Equal(before!.PolicyVersion, after!.PolicyVersion);
            Assert.Equal(["finance"], after.Groups);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task File_source_denies_everyone_when_the_file_is_deleted()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var dir = Directory.CreateTempSubdirectory("smartdocs-entitlements-");
        try
        {
            var path = Path.Combine(dir.FullName, "entitlements.json");
            await File.WriteAllTextAsync(path, EntitlementFile("finance"));
            using var source = FileEntitlementSource.Open(path, time);
            Assert.NotNull(await source.GetAsync("tenant-a", "alice"));

            File.Delete(path);
            time.Advance(FileEntitlementSource.DefaultReloadInterval);

            Assert.Null(await source.GetAsync("tenant-a", "alice"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void File_source_refuses_a_missing_file_at_open()
    {
        Assert.Throws<FileNotFoundException>(() => FileEntitlementSource.Open(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "entitlements.json")));
    }

    internal static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authenticationType: "test"));

    internal static string EntitlementFile(params string[] groups) =>
        $$"""
        {
          "tenant-a": {
            "alice": { "clearance": "Internal", "groups": [{{string.Join(", ", groups.Select(g => $"\"{g}\""))}}] }
          }
        }
        """;
}
