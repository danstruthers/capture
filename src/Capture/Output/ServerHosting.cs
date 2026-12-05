using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Capture.Output;

/// <summary>
/// Routes what the web server (Kestrel and ASP.NET Core) logs into the capture client's log,
/// without its own console output: errors as warnings, warnings only with --verbose. What it
/// logs below that (each connection and request) is left out.
/// </summary>
internal sealed class ServerLogging : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Adapter(categoryName);

    public void Dispose()
    {
    }

    private sealed class Adapter : ILogger
    {
        private readonly string _category;

        // The host: its errors are about starting and stopping, which StreamServer reports itself.
        private readonly bool _host;

        public Adapter(string category)
        {
            int lastDot = category.LastIndexOf('.');
            _category = lastDot >= 0 ? category[(lastDot + 1)..] : category;
            _host = category.StartsWith("Microsoft.Extensions.Hosting", StringComparison.Ordinal);
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= (global::Capture.Log.Verbose ? LogLevel.Warning : LogLevel.Error);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = $"[server/{_category}] {formatter(state, exception)}{(exception is null ? string.Empty : $" ({exception.Message})")}";
            if (logLevel >= LogLevel.Error && !_host)
            {
                global::Capture.Log.Warn(message);
            }
            else
            {
                global::Capture.Log.Debug(message);
            }
        }
    }
}

/// <summary>
/// Takes the place of the console lifetime the web server's host would otherwise use, which stops
/// it at Ctrl+C or when the console closes: the capture client handles those itself, finishing
/// its recordings first, and stops the server when it is done (<see cref="StreamServer.Dispose"/>).
/// </summary>
internal sealed class NoHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
