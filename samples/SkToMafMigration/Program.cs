// Chapter 2 — Migrating from Semantic Kernel to the Microsoft Agent Framework.
//
// One concrete before/after pair: a "weather agent" that has a single tool
// and answers questions in natural language. The "Before" (SK) is shown as
// a documentation comment block — readers can copy it into an SK project to
// verify it is the canonical pattern. The "After" (MAF) below is the real,
// runnable code in this file.
//
// Rename map (mission brief §3 + the Microsoft migration guide):
//
//   Semantic Kernel                         |  Microsoft Agent Framework 1.x
//   ----------------------------------------+--------------------------------------------
//   Kernel.CreateBuilder().Add* + .Build()  |  IChatClient (via M.E.AI) + ChatClientAgent
//   [KernelFunction] on a method            |  AIFunctionFactory.Create(method, name, ...)
//   kernel.Plugins.AddFromObject(plugin)    |  ChatClientAgentOptions.ChatOptions.Tools = [...]
//   ChatHistory                             |  AgentSession (agent.CreateSessionAsync())
//   KernelArguments                         |  AgentRunOptions (passed to RunAsync)
//   IChatCompletionService.GetChat...Async  |  agent.RunAsync(...) / RunStreamingAsync(...)
//
// Run:
//   dotnet run --project samples/SkToMafMigration

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RagInDotNet.Samples.SkToMafMigration;
using SmartDocs.Core.DependencyInjection;

// Pin ContentRoot to the binary directory so `dotnet run --project ...`
// finds appsettings.json regardless of the caller's CWD. The builder loads it
// below environment variables and command-line arguments, so
// SmartDocs__Llm__Provider=... (or --SmartDocs:Llm:Provider=...) overrides it.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Services.AddSmartDocsCore(builder.Configuration);
using var host = builder.Build();

var chat = host.Services.GetRequiredService<IChatClient>();

var answer = await WeatherAgent.AskAsync(chat, "What's the weather in Paris?");

Console.WriteLine();
Console.WriteLine("=== Answer (MAF) ===");
Console.WriteLine(answer);
