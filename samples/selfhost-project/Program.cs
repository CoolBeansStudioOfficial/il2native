using Markdig;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// A small program over packages: Markdig renders Markdown, dependency injection wires the services, logging logs.
var services = new ServiceCollection();
services.AddSingleton<IClock, FixedClock>();
services.AddTransient<Renderer>();
services.AddLogging(b => b.AddProvider(new LineLoggerProvider()).SetMinimumLevel(LogLevel.Debug));
using var provider = services.BuildServiceProvider();

var log = provider.GetRequiredService<ILogger<Renderer>>();
log.LogInformation("rendering {Count} lines", 13);
var renderer = provider.GetRequiredService<Renderer>();
Console.Write(renderer.Render("""
    # Proof 4

    Built **without** a .NET install:

    - restored from *nuget.org*
    - compiled by Roslyn as WebAssembly
    - compiled by il2wasm as WebAssembly

    | step | tool |
    |------|------|
    | C#   | `csc.wasm` |
    | IL   | `il2wasm.wasm` |
    """));
Console.WriteLine($"same renderer: {ReferenceEquals(renderer, provider.GetRequiredService<Renderer>())}");
Console.WriteLine($"same clock: {ReferenceEquals(provider.GetRequiredService<IClock>(), provider.GetRequiredService<IClock>())}");
var words = Words.Count("the quick brown fox jumps over the lazy dog the end");
Console.WriteLine(string.Join(", ", words.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(3).Select(p => $"{p.Key}={p.Value}")));
log.LogDebug("done at {Time:HH:mm}", provider.GetRequiredService<IClock>().Now);
