using Markdig;
using Microsoft.Extensions.Logging;

interface IClock { DateTime Now { get; } }

sealed class FixedClock : IClock { public DateTime Now => new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc); }

sealed class Renderer(IClock clock)
{
    readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    public string Render(string markdown) => $"<!-- {clock.Now:yyyy-MM-dd HH:mm} -->\n" + Markdown.ToHtml(markdown, _pipeline);
}

static class Words
{
    public static Dictionary<string, int> Count(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            counts[w] = counts.TryGetValue(w, out var n) ? n + 1 : 1;
        return counts;
    }
}

sealed class LineLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string category) => new LineLogger(category);
    public void Dispose() => Console.WriteLine("logger provider disposed");

    sealed class LineLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Console.WriteLine($"[{level}] {category}: {formatter(state, exception)}");
    }
}
