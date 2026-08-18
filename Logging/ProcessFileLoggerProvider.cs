using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Logging;

/// <summary>
/// Root-process file logger, matching Run_Migration.py's logging.basicConfig format:
/// '%(asctime)s - %(name)s - %(levelname)s - %(message)s', written to both console and a file.
/// </summary>
public class ProcessFileLoggerProvider : ILoggerProvider
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    public ProcessFileLoggerProvider(string logFilePath)
    {
        _writer = new StreamWriter(logFilePath, append: true) { AutoFlush = true };
    }

    public ILogger CreateLogger(string categoryName) => new ProcessFileLogger(categoryName, _writer, _lock);

    public void Dispose() => _writer.Dispose();

    private class ProcessFileLogger : ILogger
    {
        private readonly string _category;
        private readonly StreamWriter _writer;
        private readonly object _lock;

        public ProcessFileLogger(string category, StreamWriter writer, object @lock)
        {
            _category = category;
            _writer = writer;
            _lock = @lock;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            if (exception != null) message += Environment.NewLine + exception;
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} - {_category} - {LevelName(logLevel)} - {message}";
            lock (_lock)
            {
                Console.WriteLine(line);
                _writer.WriteLine(line);
            }
        }

        private static string LevelName(LogLevel level) => level switch
        {
            LogLevel.Trace or LogLevel.Debug => "DEBUG",
            LogLevel.Information => "INFO",
            LogLevel.Warning => "WARNING",
            LogLevel.Error => "ERROR",
            LogLevel.Critical => "CRITICAL",
            _ => "INFO",
        };
    }
}
