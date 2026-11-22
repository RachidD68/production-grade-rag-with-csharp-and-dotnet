# Chapter 2 reference: moving off a MAF preview

Chapter 2 migrates a Semantic Kernel agent to the Microsoft Agent Framework
(`samples/SkToMafMigration`). Code written against a MAF *preview*, from before
the April 2026 general availability, hits three compile-time breaks on the way
to the stable line:

1. **Agent instructions moved** from the options object to a
   `ChatClientAgent` constructor parameter.
2. **`RunAsync` renamed its `thread` parameter to `session`**, a hard error for
   anyone who passed it by name. This is the renamed parameter from the story at
   the start of Chapter 2.
3. **Microsoft.Extensions.AI moved** from its 9.x previews to the stable 10.x
   line.

The first two, before and after:

```csharp
// MAF preview: instructions on the options object, `thread:` by name
var agent = new ChatClientAgent(
    chatClient: chat,
    new ChatClientAgentOptions
    {
        Instructions = "You are a concise weather assistant.",
    });
var response = await agent.RunAsync(question, thread: session);

// MAF GA and later: instructions in the constructor, `session:` by name
var agent = new ChatClientAgent(
    chatClient: chat,
    name: "Weatherman",
    description: null,
    instructions: "You are a concise weather assistant. " +
                  "Use the get_weather tool when asked about a city.",
    tools: [weatherTool]);

var session = await agent.CreateSessionAsync(cancellationToken);
var response = await agent.RunAsync(question, session, options: null, cancellationToken: cancellationToken);
```

The "after" half is the shape of `samples/SkToMafMigration/WeatherAgent.cs`.
