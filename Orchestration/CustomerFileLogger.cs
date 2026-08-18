using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>
/// Minimal per-customer logger writing to both console and a dedicated file, matching
/// customer_io_service.py's logging.FileHandler(mode='w') + StreamHandler setup
/// (format: '%(asctime)s - %(levelname)s - %(message)s').
/// </summary>
public class CustomerFileLogger : ILogger, IDisposable
{
    private readonly StreamWriter _fileWriter;
    private readonly object _lock = new();

    public CustomerFileLogger(string logFilePath)
    {
        _fileWriter = new StreamWriter(logFilePath, append: false) { AutoFlush = true };
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var message = formatter(state, exception);
        if (exception != null) message += Environment.NewLine + exception;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} - {LevelName(logLevel)} - {message}";

        lock (_lock)
        {
            Console.WriteLine(line);
            _fileWriter.WriteLine(line);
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

    public void Dispose() => _fileWriter.Dispose();
}
