using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace RemoteDesk
{
    internal static class Log
    {
        private static readonly object Gate = new object();
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Error(string message)
        {
            Write("ERROR", message);
        }

        public static void Exception(Exception exception, string context = null)
        {
            if (exception == null)
                return;

            string details = exception.GetType().FullName + " (0x"
                + exception.HResult.ToString("X8", CultureInfo.InvariantCulture) + ")";
            if (!string.IsNullOrEmpty(exception.StackTrace))
                details += Environment.NewLine + exception.StackTrace;

            // Exception messages and data can contain values that must stay out of logs.
            Error(string.IsNullOrEmpty(context) ? details : context + " · " + details);
        }

        private static void Write(string level, string message)
        {
            try
            {
                lock (Gate)
                {
                    DateTime now = DateTime.Now;
                    string directory = AppPaths.LogDirectory;
                    Directory.CreateDirectory(directory);
                    string fileName = "RemoteDesk-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
                    string timestamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                    File.AppendAllText(Path.Combine(directory, fileName),
                        timestamp + " [" + level + "] " + message + Environment.NewLine, Utf8);
                }
            }
            catch (Exception)
            {
                // Logging is best-effort and must never interrupt RemoteDesk.
            }
        }
    }
}
