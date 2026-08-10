using Microsoft.Extensions.Logging;

namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// Records every line the host logs, at every level, so a test can scan what really reached a sink.
/// <para>
/// Scopes are captured too, not only messages: a scope carrying a credential or a message body would land
/// in a real sink just as surely as a formatted line, and a scan that read only messages would miss it.
/// </para>
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly List<string> _lines = [];

    /// <summary>Every captured line, oldest first.</summary>
    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines)
            {
                return _lines.ToArray();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_lines);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(List<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            Record(state.ToString());

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Record(formatter(state, exception));
            // The exception's own text as well as the formatted message: an SDK exception can carry the
            // request that produced it, and a provider that logged the exception object rather than its
            // type and message is exactly the regression this is here to catch.
            Record(exception?.ToString());
        }

        private void Record(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (lines)
            {
                lines.Add(line);
            }
        }
    }
}