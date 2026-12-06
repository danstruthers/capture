using Microsoft.Extensions.Logging;

namespace Capture.Output;

/// <summary>
/// Routes the WebRTC library's log output into the capture client's log: errors always,
/// everything down to debug level when the application runs with --verbose.
/// </summary>
internal sealed class SipSorceryLogging : ILoggerFactory
{
    /// <summary>Makes the WebRTC library log through this, from now on, for the whole process.</summary>
    public static void Install() => SIPSorcery.LogFactory.Set(new SipSorceryLogging());

    /// <summary>Ignores the provider: everything goes to the capture client's log.</summary>
    public void AddProvider(ILoggerProvider provider)
    {
    }

    /// <summary>A logger that tags each message with the last part of <paramref name="categoryName"/>.</summary>
    public ILogger CreateLogger(string categoryName) => new Adapter(categoryName);

    public void Dispose()
    {
    }

    private sealed class Adapter : ILogger
    {
        private readonly string _category;

        /// <param name="category">The logger's category, a full type name; only its last part goes into the messages.</param>
        public Adapter(string category)
        {
            int lastDot = category.LastIndexOf('.');
            _category = lastDot >= 0 ? category[(lastDot + 1)..] : category;
        }

        /// <summary>No scope: scopes are not logged.</summary>
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        /// <summary>Errors, and with --verbose everything down to debug level.</summary>
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= (global::Capture.Log.Verbose ? LogLevel.Debug : LogLevel.Error);

        /// <summary>Logs at the same level (below a warning, at debug level), tagged [webrtc/category]. Threads: any.</summary>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = $"[webrtc/{_category}] {formatter(state, exception)}";
            if (logLevel >= LogLevel.Error)
            {
                global::Capture.Log.Error(message);
            }
            else if (logLevel == LogLevel.Warning)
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
