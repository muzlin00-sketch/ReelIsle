
using ReelIsle.Entity;
using SuperControls.Style;
using SuperControls.Style.Windows;
using ReelIsle.Common;
using ReelIsle.Core.ORM.Wrapper;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using static ReelIsle.App;
using static ReelIsle.MapperManager;

namespace ReelIsle
{
    /// <summary>
    /// Window_DataBase.xaml 的交互逻辑
    /// </summary>
    public partial class Window_DataBase : BaseWindow
    {
        #region "事件"
        public Action OnDataChanged;
        #endregion

        #region "属性"


        private Main Main { get; set; }

        private bool _Running = false;

        public bool Running {
            get { return _Running; }

            set {
                _Running = value;
                RaisePropertyChanged();
            }
        }
        private int _RunProgress;

        public int RunProgress {
            get { return _RunProgress; }

            set {
                _RunProgress = value;
                RaisePropertyChanged();
            }
        }


        #endregion

        public Window_DataBase()
        {
            InitializeComponent();
            Init();
        }

        public void Init()
        {
            Log("初始化");
            this.DataContext = this;
            Main = ReelIsle.Core.WPF.WindowHelper.GetWindowByName("Main", App.Current.Windows) as Main;
            Log("初始化完成");
        }

        private void Log(string text)
        {
            Logger.Debug(text);
            App.Current.Dispatcher.Invoke(() => {
                logTextBox.AppendText(text + Environment.NewLine);
                logTextBox.ScrollToEnd();
            });
        }

        public void ClearLog()
        {
            logTextBox.Clear();
        }


        private async void DeleteNotExistVideo(object sender, RoutedEventArgs e)
        {
            if (Main.IsTaskRunning()) {
                MessageNotify.Error(LangManager.GetValueByKey("NeedToClearTask"));
                return;
            }
            Log("开始执行任务：【删除库中不存在的影片】");

            Running = true;
            RunProgress = 0;

            await Task.Run(async () => {
                List<string> toDelete = new List<string>();
                SelectWrapper<MetaData> wrapper = new SelectWrapper<MetaData>();
                wrapper.Select("DataID", "Path").Eq("DBId", ConfigManager.Main.CurrentDBId).Eq("DataType", 0);
                List<MetaData> metaDatas = metaDataMapper.SelectList(wrapper);
                if (metaDatas?.Count <= 0) {
                    Running = false;
                    return;
                }

                Log("开始检查文件是否存在");
                int totalCount = metaDatas.Count;
                for (int i = 0; i < totalCount; i++) {
                    MetaData data = metaDatas[i];
                    if (!File.Exists(data.Path))
                        toDelete.Add(data.DataID.ToString());

                    RunProgress = (int)((double)i / (double)totalCount * 100);
                }
                Log($"需要删除的数目：{toDelete.Count}");
                if (toDelete.Count <= 0) {
                    Dispatcher.Invoke(() => {
                        MessageNotify.Info(LangManager.GetValueByKey("AllDataExistsNoOperation"));
                    });
                    Running = false;
                    return;
                }
                bool confirm = false;
                await Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)delegate {
                    confirm = (bool)new MsgBox($"{LangManager.GetValueByKey("IsToDeleteFromLibrary")} {toDelete.Count} {LangManager.GetValueByKey("VideoNotExists")}")
                       .ShowDialog(this);
                });

                if (confirm) {
                    try {
                        Log($"开始删除 {toDelete.Count} 个信息");
                        videoMapper.deleteVideoByIds(toDelete);
                        await Task.Delay(5000); // todo 删除不存在的信息
                        OnDataChanged?.Invoke();
                    } catch (Exception ex) {
                        Log(ex.Message);
                    }
                }
                Running = false;
                Log($"删除完成");
            });
        }
        private async void DeleteNotInScanPath(object sender, RoutedEventArgs e)
        {
            if (Main.IsTaskRunning()) {
                MessageNotify.Error(LangManager.GetValueByKey("NeedToClearTask"));
                return;
            }

            string scanPath = Main.vieModel.CurrentAppDataBase.ScanPath;
            if (string.IsNullOrEmpty(scanPath)) {
                MessageNotify.Error(LangManager.GetValueByKey("LibraryNotSetPath"));
                return;
            }

            List<string> scanPaths = ReelIsle.Common.JsonUtils.TryDeserializeObject<List<string>>(scanPath).Where(arg => !string.IsNullOrEmpty(arg)).ToList();
            if (scanPaths == null || scanPaths.Count <= 0) {
                MessageNotify.Error(LangManager.GetValueByKey("LibraryNotSetPath"));
                return;
            }

            // 规范化扫描目录（去引号、补全分隔符、忽略大小写），后面的判断全部基于它
            string[] normalizedScanPaths = NormalizeScanDirs(scanPaths);
            if (normalizedScanPaths.Length == 0) {
                // 守卫：扫描目录全为空串时同样视为"未设置路径"。
                // 绝不能在这种状态下跑下去——空目录列表会让"所有目录都不包含"永远成立，一次删掉全库。
                MessageNotify.Error(LangManager.GetValueByKey("LibraryNotSetPath"));
                return;
            }

            Running = true;
            RunProgress = 0;
            Log("开始执行任务：【删除不位于启动时扫描】目录中的影片");
            await Task.Run(async () => {
                List<string> toDelete = new List<string>();
                SelectWrapper<MetaData> wrapper = new SelectWrapper<MetaData>();
                wrapper.Select("DataID", "Path").Eq("DBId", ConfigManager.Main.CurrentDBId).Eq("DataType", 0);
                List<MetaData> metaDatas = metaDataMapper.SelectList(wrapper);
                if (metaDatas?.Count <= 0) {
                    Running = false;
                    return;
                }

                int totalCount = metaDatas.Count;
                // 确认框里列出前几条将被删除的路径样例，让用户能一眼看出是不是误判（只报数量看不出来）
                const int SAMPLE_LIMIT = 5;
                List<string> samples = new List<string>();
                for (int i = 0; i < totalCount; i++) {
                    MetaData data = metaDatas[i];
                    string path = data.Path;
                    if (string.IsNullOrEmpty(path)) {
                        toDelete.Add(data.DataID.ToString());
                        if (samples.Count < SAMPLE_LIMIT) samples.Add("(空路径)");
                        continue;
                    }

                    // AND 语义：所有扫描目录都不包含该路径时，才算"不在扫描目录中"
                    if (IsOutsideAllScanDirs(path, normalizedScanPaths)) {
                        toDelete.Add(data.DataID.ToString());
                        if (samples.Count < SAMPLE_LIMIT) samples.Add(path);
                    }
                    RunProgress = (int)((double)i / (double)totalCount * 100);
                }
                Log($"需要删除的数目：{toDelete.Count}");
                if (toDelete.Count <= 0) {
                    Dispatcher.Invoke(() => {
                        MessageNotify.Info(LangManager.GetValueByKey("AllDataExistsNoOperation"));
                    });
                    Running = false;
                    return;
                }
                bool confirm = false;
                // 样例逐行列出，最多 SAMPLE_LIMIT 条
                string sampleText = samples.Count > 0
                    ? Environment.NewLine + string.Join(Environment.NewLine, samples.Select(arg => "  " + arg))
                    : string.Empty;
                await Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)delegate {
                    confirm = (bool)new MsgBox($"{LangManager.GetValueByKey("IsToDeleteFromLibrary")} {toDelete.Count} {LangManager.GetValueByKey("VideoNotInScanStatupDir")}{sampleText}")
                         .ShowDialog(this);
                });

                if (confirm) {
                    try {
                        Log($"开始删除 {toDelete.Count} 个信息");
                        videoMapper.deleteVideoByIds(toDelete);
                        await Task.Delay(5000); // todo 删除不位于库关联目录
                        OnDataChanged?.Invoke();
                    } catch (Exception ex) {
                        Log(ex.Message);
                    }
                }

                Running = false;
                Log($"删除完成");
            });
        }

        private void ExportToNFO(object sender, RoutedEventArgs e)
        {
            if (Main.IsTaskRunning()) {
                MessageNotify.Error(LangManager.GetValueByKey("NeedToClearTask"));
                return;
            }
        }

        #region "扫描目录前缀比较"

        /// <summary>
        /// 规范化单个扫描目录，供目录前缀比较：
        /// <list type="bullet">
        /// <item>去掉粘贴时带的空白与引号；</item>
        /// <item>统一分隔符（<c>/</c> → <c>\</c>），并用 <see cref="Path.GetFullPath(string)"/> 消掉 <c>.</c> 与重复分隔符；</item>
        /// <item>末尾补一个分隔符——这是防"前缀误判"的关键：<c>D:\a\b</c> 必须规范成 <c>D:\a\b\</c>，
        /// 否则 <c>D:\a\bc\x.mp4</c> 会被误判成在 <c>D:\a\b</c> 里面；</item>
        /// <item>大小写不在这里处理，由比较时用 <see cref="StringComparison.OrdinalIgnoreCase"/> 忽略。</item>
        /// </list>
        /// 非法路径原样（仅统一分隔符）参与比较；返回空串表示该目录无效。
        /// </summary>
        private static string NormalizeDirPrefix(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return string.Empty;

            string normalized = dir.Trim().Trim('"')
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (normalized.Length == 0)
                return string.Empty;
            try {
                normalized = Path.GetFullPath(normalized);
            } catch {
                // 非法路径（如含通配符）保持原样
            }
            if (!normalized.EndsWith(Path.DirectorySeparatorChar.ToString()))
                normalized += Path.DirectorySeparatorChar;
            return normalized;
        }

        /// <summary>规范化扫描目录列表：逐个规范化、丢弃空项、忽略大小写去重。</summary>
        private static string[] NormalizeScanDirs(IEnumerable<string> scanDirs)
        {
            if (scanDirs == null)
                return new string[0];
            return scanDirs
                .Select(NormalizeDirPrefix)
                .Where(arg => arg.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>规范化影片路径：与目录前缀比较相关的部分做同样处理（分隔符、<c>.</c>、多余分隔符）。</summary>
        private static string NormalizeFilePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            string normalized = path.Trim().Trim('"')
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            try {
                normalized = Path.GetFullPath(normalized);
            } catch {
                // 非法路径保持原样
            }
            return normalized;
        }

        /// <summary>
        /// 判断影片路径是否在<b>所有</b>扫描目录之外（AND 语义）：
        /// 只有"每个扫描目录都不包含它"才返回 true；命中任意一个目录前缀即返回 false（保留）。
        /// <para>
        /// 空目录列表一律返回 false（不做判定），防止"所有目录都不包含"恒成立把全库判为待删。
        /// 路径比较忽略大小写，且比较的是带尾部分隔符的目录前缀。
        /// </para>
        /// </summary>
        private static bool IsOutsideAllScanDirs(string path, string[] normalizedDirs)
        {
            if (normalizedDirs == null || normalizedDirs.Length == 0)
                return false;

            string normalizedPath = NormalizeFilePath(path);
            if (normalizedPath.Length == 0)
                return true;

            foreach (string dir in normalizedDirs) {
                if (normalizedPath.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        #endregion
    }
}
