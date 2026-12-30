using System;
using System.IO;
using System.Text;

namespace ReelIsle.Updater
{
    /// <summary>更新助手自己的轻量日志（不依赖主程序日志组件）。</summary>
    internal static class UpdateLog
    {
        private static readonly object Sync = new object();
        private static string _path;

        public static string Path { get { return _path; } }

        public static void Init(string path)
        {
            _path = path;
            try
            {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch
            {
                // 日志目录不可写不能阻止更新流程；后续 Write 会静默忽略。
            }
        }

        public static void Info(string message) { Write("INFO", message); }
        public static void Warn(string message) { Write("WARN", message); }
        public static void Error(string message) { Write("ERROR", message); }

        private static void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(_path)) return;
            try
            {
                lock (Sync)
                {
                    File.AppendAllText(_path,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [" + level + "] " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch
            {
                // 同 Init：日志失败不影响更新。
            }
        }
    }
}
