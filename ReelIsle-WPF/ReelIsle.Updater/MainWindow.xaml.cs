using NetSparkleUpdater;
using NetSparkleUpdater.AssemblyAccessors;
using NetSparkleUpdater.Configurations;
using NetSparkleUpdater.Enums;
using NetSparkleUpdater.Events;
using NetSparkleUpdater.SignatureVerifiers;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ReelIsle.Updater
{
    /// <summary>
    /// 更新助手主窗口。更新检查、下载、Ed25519 验签与安装器调度全部由 NetSparkleUpdater 完成；
    /// 这里只提供中文状态界面，并在安装前让主程序正常退出、安装后由 NetSparkle 重新拉起主程序。
    /// </summary>
    public partial class MainWindow : Window
    {
        private enum UiState
        {
            Checking,
            UpToDate,
            Available,
            Downloading,
            Ready,
            Installing,
            Error
        }

        private readonly UpdaterOptions _options;
        private readonly string _mainExe;
        private readonly string _stateDir;
        private readonly string _fatalError;
        private SparkleUpdater _sparkle;
        private Process _installerProcess;

        private AppCastItem _pendingItem;
        private string _downloadPath;
        private string _action = "close";
        private bool _downloading;
        private bool _installing;
        private bool _closingForInstall;
        private bool _started;
        private bool _installingFailedShown;
        private bool _shuttingDown;

        public MainWindow(UpdaterOptions options)
        {
            _options = options;
            InitializeComponent();

            Closing += OnWindowClosing;
            Closed += (sender, args) =>
            {
                if (!_closingForInstall && _downloading && _sparkle != null)
                {
                    try { _sparkle.CancelFileDownload(); } catch { }
                }
                if (!_closingForInstall)
                {
                    CloseQuietly();
                }
            };

            _mainExe = Path.Combine(_options.InstallDir, "ReelIsle.exe");
            CurrentVersionText.Text = "当前版本 " + FormatDisplayVersion(GetCurrentVersion());

            if (!File.Exists(_mainExe))
            {
                _fatalError = "找不到主程序：" + _mainExe;
                UpdateLog.Error(_fatalError);
                SetState(UiState.Error, "更新程序无法启动：找不到主程序。", _fatalError, "关闭");

                // 构造函数里_Action 先占位，真正点击时按 _fatalError 处理。
                _action = "close";
                return;
            }

            try
            {
                _sparkle = new SparkleUpdater(
                    _options.AppcastUrl,
                    new Ed25519Checker(SecurityMode.Strict, UpdateConstants.PublicKey),
                    _mainExe)
                {
                    UIFactory = null,
                    UserInteractionMode = UserInteractionMode.DownloadNoInstall,
                    // GitHub Release 资产会重定向到不带 .exe 扩展名的签名 URL；固定使用 appcast 中的文件名，
                    // 否则安装器拿到的文件没有扩展名，NetSparkle 不会按 .exe 构造安装命令。
                    CheckServerFileName = false,
                    RelaunchAfterUpdate = true,
                    RestartExecutablePath = _options.InstallDir,
                    RestartExecutableName = _mainExe
                };
                // 官方 JSON 配置只记录上次检查/跳过版本等状态；注册表在部分受限账户下不可写。
                // 状态与下载缓存优先放 %LOCALAPPDATA%，不可写时回退到程序自己的 data 目录。
                _stateDir = ResolveStateDirectory();
                _sparkle.Configuration = new JSONConfiguration(
                    new AssemblyDiagnosticsAccessor(_mainExe),
                    Path.Combine(_stateDir, UpdateConstants.StateFileName));
                _sparkle.TmpDownloadFilePath = Path.Combine(_stateDir, "downloads");

                _sparkle.UpdateDetected += OnUpdateDetected;
                _sparkle.DownloadStarted += OnDownloadStarted;
                _sparkle.DownloadMadeProgress += OnDownloadProgress;
                _sparkle.DownloadFinished += OnDownloadFinished;
                _sparkle.DownloadHadError += OnDownloadError;
                _sparkle.DownloadCanceled += OnDownloadCanceled;
                _sparkle.DownloadedFileIsCorrupt += OnDownloadCorrupt;
                _sparkle.InstallUpdateFailed += OnInstallFailed;
                _sparkle.InstallerProcessAboutToStart += OnInstallerProcessAboutToStart;
                _sparkle.CloseApplication += OnCloseApplication;
            }
            catch (Exception ex)
            {
                _fatalError = "更新组件初始化失败：" + ex.Message;
                UpdateLog.Error("initialize NetSparkleUpdater failed: " + ex);
                _sparkle = null;
                SetState(UiState.Error, "更新程序无法启动。", _fatalError, "关闭");
            }

        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (_installing && !_closingForInstall)
            {
                // 安装流程已开始（主程序可能已被关闭），此时用户点右上角关闭会中断安装。
                e.Cancel = true;
                UpdateLog.Warn("window close ignored while installing");
            }
        }

        private string GetCurrentVersion()
        {
            try
            {
                if (File.Exists(_mainExe))
                {
                    string v = FileVersionInfo.GetVersionInfo(_mainExe).FileVersion;
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
            }
            catch (Exception ex)
            {
                UpdateLog.Warn("read main exe version failed: " + ex.Message);
            }
            return "未知";
        }

        private string ResolveStateDirectory()
        {
            string[] candidates =
            {
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ReelIsle", "Update"),
                Path.Combine(_options.InstallDir, "data", Environment.UserName, "Update")
            };
            Exception lastError = null;
            foreach (string dir in candidates)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string probe = System.IO.Path.Combine(dir, ".write-test");
                    File.WriteAllText(probe, string.Empty);
                    File.Delete(probe);
                    UpdateLog.Info("update state directory: " + dir);
                    return dir;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    UpdateLog.Warn("update state directory unavailable: " + dir + " : " + ex.Message);
                }
            }
            throw new IOException("无法创建可写的更新状态目录", lastError);
        }

        /// <summary>由 App 调用：开始一次检查（此时手动模式的窗口已经显示）。</summary>
        public async void Begin()
        {
            if (_started) return;
            _started = true;
            if (!string.IsNullOrEmpty(_fatalError))
            {
                if (_options.Manual) ShowForUser(); else CloseQuietly();
                return;
            }

            try
            {
                SetState(UiState.Checking, "正在检查更新…", null, null);
                UpdateLog.Info("checking appcast " + _options.AppcastUrl + " (current " + GetCurrentVersion() + ")");
                UpdateInfo info = await _sparkle.CheckForUpdatesQuietly(true);
                UpdateLog.Info("check result: " + info.Status);

                if (info.Status == UpdateStatus.UpdateAvailable && info.Updates != null && info.Updates.Count > 0)
                {
                    _pendingItem = info.Updates[0];
                    UpdateLog.Info("update available: " + _pendingItem.Version + " size=" + _pendingItem.UpdateSize);
                    string latest = FormatDisplayVersion(_pendingItem.Version);
                    LatestVersionText.Text = "最新版本 " + latest;
                    LatestVersionText.Visibility = Visibility.Visible;
                    SetState(UiState.Available, "发现新版本 " + latest + "。", BuildUpdateDetail(), "立即下载", "download");
                    if (!IsVisible)
                    {
                        if (_options.Manual) ShowForUser(); else ShowQuietly();
                    }
                    if (_options.AutoDownload)
                    {
                        await StartDownloadAsync();
                    }
                }
                else if (info.Status == UpdateStatus.UpdateNotAvailable)
                {
                    if (_options.Manual)
                    {
                        SetState(UiState.UpToDate, "当前已是最新版本。", "你正在使用最新的正式版。", "关闭", "close");
                    }
                    else
                    {
                        CloseQuietly();
                    }
                }
                else
                {
                    UpdateLog.Warn("update check could not be completed: " + info.Status);
                    if (_options.Manual)
                    {
                        SetState(UiState.Error, "暂时无法检查更新。", "请确认网络可以访问 GitHub，稍后重试。", "重试", "recheck");
                    }
                    else
                    {
                        CloseQuietly();
                    }
                }
            }
            catch (Exception ex)
            {
                UpdateLog.Error("check failed: " + ex);
                if (_options.Manual)
                {
                    SetState(UiState.Error, "暂时无法检查更新。", "请确认网络可以访问 GitHub，稍后重试。", "重试", "recheck");
                }
                else
                {
                    CloseQuietly();
                }
            }
        }

        public void ShowForUser()
        {
            try
            {
                if (!IsVisible) Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                Topmost = true;
                Topmost = false;
                Focus();
            }
            catch (Exception ex)
            {
                UpdateLog.Warn("show updater window failed: " + ex.Message);
            }
        }

        /// <summary>自动检查发现更新时显示窗口，但不抢占当前焦点。</summary>
        private void ShowQuietly()
        {
            try
            {
                if (!IsVisible)
                {
                    ShowActivated = false;
                    Show();
                }
            }
            catch (Exception ex)
            {
                UpdateLog.Warn("show updater window quietly failed: " + ex.Message);
            }
        }

        private async Task RetryCheckAsync()
        {
            _pendingItem = null;
            _downloadPath = null;
            try
            {
                SetState(UiState.Checking, "正在检查更新…", null, null);
                UpdateInfo info = await _sparkle.CheckForUpdatesQuietly(true);
                UpdateLog.Info("retry check result: " + info.Status);
                if (info.Status == UpdateStatus.UpdateAvailable && info.Updates != null && info.Updates.Count > 0)
                {
                    _pendingItem = info.Updates[0];
                    string latest = FormatDisplayVersion(_pendingItem.Version);
                    LatestVersionText.Text = "最新版本 " + latest;
                    LatestVersionText.Visibility = Visibility.Visible;
                    SetState(UiState.Available, "发现新版本 " + latest + "。", BuildUpdateDetail(), "立即下载", "download");
                    if (_options.AutoDownload)
                    {
                        await StartDownloadAsync();
                    }
                }
                else if (info.Status == UpdateStatus.UpdateNotAvailable)
                {
                    SetState(UiState.UpToDate, "当前已是最新版本。", "你正在使用最新的正式版。", "关闭", "close");
                }
                else
                {
                    SetState(UiState.Error, "暂时无法检查更新。", "请确认网络可以访问 GitHub，稍后重试。", "重试", "recheck");
                }
            }
            catch (Exception ex)
            {
                UpdateLog.Error("retry check failed: " + ex);
                SetState(UiState.Error, "暂时无法检查更新。", "请确认网络可以访问 GitHub，稍后重试。", "重试", "recheck");
            }
        }

        private string BuildUpdateDetail()
        {
            if (_pendingItem == null) return null;
            string detail = "";
            if (_pendingItem.UpdateSize > 0)
            {
                detail += "更新包大小约 " + FormatSize(_pendingItem.UpdateSize) + "。";
            }
            detail += "更新包会从本项目 GitHub Release 携带 Ed25519 签名校验，校验通过后才允许安装。";
            return detail;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "未知";
            if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
            return (bytes / 1024.0).ToString("0") + " KB";
        }

        private static string FormatDisplayVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return version;
            Version parsed;
            if (!Version.TryParse(version.Trim(), out parsed)) return version.Trim();
            string display = parsed.Major + "." + parsed.Minor;
            if (parsed.Build > 0) display += "." + parsed.Build;
            if (parsed.Revision > 0) display += "." + parsed.Revision;
            return display;
        }

        private bool IsUiThread
        {
            get { return Dispatcher.CheckAccess(); }
        }

        private void RunOnUi(Action action)
        {
            if (IsUiThread) action();
            else Dispatcher.BeginInvoke(action);
        }

        private void OnUpdateDetected(object sender, UpdateDetectedEventArgs e)
        {
            // 由这里接管后续 UI/下载/安装，不让 NetSparkle 弹出它自带的英文界面。
            e.NextAction = NextUpdateAction.ProhibitUpdate;
            if (e.LatestVersion != null)
            {
                _pendingItem = e.LatestVersion;
            }
            UpdateLog.Info("UpdateDetected: " + (e.LatestVersion != null ? e.LatestVersion.Version : "(null)"));
        }

        private async Task StartDownloadAsync()
        {
            if (_pendingItem == null || _downloading) return;
            _downloading = true;
            _downloadPath = null;
            try
            {
                SetState(UiState.Downloading, "正在下载更新包…", null, null);
                ActivityBar.IsIndeterminate = true;
                ActivityBar.Visibility = Visibility.Visible;
                await _sparkle.InitAndBeginDownload(_pendingItem);
            }
            catch (Exception ex)
            {
                _downloading = false;
                UpdateLog.Error("start download failed: " + ex);
                ShowDownloadError(ex.Message);
            }
        }

        private void OnDownloadStarted(AppCastItem item, string path)
        {
            UpdateLog.Info("download started: " + (item != null ? item.Version : "?"));
            RunOnUi(() =>
            {
                _downloading = true;
                SetState(UiState.Downloading, "正在下载更新包…", null, "取消下载", "cancel");
                ActivityBar.IsIndeterminate = true;
                ActivityBar.Visibility = Visibility.Visible;
            });
        }

        private void OnDownloadProgress(object sender, AppCastItem item, ItemDownloadProgressEventArgs args)
        {
            RunOnUi(() =>
            {
                if (!_downloading) return;
                long total = args.TotalBytesToReceive;
                long received = args.BytesReceived;
                ActivityBar.Visibility = Visibility.Visible;
                if (total > 0)
                {
                    ActivityBar.IsIndeterminate = false;
                    double percent = Math.Max(0, Math.Min(100, received * 100.0 / total));
                    ActivityBar.Value = percent;
                    MessageText.Text = "正在下载更新包… " + percent.ToString("0") + "%";
                    DetailText.Text = "已下载 " + FormatSize(received) + " / " + FormatSize(total) + "。下载完成后会自动进行 Ed25519 签名校验。";
                }
                else
                {
                    ActivityBar.IsIndeterminate = true;
                    MessageText.Text = "正在下载更新包…";
                    DetailText.Text = "已下载 " + FormatSize(received) + "。下载完成后会自动进行签名校验。";
                }
            });
        }

        private void OnDownloadFinished(AppCastItem item, string path)
        {
            _downloading = false;
            _downloadPath = path;
            UpdateLog.Info("download finished and signature valid: " + path);
            RunOnUi(() =>
            {
                SetState(UiState.Ready,
                    "更新包已下载并通过签名校验。",
                    "点击「重启并安装」后，片屿 ReelIsle 会先退出，安装程序在原目录静默升级，完成后自动重新打开。你的影片库与数据不会被删除。",
                    "重启并安装", "install");
#if DEBUG
                if (Environment.GetEnvironmentVariable("REELISLE_UPDATER_TEST_AUTO_INSTALL") == "1")
                {
                    _ = InstallAsync();
                }
#endif
            });
        }

        private void OnDownloadError(AppCastItem item, string path, Exception exception)
        {
            _downloading = false;
            UpdateLog.Error("download failed: " + (exception != null ? exception.ToString() : "unknown"));
            RunOnUi(() => ShowDownloadError(exception != null ? exception.Message : "未知错误"));
        }

        private void OnDownloadCanceled(AppCastItem item, string path)
        {
            _downloading = false;
            UpdateLog.Info("download canceled by user");
            RunOnUi(() =>
            {
                if (_pendingItem != null)
                {
                    SetState(UiState.Available, "发现新版本 " + FormatDisplayVersion(_pendingItem.Version) + "。", BuildUpdateDetail(), "立即下载", "download");
                }
            });
        }

        private void OnDownloadCorrupt(AppCastItem item, string path)
        {
            _downloading = false;
            UpdateLog.Error("downloaded file is corrupt or signature invalid: " + path);
        }

        private void ShowDownloadError(string message)
        {
            SetState(UiState.Error,
                "更新包下载失败。",
                "请检查网络后点击「重试」。" + (string.IsNullOrWhiteSpace(message) ? "" : Environment.NewLine + message),
                "重试", "download");
        }

        private async void OnActionClicked()
        {
            if (!string.IsNullOrEmpty(_fatalError))
            {
                CloseQuietly();
                return;
            }
            switch (_action)
            {
                case "download":
                    await StartDownloadAsync();
                    break;
                case "install":
                    await InstallAsync();
                    break;
                case "cancel":
                    try { _sparkle.CancelFileDownload(); } catch (Exception ex) { UpdateLog.Warn("cancel download: " + ex.Message); }
                    break;
                case "recheck":
                    await RetryCheckAsync();
                    break;
                case "close":
                default:
                    CloseQuietly();
                    break;
            }
        }

        private async Task InstallAsync()
        {
            if (_installing || _pendingItem == null || string.IsNullOrWhiteSpace(_downloadPath))
            {
                return;
            }
            _installing = true;
            _installingFailedShown = false;
            SetState(UiState.Installing, "正在关闭主程序并准备安装…", "安装期间请不要关闭此窗口或断电。", null);

            bool mainClosed = await Task.Run(() => CloseMainApplication(_options.MainPid));
            if (!mainClosed)
            {
                _installing = false;
                UpdateLog.Warn("main application did not exit; install aborted before installer start");
                SetState(UiState.Error,
                    "主程序未能退出，安装已取消。",
                    "请先手动退出片屿 ReelIsle（包括托盘图标）后再点「重试安装」。",
                    "重试安装", "install");
                return;
            }

            try
            {
                string updateDir = _stateDir;
                Directory.CreateDirectory(updateDir);
                string logFile = System.IO.Path.Combine(updateDir, "install-" + SafeFileName(_pendingItem.Version) + ".log");
                string args = "/SILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"" + _options.InstallDir.TrimEnd('\\') + "\" /LOG=\"" + logFile + "\"";
                _sparkle.CustomInstallerArguments = args;
                UpdateLog.Info("running installer via NetSparkleUpdater, args=" + args);
                await _sparkle.InstallUpdate(_pendingItem, _downloadPath);
                if (!_closingForInstall)
                {
                    _installing = false;
                    if (!_installingFailedShown)
                    {
                        SetState(UiState.Error, "安装程序未能启动。", "请稍后重试，或前往 Releases 页面手动下载安装包。", "重试安装", "install");
                    }
                }
            }
            catch (Exception ex)
            {
                _installing = false;
                UpdateLog.Error("install failed: " + ex);
                SetState(UiState.Error, "安装程序未能启动。", ex.Message + Environment.NewLine + "请稍后重试，或前往 Releases 页面手动下载安装包。", "重试安装", "install");
            }
        }

        private bool OnInstallFailed(InstallUpdateFailureReason failureReason, string installPath)
        {
            _installing = false;
            _installingFailedShown = true;
            UpdateLog.Error("NetSparkleUpdater InstallUpdateFailed: " + failureReason + " path=" + installPath);
            RunOnUi(() =>
            {
                SetState(UiState.Error,
                    "安装程序未能启动（" + failureReason + "）。",
                    "请稍后重试，或前往 Releases 页面手动下载安装包。",
                    "重试安装", "install");
            });
            return true;
        }

        private bool OnInstallerProcessAboutToStart(Process process, string downloadFilePath)
        {
            _installerProcess = process;
            return process != null;
        }

        private void OnCloseApplication()
        {
            // NetSparkle 已生成等待本进程退出的批处理（随后运行 setup 并重新拉起主程序）。
            // 库在启动批处理失败的路径上仍会调用本事件；此时不能退出，否则安装未发生而主程序已关闭。
            if (_installerProcess == null)
            {
                UpdateLog.Error("installer process was not created; keeping updater open");
                return;
            }
            try
            {
                int installerPid = _installerProcess.Id;
                if (installerPid <= 0)
                {
                    UpdateLog.Error("installer process has no pid; keeping updater open");
                    return;
                }
                UpdateLog.Info("installer launcher process started: pid=" + installerPid);
            }
            catch (InvalidOperationException)
            {
                UpdateLog.Error("installer process failed to start; keeping updater open");
                return;
            }
            _closingForInstall = true;
            UpdateLog.Info("CloseApplication invoked; updater exiting so the installer can run");
            RunOnUi(CloseQuietly);
        }

        /// <summary>让主程序走正常关闭路径（保存配置、停止局域网服务），安装器才能替换被占用的 exe/dll。</summary>
        private bool CloseMainApplication(int pid)
        {
            if (pid <= 0)
            {
                UpdateLog.Info("no main pid supplied; assuming main application is not running");
                return true;
            }
            bool signalled = false;
            string closeEventName = "Local\\ReelIsle.Update.Close." + pid;
            try
            {
                using (EventWaitHandle closeEvent = EventWaitHandle.OpenExisting(closeEventName))
                {
                    signalled = closeEvent.Set();
                    UpdateLog.Info("signalled graceful close event " + closeEventName + ": " + signalled);
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                UpdateLog.Warn("graceful close event not found; falling back to CloseMainWindow");
            }
            catch (Exception ex)
            {
                UpdateLog.Warn("graceful close event failed: " + ex.Message);
            }

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    p.Refresh();
                    if (p.HasExited)
                    {
                        UpdateLog.Info("main process already exited: " + pid);
                        return true;
                    }
                    if (!signalled)
                    {
                        UpdateLog.Info("asking main process " + pid + " to close via CloseMainWindow");
                        bool sent = p.CloseMainWindow();
                        if (!sent)
                        {
                            UpdateLog.Warn("CloseMainWindow returned false for pid " + pid);
                            return false;
                        }
                    }
                    if (!p.WaitForExit(25000))
                    {
                        UpdateLog.Warn("main process did not exit within 25s: " + pid);
                        return false;
                    }
                    UpdateLog.Info("main process exited: " + pid);
                    return true;
                }
            }
            catch (ArgumentException)
            {
                // 进程已经不存在。
                return true;
            }
            catch (Exception ex)
            {
                UpdateLog.Error("failed to close main process " + pid + ": " + ex);
                return false;
            }
        }

        private static string SafeFileName(string value)
        {
            if (string.IsNullOrEmpty(value)) return "unknown";
            foreach (char c in System.IO.Path.GetInvalidFileNameChars())
            {
                value = value.Replace(c, '_');
            }
            return value;
        }

        private void SetState(UiState state, string message, string detail, string actionText, string actionKind = null)
        {
            if (!IsUiThread)
            {
                Dispatcher.BeginInvoke(new Action(() => SetState(state, message, detail, actionText, actionKind)));
                return;
            }
            MessageText.Text = message ?? "";
            DetailText.Text = detail ?? "";
            DetailText.Visibility = string.IsNullOrEmpty(detail) ? Visibility.Collapsed : Visibility.Visible;

            ActivityBar.Visibility = Visibility.Collapsed;
            ActivityBar.IsIndeterminate = false;
            ActivityBar.Value = 0;

            ActionButton.Visibility = string.IsNullOrEmpty(actionText) ? Visibility.Collapsed : Visibility.Visible;
            ActionButton.Content = actionText ?? "";
            ActionButton.IsEnabled = !_installing && !string.IsNullOrEmpty(actionText);
            _action = actionKind ?? "close";

            switch (state)
            {
                case UiState.Checking:
                    ActivityBar.Visibility = Visibility.Visible;
                    ActivityBar.IsIndeterminate = true;
                    IfAction("checking", null);
                    break;
                case UiState.UpToDate:
                    IfAction(null, null);
                    break;
                case UiState.Available:
                    IfAction("稍后", "later");
                    break;
                case UiState.Downloading:
                    ActivityBar.Visibility = Visibility.Visible;
                    ActivityBar.IsIndeterminate = true;
                    IfAction("取消下载", "cancel");
                    break;
                case UiState.Ready:
                    IfAction("稍后", "later");
                    break;
                case UiState.Installing:
                    LaterButton.Visibility = Visibility.Collapsed;
                    ReleasePageButton.IsEnabled = false;
                    break;
                case UiState.Error:
                    if (string.Equals(actionText, "关闭", StringComparison.Ordinal))
                    {
                        IfAction(null, null);
                    }
                    else
                    {
                        IfAction("关闭", "close");
                    }
                    break;
            }

            switch (state)
            {
                case UiState.Checking:
                case UiState.Downloading:
                case UiState.Installing:
                    LaterButton.Visibility = Visibility.Collapsed;
                    ReleasePageButton.IsEnabled = false;
                    break;
                case UiState.Available:
                case UiState.Ready:
                case UiState.Error:
                case UiState.UpToDate:
                    ReleasePageButton.IsEnabled = true;
                    if (state == UiState.UpToDate) LaterButton.Visibility = Visibility.Collapsed;
                    break;
            }

        }

        private void IfAction(string laterText, string laterKind)
        {
            LaterButton.Content = laterText ?? "";
            LaterButton.Visibility = string.IsNullOrEmpty(laterText) ? Visibility.Collapsed : Visibility.Visible;
            LaterButton.IsEnabled = !_installing;
        }

        private void Action_Click(object sender, RoutedEventArgs e)
        {
            OnActionClicked();
        }

        private void Later_Click(object sender, RoutedEventArgs e)
        {
            if (_installing) return;
            if (_downloading)
            {
                try { _sparkle.CancelFileDownload(); } catch { }
            }
            CloseQuietly();
        }

        private void ReleasePage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(UpdateConstants.ReleasesPageUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                UpdateLog.Warn("open releases page failed: " + ex.Message);
            }
        }

        private void CloseQuietly()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            try
            {
                Application.Current.Shutdown(0);
            }
            catch
            {
                Environment.Exit(0);
            }
        }
    }
}
