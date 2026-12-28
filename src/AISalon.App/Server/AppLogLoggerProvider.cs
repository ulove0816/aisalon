using Microsoft.Extensions.Logging;

namespace AISalon.App.Server;

/// <summary>把本地服务的警告与错误写进应用日志，宿主没有控制台可看。</summary>
internal sealed class AppLogLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new AppLogLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class AppLogLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                AppLog.Write($"[{logLevel}] {category}: {formatter(state, exception)} {exception}");
            }
        }
    }
}
