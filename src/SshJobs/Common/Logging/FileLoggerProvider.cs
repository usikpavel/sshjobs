using System.Globalization;
using System.Text;

namespace SshJobs.Common.Logging;

/// <summary>
/// Простой файловый провайдер логгера: пишет строки в путь из <c>SSHJOBS_LOG</c>.
/// При старте предыдущий файл уходит в <c>.prev</c>,
/// чтобы после перезапуска был и текущий лог, и лог прошлого запуска.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private static readonly object Sync = new();
    private readonly string _path;
    private bool _enabled = true;

    public FileLoggerProvider(string path)
    {
        _path = Path.GetFullPath(path);

        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_path))
            {
                var previous = _path + ".prev";
                if (File.Exists(previous))
                {
                    File.Delete(previous);
                }

                File.Move(_path, previous);
            }
        }
        catch (IOException)
        {
            // Файл занят (например, ещё жив старый процесс) — пишем в тот же файл.
        }
        catch (UnauthorizedAccessException ex)
        {
            _enabled = false;
            Console.Error.WriteLine($"sshjobs: cannot open log file {_path}: {ex.Message}");
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
    }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (!_enabled)
        {
            return;
        }

        var text = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture))
            .Append(Level(level))
            .Append(' ')
            .Append(category)
            .Append(": ")
            .Append(message);

        if (exception is not null)
        {
            text.AppendLine().Append(exception);
        }

        text.AppendLine();

        try
        {
            lock (Sync)
            {
                File.AppendAllText(_path, text.ToString(), Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _enabled = false;
            Console.Error.WriteLine($"sshjobs: cannot write log file {_path}: {ex.Message}");
        }
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => "none",
    };

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
