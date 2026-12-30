using ReelIsle.Core.Global;
using ReelIsle.Core.Legacy;
using ReelIsle.Core.Tasks;
using SuperControls.Style.Windows;
using ReelIsle.Common;
using System;
using System.Threading;
using System.Windows;
using SuperControls.Style;
using System.Text;
using System.Windows.Interop;
using ReelIsle.Windows;
#if DEBUG
#else
using System.Diagnostics;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
#endif

namespace ReelIsle
{
    /// <summary>
    /// App.xaml 的交互逻辑
    /// </summary>
    public partial class App : Application
    {
        public static ReelIsle.Core.Logs.Logger Logger { get; private set; }
        public static ScreenShotManager ScreenShotManager { get; private set; }
        public static ScanManager ScanManager { get; private set; }
        public static DownloadManager DownloadManager { get; private set; }

        /// <summary>
        /// 局域网服务，供平板端访问影片库；未启用时为 null。
        /// </summary>
        public static ReelIsle.Core.Lan.LanServer LanServer { get; set; }


        public EventWaitHandle ProgramStarted { get; set; }

        static App()
        {
            Init();
        }

        public static void Init()
        {
            // 旧版 Jvedio → 片屿 ReelIsle 的首次数据导入必须最先执行：
            // 只依赖 BaseDirectory，不碰 PathManager / Logger / SqlManager 的静态初始化，
            // 保证在 data\<用户>\app_datas.sqlite（空库）被创建之前完成或明确拦截。
            LegacyImportResult legacyImport = LegacyDataImporter.RunBeforeStartup();

            // 早期绑定必须放在最前面（App 静态构造的第一段代码）：
            // 只读 data\<用户>\lan_early.json + bind 端口，不碰配置/数据库/WPF 资源，
            // 让「网页打不开」的窗口从约 9 秒缩短到装配件之前。
            // 读不到缓存就返回 null，初始化完成后仍走原来的启动路径。
            ReelIsle.Core.Lan.LanServer earlyServer = null;
            string earlyBindError = null;
            try {
                earlyServer = ReelIsle.Core.Lan.LanServer.TryStartEarly(out earlyBindError);
            } catch (Exception ex) {
                // 早期绑定自身的任何异常都不许影响启动
                earlyBindError = ex.Message;
            }

            Logger = ReelIsle.Core.Logs.Logger.Instance;

            if (legacyImport != null && legacyImport.Status != "no-legacy" && legacyImport.Status != "already-initialized")
                Logger.Info($"[legacy-import] status={legacyImport.Status} log={legacyImport.LogPath}");

            if (earlyServer != null) {
                LanServer = earlyServer;
                Logger.Info($"[lan] early bind on {earlyServer.Port} (warming)");
            } else if (!string.IsNullOrEmpty(earlyBindError)) {
                Logger.Warn($"[lan] early bind failed: {earlyBindError}");
            }

            // SafeAsync 在跨平台层，不能直接引用 App.Logger，这里注入桌面端的记录方式
            ReelIsle.Core.Utils.SafeAsync.ErrorHandler = (ex) => Logger?.Error(ex);

            ScreenShotManager = ScreenShotManager.CreateInstance();
            ScanManager = ScanManager.CreateInstance();
            DownloadManager = DownloadManager.CreateInstance();


            Window_ErrorMsg.OnFeedBack += () => {
                ReelIsle.Common.FileHelper.TryOpenUrl(UrlManager.FeedBackUrl);
            };
            Window_ErrorMsg.OnLog += (str) => {
                Logger.Info(str);
            };

        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // 注意：旧数据导入被拦截（Blocked）时不能在 OnStartup 里直接 ShowDialog/Shutdown——
            // 此时 WPF 还没进入正常的消息循环，关闭对话框后 Shutdown 会触发原生访问冲突。
            // 这里照常进入启动窗口，由 WindowStartUp.Window_Loaded 在任何建目录/建库之前
            // 检测 LegacyDataImporter.Result.Blocked：提示用户并 Application.Current.Shutdown(2)。
            SuperControls.Style.Handler.LogHandler.Logger = new ReelIsle.Core.Logs.SuperUtilsLogBridge(Logger);

            Logger.Info(Environment.NewLine);
            Logger.Info("========== 片屿 ReelIsle ==========");
            Logger.Info(Environment.NewLine);

            Logger.Info($"app init, version: {App.GetLocalVersion(false)}");
            Logger.Info($"display version: {App.GetLocalVersion()}");
            Logger.Info($"release date: {ConfigManager.RELEASE_DATE}");

            // 更新助手安装前通过本机命名事件请求主程序正常退出；启动早期就创建，覆盖启动窗口里的手动检查。
            ReelIsle.Upgrade.UpgradeHelper.EnsureCloseListener();

#if DEBUG
#else
            bool createNew;
            ProgramStarted = new EventWaitHandle(false, EventResetMode.AutoReset, "ReelIsle", out createNew);
            if (!createNew) {
                //new MsgBox($"ReelIsle {LangManager.GetValueByKey("Running")}").ShowDialog();
                //App.Current.Shutdown();
                //Environment.Exit(0);

                var current = Process.GetCurrentProcess();
                Process[] processes = Process.GetProcessesByName(current.ProcessName);
                //new MsgBox($"找到数目：{processes.Length}, ProcessName： {current.ProcessName}, id: {current.Id}").ShowDialog();

                Process runningProcess = null;
                for (int i = 0; i < processes.Length; i++) {
                    if (processes[i].Id != current.Id) {
                        runningProcess = processes[i];
                        break;
                    }
                }
                if (runningProcess != null) {
                    //new MsgBox($"找到运行中的任务：{runningProcess.Id}").ShowDialog();
                    IntPtr hWnd = IntPtr.Zero;
                    hWnd = runningProcess.MainWindowHandle;

                    // todo 最小化到任务栏后，无法打开窗体
                    Logger.Info($"send to {runningProcess.Id} with data: {Win32Helper.WIN_CUSTOM_MSG_OPEN_WINDOW}");
                    Win32Helper.SendArgs(hWnd, Win32Helper.WIN_CUSTOM_MSG_OPEN_WINDOW);
                }
                Shutdown();
            }

            // UI线程未捕获异常处理事件
            this.DispatcherUnhandledException += new DispatcherUnhandledExceptionEventHandler(Window_ErrorMsg.App_DispatcherUnhandledException);

            // Task线程内未捕获异常处理事件
            TaskScheduler.UnobservedTaskException += Window_ErrorMsg.TaskScheduler_UnobservedTaskException;

            // 非UI线程未捕获异常处理事件
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(Window_ErrorMsg.CurrentDomain_UnhandledException);

#endif
            base.OnStartup(e);
        }



        protected override void OnExit(ExitEventArgs e)
        {
            Logger.Info($"exit: code={e.ApplicationExitCode}");
            ConfigManager.SaveAll();

            Logger.Info(Environment.NewLine);
            Logger.Info("==== goodbye ====");
            Logger.Info(Environment.NewLine);

            base.OnExit(e);
        }


        public static void ShowAbout()
        {
            Dialog_About about = new Dialog_About();
            about.AppName = "片屿 ReelIsle";
            about.AppSubName = "本地视频管理软件 · 基于 Jvedio";
            about.Version = GetLocalVersion();
            about.ReleaseDate = ConfigManager.RELEASE_DATE;
            // 上游作者与 GPL 归属保留；本项目是 GPL-3.0 修改版
            about.Author = "Chao（Jvedio 上游作者）· 片屿 ReelIsle 维护者";
            about.License = "GPL-3.0";
            about.GithubUrl = UrlManager.ProjectUrl;
            about.WebUrl = UrlManager.WebPage;
            about.JoinGroupUrl = UrlManager.ProjectUrl;
            about.Image =
                ReelIsle.Core.Media.ImageHelper.ImageFromUri("pack://application:,,,/Resources/Picture/ReelIsle.png");
            about.ShowDialog();
        }


        public static string GetLocalVersion(bool format = true)
        {
            Version version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            if (!format)
                return version.ToString();
            // 四段版本号（如 2026.12.1.0）对用户展示为日历版本（如 2026.12.1）：
            // 修订号为 0 去掉第四段，构建号也为 0 再去掉第三段；非零段一律保留。
            string local = version.Major + "." + version.Minor;
            if (version.Build > 0)
                local += "." + version.Build;
            if (version.Revision > 0)
                local += "." + version.Revision;
            return local;
        }

    }
}
