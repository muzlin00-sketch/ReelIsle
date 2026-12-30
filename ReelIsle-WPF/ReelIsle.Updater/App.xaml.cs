using System;
using System.Threading;
using System.Windows;

namespace ReelIsle.Updater
{
    /// <summary>
    /// 更新助手入口。它是一个独立的小进程：主程序运行（占用 exe/dll）时无法覆盖自己，
    /// 所以检查更新、下载、以及调用安装器都由这里完成，安装前先让主程序正常退出。
    /// </summary>
    public partial class App : Application
    {
        internal static UpdaterOptions Options { get; private set; }

        private Mutex _instanceMutex;
        private EventWaitHandle _showEvent;
        private MainWindow _window;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            Options = UpdaterOptions.Parse(e.Args);
            UpdateLog.Init(Options.LogPath);
            UpdateLog.Info("==== ReelIsle.Updater start (manual=" + Options.Manual + ", silent=" + Options.Silent + ") ====");

            DispatcherUnhandledException += (sender, args) =>
            {
                UpdateLog.Error("dispatcher exception: " + args.Exception);
                args.Handled = true;
                Shutdown(1);
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                UpdateLog.Error("unhandled exception: " + args.ExceptionObject);
            };

            bool createdNew;
            _instanceMutex = new Mutex(true, @"Local\ReelIsle.UpdateAgent", out createdNew);
            if (!createdNew)
            {
                // 已有助手实例：让它把窗口带到前面，本次直接退出。
                try
                {
                    using (EventWaitHandle existing = EventWaitHandle.OpenExisting(@"Local\ReelIsle.UpdateAgent.Show"))
                    {
                        existing.Set();
                    }
                }
                catch (Exception ex)
                {
                    UpdateLog.Info("existing updater instance could not be signalled: " + ex.Message);
                }
                Shutdown(0);
                return;
            }

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ReelIsle.UpdateAgent.Show");
            ThreadPool.RegisterWaitForSingleObject(_showEvent,
                (state, timedOut) => Dispatcher.BeginInvoke(new Action(ActivateWindow)),
                null, Timeout.Infinite, false);

            _window = new MainWindow(Options);
            if (Options.Manual)
            {
                _window.ShowForUser();
            }
            _window.Begin();
        }

        private void ActivateWindow()
        {
            if (_window != null)
            {
                _window.ShowForUser();
            }
        }
    }
}
