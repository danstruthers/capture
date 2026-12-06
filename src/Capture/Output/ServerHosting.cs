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
    /// <summary>A logger that tags each message with the last part of <paramref name="categoryName"/>.</summary>
    public ILogger CreateLogger(string categoryName) => new Adapter(categoryName);

    public void Dispose()
    {
    }

    private sealed class Adapter : ILogger
    {
        private readonly string _category;

        // The host: its errors are about starting and stopping, which StreamServer reports itself.
        private readonly bool _host;

        /// <param name="category">The logger's category, a full type name; only its last part goes into the messages.</param>
        public Adapter(string category)
        {
            int lastDot = category.LastIndexOf('.');
            _category = lastDot >= 0 ? category[(lastDot + 1)..] : category;
            _host = category.StartsWith("Microsoft.Extensions.Hosting", StringComparison.Ordinal);
        }

        /// <summary>No scope: scopes are not logged.</summary>
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        /// <summary>Errors, and with --verbose warnings too; never anything below.</summary>
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= (global::Capture.Log.Verbose ? LogLevel.Warning : LogLevel.Error);

        /// <summary>
        /// Logs an error as a warning, and a warning, or an error of the host itself, at debug level
        /// (with --verbose), tagged [server/category]. Threads: any.
        /// </summary>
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
    /// <summary>Returns at once: the host starts without waiting for anything.</summary>
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Returns at once: there is nothing of its own to stop.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
