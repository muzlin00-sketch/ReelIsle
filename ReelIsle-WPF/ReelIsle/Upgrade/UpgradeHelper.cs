using ReelIsle.Core.Global;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using static ReelIsle.App;

namespace ReelIsle.Upgrade
{
    /// <summary>
    /// 在线更新入口。
    /// <para>
    /// 更新检查、下载、Ed25519 验签和安装都由独立进程 <c>Update\ReelIsle.Updater.exe</c>
    /// （基于 NetSparkleUpdater）完成；主程序只负责按设置启动它，并在安装前响应它发出的退出请求。
    /// appcast 固定在本项目 GitHub 最新 Release，不再访问旧上游 Jvedio 的更新源。
    /// </para>
    /// </summary>
    public static class UpgradeHelper
    {
        /// <summary>启动后自动检查更新的延迟（毫秒）。</summary>
        public const int AUTO_CHECK_UPGRADE_DELAY = 60 * 1000;

        private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);
        private static int _autoCheckScheduled;
        private static int _closeListenerStarted;
        private static EventWaitHandle _closeRequestEvent;

        /// <summary>内置在线更新是否可用（安装目录里带有更新助手）。</summary>
        public static bool BuiltInUpgradeEnabled
        {
            get { return File.Exists(UpdaterExePath); }
        }

        private static string BaseDirectory
        {
            get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/'); }
        }

        private static string UpdaterExePath
        {
            get { return Path.Combine(BaseDirectory, "Update", "ReelIsle.Updater.exe"); }
        }

        /// <summary>
        /// 主窗口内容渲染完成后调用：启动退出监听，并按设置安排一次启动后的自动检查。
        /// </summary>
        public static void Init(Window parent)
        {
            EnsureCloseListener();

            string helper = UpdaterExePath;
            if (!File.Exists(helper))
            {
                Logger?.Info("built-in online updater unavailable: missing " + helper);
                return;
            }
            Logger?.Info("built-in online updater available: " + helper);

            if (!ConfigManager.Settings.UpdateAutoCheck)
            {
                Logger?.Info("automatic update check disabled by settings");
                return;
            }
            if (!ShouldAutoCheckNow())
            {
                Logger?.Info("automatic update check skipped: last check " + ConfigManager.Settings.UpdateLastCheckUtc);
                return;
            }
            if (Interlocked.Exchange(ref _autoCheckScheduled, 1) == 1)
            {
                return;
            }

            Logger?.Info("automatic update check scheduled after " + AUTO_CHECK_UPGRADE_DELAY + " ms");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(AUTO_CHECK_UPGRADE_DELAY);
                    Application app = Application.Current;
                    if (app == null)
                    {
                        return;
                    }
                    _ = app.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (!ConfigManager.Settings.UpdateAutoCheck || !ShouldAutoCheckNow())
                            {
                                return;
                            }
                            string error;
                            if (!TryLaunchUpdater(false, out error))
                            {
                                Logger?.Warn("automatic update check could not start: " + error);
                                Interlocked.Exchange(ref _autoCheckScheduled, 0);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger?.Error("automatic update check failed: " + ex);
                            Interlocked.Exchange(ref _autoCheckScheduled, 0);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Logger?.Error("automatic update check scheduling failed: " + ex);
                    Interlocked.Exchange(ref _autoCheckScheduled, 0);
                }
            });
        }

        /// <summary>保留旧调用方接口：新方案由 appcast 提供版本信息，不再返回旧更新源的数据。</summary>
        public static Task<(string LatestVersion, string ReleaseDate, string ReleaseNote)> GetUpgradeInfo()
        {
            return Task.FromResult<(string, string, string)>((null, null, null));
        }

        /// <summary>手动检查更新：打开更新助手（窗口由助手显示）。</summary>
        public static void OpenWindow()
        {
            string error;
            if (TryLaunchUpdater(true, out error))
            {
                return;
            }
            Logger?.Warn("manual update helper could not start: " + error);
            ShowManualFallback(error);
        }

        private static bool ShouldAutoCheckNow()
        {
            string raw = ConfigManager.Settings.UpdateLastCheckUtc;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return true;
            }
            DateTimeOffset last;
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out last))
            {
                return true;
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            // 本机时钟大幅回拨时不能让自动检查永久停摆。
            if (last > now.AddHours(1))
            {
                return true;
            }
            return now - last >= AutoCheckInterval;
        }

        private static bool TryLaunchUpdater(bool manual, out string error)
        {
            error = null;
            string helper = UpdaterExePath;
            if (!File.Exists(helper))
            {
                error = "找不到更新助手：" + helper + "。请重新安装完整版本。";
                return false;
            }

            try
            {
                string logDir = PathManager.LogPath;
                if (string.IsNullOrWhiteSpace(logDir))
                {
                    logDir = Path.Combine(BaseDirectory, "data", Environment.UserName, "log");
                }
                string logFile = Path.Combine(logDir, "update.log");

                string mode = manual ? "--manual" : "--silent";
                string arguments =
                    mode +
                    " --main-pid " + Process.GetCurrentProcess().Id +
                    " --install-dir " + QuoteArgument(BaseDirectory) +
                    " --auto-download " + (ConfigManager.Settings.UpdateAutoDownload ? "1" : "0") +
                    " --log " + QuoteArgument(logFile);

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = helper,
                    Arguments = arguments,
                    WorkingDirectory = BaseDirectory,
                    UseShellExecute = false
                };
                Process process = Process.Start(psi);
                if (process == null)
                {
                    error = "Process.Start 未返回进程";
                    return false;
                }

                ConfigManager.Settings.UpdateLastCheckUtc =
                    DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                try
                {
                    ConfigManager.Settings.Save();
                }
                catch (Exception ex)
                {
                    Logger?.Warn("save update last-check time failed: " + ex.Message);
                }
                Logger?.Info("update helper started: pid=" + process.Id + ", manual=" + manual +
                             ", args=" + arguments);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger?.Error("start update helper failed: " + ex);
                return false;
            }
        }

        private static string QuoteArgument(string value)
        {
            return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        private static void ShowManualFallback(string error)
        {
            string tip = "无法启动内置更新助手。" + Environment.NewLine +
                         (string.IsNullOrWhiteSpace(error) ? string.Empty : error + Environment.NewLine) +
                         Environment.NewLine +
                         "你仍然可以手动前往本项目 Releases 页面下载新版：" + Environment.NewLine +
                         UrlManager.ReleaseUrl + Environment.NewLine +
                         "（可复制上面的地址到浏览器打开。）";
            try
            {
                System.Windows.MessageBox.Show(tip, "片屿 ReelIsle · 检查更新",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Logger?.Error("show manual upgrade hint failed: " + ex.Message);
            }
        }

        /// <summary>
        /// 更新助手在运行安装器前通过本机命名事件请求主程序正常退出（保存配置、停止后台服务）。
        /// 命名事件只对当前登录会话可见，不能跨用户或跨机器触发。
        /// </summary>
        public static void EnsureCloseListener()
        {
            if (Interlocked.Exchange(ref _closeListenerStarted, 1) == 1)
            {
                return;
            }
            try
            {
                string name = "Local\\ReelIsle.Update.Close." + Process.GetCurrentProcess().Id;
                _closeRequestEvent = new EventWaitHandle(false, EventResetMode.AutoReset, name);
                Thread thread = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            if (!_closeRequestEvent.WaitOne())
                            {
                                break;
                            }
                            Logger?.Info("update assistant requested graceful shutdown");
                            Application app = Application.Current;
                            if (app == null)
                            {
                                break;
                            }
                            app.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                try
                                {
                                    Application.Current.Shutdown();
                                }
                                catch (Exception ex)
                                {
                                    Logger?.Error("graceful shutdown for update failed: " + ex);
                                }
                            }));
                        }
                        catch (Exception ex)
                        {
                            Logger?.Error("update close listener stopped: " + ex);
                            break;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "ReelIsle.UpdateCloseListener"
                };
                thread.Start();
            }
            catch (Exception ex)
            {
                Logger?.Warn("create update close listener failed: " + ex.Message);
            }
        }
    }
}
