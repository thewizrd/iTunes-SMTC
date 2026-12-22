using Timber = TimberLog.Timber;

namespace iTunes.SMTC.Logging
{
    public enum LoggerLevel
    {
        Debug = TimberLog.LoggerLevel.Debug,
        Info = TimberLog.LoggerLevel.Info,
        Warn = TimberLog.LoggerLevel.Warn,
        Error = TimberLog.LoggerLevel.Error,
        Fatal = TimberLog.LoggerLevel.Fatal
    }

    public static class Logger
    {
        public static void Init()
        {
            Timber.Plant(new FileLoggingTree());
#if DEBUG
            Timber.Plant(new ConsoleTree());
#else
            CleanupLogs();
            Timber.Plant(new SentryLoggingTree());
#endif
        }

        public static bool IsDebugLoggerEnabled() => Timber.Forest.Any(it =>
        {
            return it is FileLoggingTree || it is ConsoleTree;
        });

        public static void RegisterLogger(Timber.Tree tree)
        {
            Timber.Plant(tree);
        }

        public static void Shutdown()
        {
            Timber.UprootAll();
        }

#nullable enable
        public static void WriteLine(LoggerLevel loggerLevel, Exception ex, string message, params object[] args)
        {
            Timber.Log((TimberLog.LoggerLevel)loggerLevel, ex, message, args);
        }

        public static void WriteLine(LoggerLevel loggerLevel, string message, params object[] args)
        {
            Timber.Log((TimberLog.LoggerLevel)loggerLevel, message, args);
        }

        public static void WriteLine(LoggerLevel loggerLevel, Exception ex)
        {
            Timber.Log((TimberLog.LoggerLevel)loggerLevel, ex);
        }

        public static void Debug(string tag, string message, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Debug, tag, message: message, args: args);
        }

        public static void Debug(string tag, Exception? ex = null, string? message = null, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Debug, tag, ex, message, args);
        }

        public static void Info(string tag, string message, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Info, tag, message: message, args: args);
        }

        public static void Info(string tag, Exception? ex = null, string? message = null, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Info, tag, ex, message, args);
        }

        public static void Warn(string tag, string message, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Warn, tag, message: message, args: args);
        }

        public static void Warn(string tag, Exception? ex = null, string? message = null, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Warn, tag, ex, message, args);
        }

        public static void Error(string tag, string message, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Error, tag, message: message, args: args);
        }

        public static void Error(string tag, Exception? ex = null, string? message = null, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Error, tag, ex, message, args);
        }

        public static void Fatal(string tag, string message, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Fatal, tag, message: message, args: args);
        }

        public static void Fatal(string tag, Exception? ex = null, string? message = null, params object[] args)
        {
            Log(TimberLog.LoggerLevel.Fatal, tag, ex, message, args);
        }

        private static void Log(TimberLog.LoggerLevel level, string tag, Exception? ex = null, string? message = null,
            params object[] args)
        {
            Timber.Tag(tag).Log(level, ex, message, args);
        }
#nullable restore

        private static void CleanupLogs()
        {
            Task.Run(() =>
            {
#if UNPACKAGEDDEBUG || UNPACKAGEDRELEASE
                var BasePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                var AppPath = Path.Combine(BasePath, "iTunes.SMTC");
                var logsDirectory = Path.Combine(AppPath, "logs");
#else
                var logsDirectory = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "logs");
#endif
                FileLoggingTree.CleanupLogs(logsDirectory);
            });
        }
    }
}
