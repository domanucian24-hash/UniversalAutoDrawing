using System;
using System.IO;
using System.Text;

namespace UAD.Core.Logging
{
    /// <summary>
    /// Thread-safe file logger. Writes to %APPDATA%\UniversalAutoDrawing\uad.log
    /// (or the path set via <see cref="LogFilePath"/>).
    /// </summary>
    public static class Logger
    {
        private static readonly object _lock = new object();
        private static string _logFilePath;

        public static string LogFilePath
        {
            get
            {
                if (_logFilePath == null)
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "UniversalAutoDrawing");
                    Directory.CreateDirectory(dir);
                    _logFilePath = Path.Combine(dir, "uad.log");
                }
                return _logFilePath;
            }
            set { _logFilePath = value; }
        }

        public static void Info(string message)    => Write("INFO ", message);
        public static void Warning(string message) => Write("WARN ", message);
        public static void Error(string message)   => Write("ERROR", message);
        public static void Error(string message, Exception ex)
            => Write("ERROR", message + " — " + ex?.ToString());

        private static void Write(string level, string message)
        {
            string line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}",
                DateTime.Now, level, message);
            lock (_lock)
            {
                try { File.AppendAllText(LogFilePath, line + Environment.NewLine, Encoding.UTF8); }
                catch { /* không để crash app vì log */ }
            }
        }
    }
}
