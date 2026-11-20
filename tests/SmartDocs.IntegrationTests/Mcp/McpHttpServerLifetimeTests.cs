extern alias McpHttp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace SmartDocs.IntegrationTests.Mcp;

/// <summary>
/// The HTTP MCP sample (<c>samples/McpHttpServer</c>) publishes its offline corpus into a
/// fresh registry directory at start-up. It owns that directory, so it deletes it on
/// shutdown, together with the entitlement file source it opened.
/// </summary>
public sealed class McpHttpServerLifetimeTests
{
    [Fact]
    public async Task The_host_deletes_its_registry_directory_on_shutdown()
    {
        var root = Directory.CreateTempSubdirectory("smartdocs-mcp-lifetime-");
        var entitlements = Path.Combine(root.FullName, "entitlements.json");
        await File.WriteAllTextAsync(entitlements, """{ "contoso-demo": { "test-user": { "clearance": "Confidential" } } }""");
        try
        {
            var factory = new RegistryRootFactory(Path.Combine(root.FullName, "registry"), entitlements);
            await using (factory)
            {
                using var client = factory.CreateClient();   // starts the host: the registry is written now
                Assert.Single(Directory.GetDirectories(Path.Combine(root.FullName, "registry")));
            }

            Assert.Empty(Directory.GetDirectories(Path.Combine(root.FullName, "registry")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class RegistryRootFactory(string registryRoot, string entitlementsFile) : WebApplicationFactory<McpHttp::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
            builder.UseSetting("Mcp:RegistryRoot", registryRoot);
            builder.UseSetting("Mcp:EntitlementsFile", entitlementsFile);
        }
    }
}
