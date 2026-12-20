using TimberLog;
using Logg = System.Diagnostics.Trace;

namespace iTunes.SMTC.Logging
{
    public class ConsoleTree : Timber.DebugTree
    {
        protected override bool IsLoggable(string category, TimberLog.LoggerLevel loggerLevel)
        {
#if DEBUG
            return true;
#else
            return loggerLevel > TimberLog.LoggerLevel.Debug;
#endif
        }

        protected override void Log(TimberLog.LoggerLevel loggerLevel, string category, string message,
            Exception exception)
        {
            Logg.Write(loggerLevel.ToString().ToUpper() + "|" + (category != null ? category + ": " : "")); // Write header
            Logg.WriteLine(message); // Write message
        }
    }
}
