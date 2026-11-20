// AgentSessionStore and AgentSessionStoreKey are [Experimental("MAAI001")]; this file tests the SmartDocs stores built on them.
#pragma warning disable MAAI001

using Microsoft.Agents.AI;
using SmartDocs.Agents.Sessions;

namespace SmartDocs.UnitTests.Agents;

/// <summary>
/// Partitioned agent sessions: a session saved for (tenant A, subject X) is never readable
/// with another tenant's or subject's key, deletes are idempotent, and erasure by subject is exact.
/// </summary>
public sealed class SessionStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "smartdocs-sessions-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    public static TheoryData<string> Stores => new() { "memory", "file" };

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task A_session_of_tenant_A_subject_X_is_not_readable_with_another_key(string kind)
    {
        var store = Create(kind);
        var agent = Agent();
        var session = await agent.CreateSessionAsync();
        session.StateBag.SetValue("note", "x-secret");
        var key = SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-a", "user-x"), "s-1");

        await store.SaveSessionAsync(agent, key, session);

        Assert.Null(await store.GetSessionAsync(agent, SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-b", "user-x"), "s-1")));
        Assert.Null(await store.GetSessionAsync(agent, SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-a", "user-y"), "s-1")));
        Assert.Null(await store.GetSessionAsync(agent, new AgentSessionStoreKey("s-1")));
        var restored = await store.GetSessionAsync(agent, key);
        Assert.NotNull(restored);
        Assert.NotSame(session, restored);
        Assert.True(restored.StateBag.TryGetValue<string>("note", out var note));
        Assert.Equal("x-secret", note);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task A_delete_removes_the_session_and_a_second_delete_is_a_no_op(string kind)
    {
        var store = Create(kind);
        var agent = Agent();
        var key = SmartDocsSessionKeys.For(AgentFixtures.Context(), "s-1");
        await store.SaveSessionAsync(agent, key, await agent.CreateSessionAsync());

        await store.DeleteSessionAsync(agent, key);
        await store.DeleteSessionAsync(agent, key);

        Assert.Null(await store.GetSessionAsync(agent, key));
    }

    [Fact]
    public async Task DeleteAllForSubject_counts_are_exact()
    {
        var store = new InMemoryPartitionedAgentSessionStore();
        var agent = Agent();
        var x = AgentFixtures.Context("tenant-a", "user-x");
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
        {
            await store.SaveSessionAsync(agent, SmartDocsSessionKeys.For(x, id), await agent.CreateSessionAsync());
        }
        await store.SaveSessionAsync(agent, SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-a", "user-y"), "s-1"), await agent.CreateSessionAsync());
        await store.SaveSessionAsync(agent, SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-b", "user-x"), "s-1"), await agent.CreateSessionAsync());

        Assert.Equal(3, store.CountFor("tenant-a", "user-x"));
        Assert.Equal(3, await store.DeleteAllForSubjectAsync("tenant-a", "user-x"));
        Assert.Equal(0, await store.DeleteAllForSubjectAsync("tenant-a", "user-x"));

        Assert.Equal(0, store.CountFor("tenant-a", "user-x"));
        Assert.Equal(1, store.CountFor("tenant-a", "user-y"));
        Assert.Equal(1, store.CountFor("tenant-b", "user-x"));
    }

    [Fact]
    public async Task Concurrent_saves_of_one_key_to_the_file_store_never_collide_on_the_temp_file()
    {
        var store = new FileAgentSessionStore(_directory);
        var agent = Agent();
        var key = SmartDocsSessionKeys.For(AgentFixtures.Context(), "s-1");
        var sessions = new List<AgentSession>();
        for (var i = 0; i < 16; i++)
        {
            var session = await agent.CreateSessionAsync();
            session.StateBag.SetValue("note", "n-" + i);
            sessions.Add(session);
        }

        await Task.WhenAll(sessions.Select(s => Task.Run(async () => await store.SaveSessionAsync(agent, key, s))));

        var restored = await store.GetSessionAsync(agent, key);
        Assert.NotNull(restored);
        Assert.True(restored.StateBag.TryGetValue<string>("note", out var note));
        Assert.StartsWith("n-", note, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void The_key_is_partitioned_by_tenant_and_subject()
    {
        var key = SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-a", "user-x"), "s-1");

        Assert.Equal("s-1", key.SessionId);
        Assert.Equal("tenant-a", key.Partitions![SmartDocsSessionKeys.TenantPartition]);
        Assert.Equal("user-x", key.Partitions[SmartDocsSessionKeys.SubjectPartition]);
        Assert.NotEqual(key, SmartDocsSessionKeys.For(AgentFixtures.Context("tenant-b", "user-x"), "s-1"));
    }

    private AgentSessionStore Create(string kind) => kind == "file"
        ? new FileAgentSessionStore(_directory)
        : new InMemoryPartitionedAgentSessionStore();

    private static ChatClientAgent Agent() => new(new ScriptedToolCallingChatClient(), instructions: "test");
}
