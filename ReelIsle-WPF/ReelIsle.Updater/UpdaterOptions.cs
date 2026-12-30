using System;
using System.IO;

namespace ReelIsle.Updater
{
    /// <summary>更新助手命令行参数。主程序：--manual 或 --silent。</summary>
    public sealed class UpdaterOptions
    {
        public bool Manual { get; private set; } = true;
        public bool Silent { get; private set; }
        public int MainPid { get; private set; }
        public string InstallDir { get; private set; }
        public bool AutoDownload { get; private set; } = true;
        public string AppcastUrl { get; private set; }
        public string LogPath { get; private set; }

        public static UpdaterOptions Parse(string[] args)
        {
            var o = new UpdaterOptions();
            string exeDir = Path.GetDirectoryName(typeof(UpdaterOptions).Assembly.Location);
            string dir = exeDir;
            if (!string.IsNullOrEmpty(dir) &&
                string.Equals(Path.GetFileName(dir), "Update", StringComparison.OrdinalIgnoreCase))
            {
                dir = Path.GetDirectoryName(dir);
            }
            o.InstallDir = dir ?? exeDir;
            o.AppcastUrl = UpdateConstants.AppcastUrl;
            o.LogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ReelIsle", "Update", "updater.log");

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string next = i + 1 < args.Length ? args[i + 1] : null;
                switch (a)
                {
                    case "--manual":
                        o.Manual = true; o.Silent = false; break;
                    case "--silent":
                        o.Silent = true; o.Manual = false; break;
                    case "--main-pid":
                        int pid; if (int.TryParse(next, out pid)) o.MainPid = pid; i++; break;
                    case "--install-dir":
                        if (!string.IsNullOrWhiteSpace(next)) o.InstallDir = next; i++; break;
                    case "--auto-download":
                        o.AutoDownload = next == "1" || string.Equals(next, "true", StringComparison.OrdinalIgnoreCase); i++; break;
                    case "--appcast":
                        // 测试/诊断钩子：默认始终使用编译期固定的官方 appcast 地址。
                        if (!string.IsNullOrWhiteSpace(next)) o.AppcastUrl = next; i++; break;
                    case "--log":
                        if (!string.IsNullOrWhiteSpace(next)) o.LogPath = next; i++; break;
                    default:
                        break;
                }
            }
            return o;
        }
    }
}
