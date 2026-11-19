// Failure lab "openai-meai-version-pair" (Chapter 28).
//
// Invariant: the app that builds also starts and makes one chat-client call.
//
// The call goes through the Responses API with a hosted MCP tool attached, because
// that is the code path where the bad pair breaks: Microsoft.Extensions.AI.OpenAI
// maps HostedMcpServerTool onto OpenAI.Responses.GlobalMcpToolCallApprovalPolicy,
// a type the OpenAI package removed. A plain chat-completions call never touches
// that type, so it runs on both pin sets and would hide the defect.
//
// The endpoint is a closed local port: no key, no network, no model. A connection
// error therefore means every type loaded, and the lab exits 0. A TypeLoadException
// or MissingMethodException means the pair is broken, and the lab exits 3 with the
// exception type on stderr.
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

const int TypesLoaded = 0;
const int LoadFailure = 3;

try
{
    // OPENAI001: the Responses client is marked experimental by the OpenAI SDK.
#pragma warning disable OPENAI001
    IChatClient client = new OpenAIClient(
            new ApiKeyCredential("lab"),
            new OpenAIClientOptions
            {
                Endpoint = new Uri("http://127.0.0.1:9"),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            })
        .GetResponsesClient()
        .AsIChatClient("lab");
#pragma warning restore OPENAI001

    var options = new ChatOptions
    {
        Tools = [new HostedMcpServerTool("smartdocs", new Uri("http://127.0.0.1:9/mcp"))],
    };

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await client.GetResponseAsync("ping", options, timeout.Token);
        Console.WriteLine("types loaded; the call returned");
    }
    catch (Exception ex) when (ex is not TypeLoadException and not MissingMethodException)
    {
        Console.WriteLine($"types loaded; the call ended with {ex.GetType().Name}");
    }

    return TypesLoaded;
}
catch (Exception ex) when (ex is TypeLoadException or MissingMethodException)
{
    Console.Error.WriteLine($"{ex.GetType().FullName}: {ex.Message}");
    return LoadFailure;
}
