namespace HandBrake.Wpf.Tests.Library
{
    using System;
    using System.Collections.Generic;

    using HandBrakeWPF.Model.Logging;
    using HandBrakeWPF.Services.Logging.EventArgs;
    using HandBrakeWPF.Services.Logging.Interfaces;

    /// <summary>
    /// An <see cref="ILog"/> that discards everything, for tests that need a logger but no log output.
    /// </summary>
    public sealed class NullLog : ILog
    {
        public event EventHandler<LogEventArgs> MessageLogged;

        public event EventHandler LogReset;

        public int LogId => 0;

        public string FileName => string.Empty;

        public void ConfigureLogging(string filename, string fullLogPath, bool includeGpuInfo)
        {
        }

        public void LogMessage(string content, bool enableTimeCode = false)
        {
        }

        public string GetFullLog()
        {
            return string.Empty;
        }

        public List<LogMessage> GetLogMessages()
        {
            return new List<LogMessage>();
        }

        public void Reset()
        {
        }

        public void SetId(int id)
        {
        }

        public void Dispose()
        {
        }
    }
}
