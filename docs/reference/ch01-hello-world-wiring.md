# Chapter 1 reference: two details of the Hello World wiring

`samples/HelloWorldRag/Program.cs` builds a generic host before it calls
`HelloWorldRag.AskAsync`:

```csharp
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Configuration.AddJsonFile("appsettings.json", optional: false);
```

Two choices in those lines are deliberate:

- **`optional: false` on `AddJsonFile`.** A missing configuration file should be
  a loud startup exception, not a silent fall-through to defaults. Without it, a
  sample run from the wrong place would quietly use built-in defaults and the
  `NoResultThreshold` guard would read as 0.
- **`ContentRootPath = AppContext.BaseDirectory`.** Pinning the content root to
  the binary folder means `dotnet run --project samples/HelloWorldRag` from a
  different working directory (the repository root, say) still finds
  `appsettings.json`, which the project copies next to the build output.
