using ReelIsle.Core.Config;
using ReelIsle.Core.DataBase;
using ReelIsle.Core.Enums;
using ReelIsle.Core.Exceptions;
using ReelIsle.Core.Global;
using ReelIsle.Core.Plugins.Crawler;
using ReelIsle.Core.Scan;
using ReelIsle.Entity;
using ReelIsle.Entity.CommonSQL;
using ReelIsle.Upgrade;
using ReelIsle.ViewModel;
using ReelIsle.Windows;
using SuperControls.Style;
using SuperControls.Style.CSFile.Interfaces;
using SuperControls.Style.Windows;
using ReelIsle.Common;
using ReelIsle.Core.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static ReelIsle.App;
using static ReelIsle.Core.Global.PathManager;
using static ReelIsle.MapperManager;
using static ReelIsle.Core.WPF.WindowHelper;

namespace ReelIsle
{
    public partial class WindowStartUp : BaseWindow, IBaseWindow
    {
        /// <summary>
        /// 日志保存期限
        /// </summary>
        private const int CLEAR_LOG_DAY = -10;

        /// <summary>
        /// 备份文件期限
        /// </summary>
        private const int CLEAR_BACKUP_DAY = -30;

        /// <summary>
        /// 标题栏高度
        /// </summary>
        private const int DEFAULT_TITLE_HEIGHT = 30;

        #region "属性"

        private CancellationTokenSource cts { get; set; }
        private CancellationToken ct { get; set; }
        private VieModel_StartUp vieModel { get; set; }

        private ScanTask ScanTask { get; set; }

        private bool EnteringDataBase { get; set; }

        private bool CancelScanTask { get; set; }

        #endregion

        public WindowStartUp()
        {
            InitializeComponent();
            Init();
        }


        public void Init()
        {
            this.Width = SystemParameters.PrimaryScreenWidth * 2 / 3;
            this.Height = SystemParameters.PrimaryScreenHeight * 2 / 3;

            cts = new CancellationTokenSource();
            cts.Token.Register(() => Logger.Warn("cancel task"));
            ct = cts.Token;
        }

        public void Dispose()
        {
            if (ConfigManager.StartUp == null)
                return;
            ConfigManager.StartUp.Tile = vieModel.Tile;
            ConfigManager.StartUp.ShowHideItem = vieModel.ShowHideItem;
            ConfigManager.StartUp.SideIdx = vieModel.CurrentSideIdx;

            ConfigManager.StartUp.Sort = vieModel.Sort;
            ConfigManager.StartUp.SortType =
                string.IsNullOrEmpty(vieModel.SortType) ? LangManager.GetValueByKey("Title") : vieModel.SortType;
            ConfigManager.StartUp.Save();

            Main main = GetWindowByName("Main", App.Current.Windows) as Main;
            if (main != null && !main.IsActive && !EnteringDataBase) {
                ConfigManager.SaveAll();
                Application.Current.Shutdown();
            }
        }

        public void InitContext()
        {
            vieModel = new VieModel_StartUp();
            this.DataContext = vieModel;

            List<RadioButton> radioButtons = SidePanel.Children.OfType<RadioButton>().ToList();
            for (int i = 0; i < radioButtons.Count; i++) {
                if (i == vieModel.CurrentSideIdx)
                    radioButtons[i].IsChecked = true;
                else
                    radioButtons[i].IsChecked = false;
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // ************************************
            // ************* 以下顺序不可移动 ******
            // ************************************
            // 旧数据导入被前置条件拦截（旧版仍在运行 / 空间不足 / 校验失败）时，必须在
            // EnsureFileExists/InitMapper 之前停下：不建新库、不进入主界面，明确告知原因。
            var legacyImport = ReelIsle.Core.Legacy.LegacyDataImporter.Result;
            if (legacyImport != null && legacyImport.Blocked) {
                try {
                    Logger.Warn($"[legacy-import] blocked at startup: {legacyImport.Status} log={legacyImport.LogPath}");
                } catch {
                }
                try {
                    System.Windows.MessageBox.Show(
                        legacyImport.Message ?? "旧版数据导入未完成，已停止启动。",
                        "片屿 ReelIsle",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                } catch {
                }
                // WPF 的 Shutdown(2) 在这个启动阶段不能保证把进程退出码传出去（实测为 -1）；
                // 这里尚未打开任何数据库，直接以确定的退出码 2 结束进程，便于用户/脚本区分「被迁移前置条件拦截」。
                Environment.Exit(2);
                return;
            }
            try {
                EnsureFileExists();
                EnsureDirExists();

                if (!InitMapper()) // 初始化数据库；失败已提示并退出，不能再往下跑
                    return;
                ConfigManager.Init(() => SetLang()); // 从数据库加载应用配置

                await MoveOldFiles();
                InitAppData();
                DeleteDirs();
                await BackupData();
                await MovePlugins();
                await DeletePlugins();
                CrawlerManager.Init(true);
                ConfigManager.ServerConfig.Read();

                InitContext();
                UtilsManager.OnUtilSettingChange(); // 初始化 SuperUtils 的配置
                InitFirstRun();
                InitMainWindow();
                InitBinding();
                NotifyLegacyImport();
            } catch (Exception ex) {
                // 启动失败必须让用户看见，而不是静默崩溃
                Logger.Error(ex);
                MessageNotify.Error($"启动失败：{ex.Message}");
            }
        }

        private void InitMainWindow()
        {
            Main.CurrentDataType = (DataType)ConfigManager.StartUp.SideIdx;
            if (!Main.ClickGoBackToStartUp && ConfigManager.Settings.OpenDataBaseDefault) {
                tabControl.SelectedIndex = 0;
                LoadDataBase();
            } else {
                tabControl.SelectedIndex = 1;
                vieModel.Loading = false;
            }
        }

        private void InitBinding()
        {

        }

        /// <summary>
        /// 本次启动刚完成「旧版 Jvedio → 片屿 ReelIsle」数据导入时，把结果（文件数/体积、
        /// 旧版未被改动、不会自动同步）明确告诉用户。只在真正导入的那次启动弹一次。
        /// </summary>
        private void NotifyLegacyImport()
        {
            try {
                var import = ReelIsle.Core.Legacy.LegacyDataImporter.Result;
                if (import != null && import.Status == "imported" && !string.IsNullOrEmpty(import.Summary)) {
                    MsgBox.Show(import.Summary);
                }
            } catch (Exception ex) {
                Logger.Warn("notify legacy import failed: " + ex.Message);
            }
        }


        private void InitFirstRun()
        {
#if DEBUG
            //ConfigManager.Main.FirstRun = true;
#endif
            if (ConfigManager.Main.FirstRun) {
                Dialog_SetSkinLang skinLang = new Dialog_SetSkinLang();
                skinLang.SetThemeConfig(ConfigManager.ThemeConfig.ThemeIndex,
                    ConfigManager.ThemeConfig.ThemeID);
                skinLang.InitThemes();
                Dialog_SetSkinLang.OnLangChanged += (lang) => {
                    ReelIsle.Core.Lang.LangManager.SetLang(lang);
                    ConfigManager.Settings.CurrentLanguage = lang;
                    ConfigManager.Settings.Save();
                };
                Dialog_SetSkinLang.OnThemeChanged += (ThemeIdx, ThemeID) => {
                    ConfigManager.ThemeConfig.ThemeIndex = ThemeIdx;
                    ConfigManager.ThemeConfig.ThemeID = ThemeID;
                    ConfigManager.ThemeConfig.Save();
                };
                skinLang.ShowDialog(this);
            }
        }



        /// <summary>
        /// 初始化数据库连接。
        /// <para>
        /// <b>失败必须退出</b>：半初始化的 DB 会让之后所有读写莫名其妙地失败，
        /// 用户看到的是「软件能开、点什么都没反应」，比直接报错退出更难排查。
        /// </para>
        /// <para>
        /// <b>首次启动建库是正常场景，不能被误杀</b>：库文件不存在时
        /// <c>MapperManager.Init()</c> 会建库建表（<c>CreateTable</c> 对已存在的表跳过，
        /// 补列语句走 <c>TryExecuteNonQuery</c>，都允许失败），成功时照常返回 true。
        /// 所以只有「抛异常」或「返回 false」才算真失败；库文件是否存在只用来区分提示文案：
        /// 不存在 → 首次建库失败（多半是 data 目录写不进去）；
        /// 已存在 → 老库打不开（占用、损坏、权限）。
        /// </para>
        /// </summary>
        /// <returns>初始化成功返回 true；失败已提示并触发退出，调用方应直接 return。</returns>
        private bool InitMapper()
        {
            bool dbExistsBeforeInit = false;
            try {
                dbExistsBeforeInit = File.Exists(SqlManager.DEFAULT_SQLITE_PATH);
            } catch {
                // 只用于区分提示文案，探测失败按「非首次」处理
            }

            bool loaded;
            try {
                loaded = MapperManager.Init();
            } catch (Exception ex) {
                ReportDbInitFailed(ex, dbExistsBeforeInit);
                return false;
            }

            if (!loaded) {
                ReportDbInitFailed(null, dbExistsBeforeInit);
                return false;
            }

            return true;
        }

        /// <summary>
        /// 数据库初始化失败：写日志 + 明确提示 + 退出，避免带着半初始化的 DB 继续跑。
        /// </summary>
        private void ReportDbInitFailed(Exception ex, bool dbExistsBeforeInit)
        {
            string detail = ex == null ? "（Init 返回 false）" : ex.Message;
            try {
                Logger.Error(ex == null
                    ? $"数据库初始化失败（Init 返回 false，库文件此前{(dbExistsBeforeInit ? "已存在" : "不存在")}）"
                    : $"数据库初始化失败（库文件此前{(dbExistsBeforeInit ? "已存在" : "不存在")}）：{ex}");
            } catch {
                // 日志本身失败不能挡住退出流程
            }

            string tip = dbExistsBeforeInit
                ? $"数据库初始化失败：{detail}{Environment.NewLine}请检查 data 目录下的 app_datas.sqlite 是否被其它程序占用或已损坏。"
                : $"首次建库失败：{detail}{Environment.NewLine}请检查程序 data 目录是否有写入权限。";

            try {
                MessageCard.Error(tip);
            } catch {
                // 提示失败也必须继续退出
            }

            // 紧接着就要 Shutdown，MessageCard 的浮层会被一起关掉，用户可能只看到「窗口闪一下」。
            // 再用一个模态框把原因钉在屏幕上，用户确认后进程才退出。
            try {
                MsgBox.Show(tip);
            } catch {
                // 模态框失败也不能挡住退出
            }

            App.Current.Shutdown();
        }


        private void SetLang()
        {
            // 设置语言
            if (!string.IsNullOrEmpty(ConfigManager.Settings.CurrentLanguage)
                && SuperControls.Style.LangManager.SupportLanguages.Contains(ConfigManager.Settings.CurrentLanguage)) {
                SuperControls.Style.LangManager.SetLang(ConfigManager.Settings.CurrentLanguage);
                ReelIsle.Core.Lang.LangManager.SetLang(ConfigManager.Settings.CurrentLanguage);
            }
        }

        private async Task<bool> MovePlugins()
        {
            await Task.Delay(1);
            string path = Path.Combine(PathManager.BasePluginsPath, "temp");
            // temp 只在插件更新时由解压流程创建；首次运行或没有更新时并不存在，
            // 原实现直接复制会抛「未能找到路径的一部分」并写错误日志。
            if (!Directory.Exists(path))
                return true;

            bool success = ReelIsle.Common.DirHelper.TryCopy(path, PathManager.BasePluginsPath);
            if (success)
                ReelIsle.Common.DirHelper.TryDelete(path);
            return true;
        }

        private async Task<bool> DeletePlugins()
        {
            await Task.Delay(1);
            List<string> list = ReelIsle.Common.JsonUtils.TryDeserializeObject<List<string>>(ConfigManager.PluginConfig.DeleteList);
            if (list != null && list.Count > 0) {
                for (int i = list.Count - 1; i >= 0; i--) {
                    string pluginId = list[i];
                    string[] paths = pluginId.Split(new char[] { '/', '\\' });
                    if (paths.Length <= 1)
                        continue;
                    string type = paths[0];
                    if (!type.EndsWith("s"))
                        type += "s";
                    paths[0] = type;
                    string targetPath = Path.GetFullPath(Path.Combine(PathManager.BasePluginsPath, paths.Aggregate(Path.Combine)));
                    if (Directory.Exists(targetPath)) {
                        ReelIsle.Common.DirHelper.TryDelete(targetPath);
                        list.RemoveAt(i);
                    }
                }
                ConfigManager.PluginConfig.DeleteList = ReelIsle.Common.JsonUtils.TrySerializeObject(list);
                ConfigManager.PluginConfig.Save();
            }
            return true;
        }

        private async Task<bool> BackupData()
        {
            if (ConfigManager.Settings.AutoBackup) {
                int period = ReelIsle.Core.WindowConfig.Settings.BackUpPeriods[(int)ConfigManager.Settings.AutoBackupPeriodIndex];
                bool backup = false;
                string[] arr = ReelIsle.Common.DirHelper.TryGetDirList(PathManager.BackupPath);
                if (arr != null && arr.Length > 0) {
                    string dirname = arr[arr.Length - 1];
                    if (Directory.Exists(dirname)) {
                        string dirName = Path.GetFileName(dirname);
                        DateTime before = DateTime.Now.AddDays(1);
                        DateTime now = DateTime.Now;
                        DateTime.TryParse(dirName, out before);
                        if (now.CompareTo(before) < 0 || (now - before).TotalDays > period) {
                            backup = true;
                        }
                    }
                } else {
                    backup = true;
                }

                if (backup) {
                    string dir = Path.Combine(BackupPath, ReelIsle.Common.DateHelper.NowDate());
                    ReelIsle.Common.DirHelper.TryCreateDirectory(dir, (Action<Exception>)((err) => {
                        Logger.Error(err);
                        return;
                    }));
                    string target1 = Path.Combine(dir, "app_configs.sqlite");
                    string target2 = Path.Combine(dir, "app_datas.sqlite");
                    string target3 = Path.Combine(dir, "image");
                    ReelIsle.Common.FileHelper.TryCopyFile(SqlManager.DEFAULT_SQLITE_CONFIG_PATH, target1);
                    ReelIsle.Common.FileHelper.TryCopyFile(SqlManager.DEFAULT_SQLITE_PATH, target2);
                    string origin = Path.Combine(CurrentUserFolder, "image");
                    ReelIsle.Common.DirHelper.TryCopy(origin, target3);
                }
            }

            await Task.Delay(1);
            return false;
        }

        private async Task<bool> MoveOldFiles()
        {
            // Jvedio4ToJvedio5 整体标记为 [Obsolete]（仅保留给老用户迁移一次），
            // 但此处的迁移调用仍需保留：删除会导致 ReelIsle 4 用户数据无法升级。
#pragma warning disable CS0612
            // 迁移公共数据
            Jvedio4ToJvedio5.MoveAI();
            string[] files = ReelIsle.Common.FileHelper.TryScanDIr(oldDataPath, "*.sqlite", SearchOption.TopDirectoryOnly);
            bool success = await Jvedio4ToJvedio5.MoveDatabases(files);
            if (success && files != null && files.Length > 0) {
                Jvedio4ToJvedio5.MoveRecentWatch();
                Jvedio4ToJvedio5.MoveMagnets();
                Jvedio4ToJvedio5.MoveTranslate();
                Jvedio4ToJvedio5.MoveMyList();
                Jvedio4ToJvedio5.MoveScanPathConfig(files);
                ConfigManager.Settings.OpenDataBaseDefault = false;
            }
#pragma warning restore CS0612

            // 移动文件
            string targetDir = Path.Combine(AllOldDataPath, "DataBase");
            if (Directory.Exists(targetDir))
                ReelIsle.Common.DirHelper.TryDelete(targetDir);
            ReelIsle.Common.DirHelper.TryMoveDir(oldDataPath, targetDir); // 移动 DataBase
            string[] moveFiles =
            {
                "SearchHistory", "ServersConfig", "RecentWatch",
                "AI.sqlite", "Magnets.sqlite", "Translate.sqlite", "mylist.sqlite",
            };

            foreach (string filename in moveFiles) {
                string origin = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filename);
                if (File.Exists(origin))
                    ReelIsle.Common.FileHelper.TryMoveFile(origin, Path.Combine(AllOldDataPath, filename));
            }

            return true;
        }

        private void InitAppData()
        {
            try {
                VideoParser.InitSearchPattern();
                // 读取配置文件，设置 debug
                ReadConfig();
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        private void ReadConfig()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini");
            if (!File.Exists(path))
                return;
            string value = ReelIsle.Common.FileHelper.TryReadFile(path);
            foreach (var item in value.Split('\n')) {
                if (!string.IsNullOrEmpty(item) && item.IndexOf("=") > 0 && item.Length >= 3) {
                    string p = item.Split('=')[0];
                    string v = item.Split('=')[1].Replace("\r", string.Empty);
                    if ("debug".Equals(p) && "true".Equals(v.ToLower())) {
                        ConfigManager.Settings.Debug = true;
                    } else {
                        ConfigManager.Settings.Debug = false;
                    }
                }
            }
            Logger.Info($"debug mode: {ConfigManager.Settings.Debug}");
        }


        /// <summary>
        /// 删除
        /// </summary>
        private void DeleteDirs()
        {
            try {
                // 清除日志
                ClearLogBefore(CLEAR_LOG_DAY, PathManager.LogPath);
                // 清除备份文件
                DeleteDirBefore(CLEAR_BACKUP_DAY, PathManager.BackupPath);

                if (!ConfigManager.Settings.Debug) {
                    ReelIsle.Common.FileHelper.TryDeleteFile("upgrade.bat");
                    ReelIsle.Common.FileHelper.TryDeleteFile("upgrade-plugins.bat");
                    ReelIsle.Common.FileHelper.TryDeleteDir("Temp");
                }

                ReelIsle.Common.FileHelper.TryDeleteDir(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "themes", "temp"));

            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        public void ClearLogBefore(int day, string filepath)
        {
            DateTime dateTime = DateTime.Now.AddDays(day);
            filepath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filepath);
            if (!Directory.Exists(filepath))
                return;
            try {
                string[] files = Directory.GetFiles(filepath, "*.log", SearchOption.TopDirectoryOnly);
                foreach (var file in files) {
                    DateTime.TryParse(file.Split('\\').Last().Replace(".log", string.Empty), out DateTime date);
                    if (date < dateTime)
                        ReelIsle.Common.FileHelper.TryDeleteFile(file);
                }
            } catch (Exception e) {
                Logger.Error(e);
            }
        }

        public void DeleteDirBefore(int day, string dir)
        {
            DateTime dateTime = DateTime.Now.AddDays(day);
            if (!Directory.Exists(dir))
                return;
            try {
                string[] dirs = Directory.GetDirectories(dir);
                foreach (var dirName in dirs) {
                    DateTime.TryParse(dirName.Split('\\').Last(), out DateTime date);
                    if (date < dateTime)
                        ReelIsle.Common.DirHelper.TryDelete(dirName);
                }
            } catch (Exception e) {
                Logger.Error(e);
            }
        }

        public void EnsureDirExists()
        {
            foreach (var item in InitDirs) {
                ReelIsle.Common.FileHelper.TryCreateDir(item);
            }

            foreach (var item in PicPaths) {
                ReelIsle.Common.FileHelper.TryCreateDir(Path.Combine(PicPath, item));
            }
        }

        public void EnsureFileExists()
        {
            foreach (var file in ReferenceDllPaths) {
                if (!File.Exists(file)) {
                    MsgBox.Show($"{SuperControls.Style.LangManager.GetValueByKey("Missing")} {file}");
                    Application.Current.Shutdown();
                }
            }
        }

        private void DelSqlite(object sender, RoutedEventArgs e)
        {
            if (listBox.SelectedIndex >= vieModel.CurrentDatabases.Count || listBox.SelectedIndex < 0) {
                MessageNotify.Error(LangManager.GetValueByKey("InnerError"));
                return;
            }

            AppDatabase database = vieModel.CurrentDatabases[listBox.SelectedIndex];
            MsgBox msgbox = new MsgBox(
                $"{LangManager.GetValueByKey("IsToDelete")} {database.Name} {LangManager.GetValueByKey("And")} {database.Count} {LangManager.GetValueByKey("TagLabelAndOtherInfo")}");
            if (msgbox.ShowDialog() == true) {
                try {
                    database.deleteByID(database.DBId);
                    RefreshDatabase();
                    Main main = GetWindowByName("Main", App.Current.Windows) as Main;
                    if (main != null) {
                        // 重置当前
                        //main.vieModel.Select(); // todo tab
                        main.vieModel.Statistic();
                    }
                } catch (SqlException ex) {
                    MessageCard.Error(ex.Message);
                }
            }
        }

        private void RenameSqlite(object sender, RoutedEventArgs e)
        {
            if (listBox.SelectedIndex >= vieModel.CurrentDatabases.Count || listBox.SelectedIndex < 0) {
                MessageNotify.Error(LangManager.GetValueByKey("InnerError"));
                return;
            }

            AppDatabase info = vieModel.CurrentDatabases[listBox.SelectedIndex];
            string originName = info.Name;
            DialogInput input = new DialogInput(SuperControls.Style.LangManager.GetValueByKey("Rename"), originName);
            if (input.ShowDialog(this) == false)
                return;
            string targetName = input.Text;
            if (string.IsNullOrEmpty(targetName))
                return;
            if (targetName == originName)
                return;
            info.Name = targetName;
            appDatabaseMapper.UpdateById(info);

            // 仅更新重命名的
            vieModel.refreshItem();
        }

        private void SortDatabases(object sender, RoutedEventArgs e)
        {
            MenuItem menuItem = sender as MenuItem;
            if (menuItem != null) {
                string header = menuItem.Header.ToString();
                vieModel.SortType = header;
                vieModel.Sort = !vieModel.Sort;
                vieModel.Search();
            }
        }

        private void SearchText_Changed(object sender, RoutedEventArgs e)
        {
            SuperControls.Style.SearchBox textBox = sender as SuperControls.Style.SearchBox;
            if (textBox == null)
                return;
            vieModel.CurrentSearch = textBox.Text;
            vieModel.Search();
        }

        private void NewDatabase(object sender, RoutedEventArgs e)
        {
            vieModel.CurrentSearch = string.Empty;
            vieModel.Sort = true;
            vieModel.SortType = LangManager.GetValueByKey("CreatedDate");
            DialogInput input = new DialogInput(SuperControls.Style.LangManager.GetValueByKey("NewLibrary"));
            if (input.ShowDialog(this) == false)
                return;
            string targetName = input.Text;
            if (string.IsNullOrEmpty(targetName))
                return;

            // 创建新数据库
            AppDatabase appDatabase = new AppDatabase();
            appDatabase.Name = targetName;
            appDatabase.DataType = (DataType)vieModel.CurrentSideIdx;
            appDatabaseMapper.Insert(appDatabase);
            RefreshDatabase();
        }


        public void RefreshDatabase()
        {
            vieModel.ReadFromDataBase();
        }

        private void ChangeDataType(object sender, RoutedEventArgs e)
        {
            RadioButton radioButton = sender as RadioButton;
            StackPanel stackPanel = radioButton.Parent as StackPanel;
            int idx = stackPanel.Children.OfType<RadioButton>().ToList().IndexOf(radioButton);
            vieModel.CurrentSideIdx = idx;
            Main.CurrentDataType = (DataType)idx;
            ConfigManager.StartUp.SideIdx = idx;
            vieModel.ReadFromDataBase();
        }

        public async void LoadDataBase()
        {
            if (vieModel.CurrentDatabases == null || vieModel.CurrentDatabases.Count <= 0) {
                ConfigManager.Settings.OpenDataBaseDefault = false;
                vieModel.Loading = false;
                tabControl.SelectedIndex = 1;
                return;
            }

            List<AppDatabase> appDatabases = appDatabaseMapper.SelectList();

            // 加载数据库
            long id = ConfigManager.Main.CurrentDBId;
            AppDatabase database = null;
            if (Main.ClickGoBackToStartUp || !ConfigManager.Settings.OpenDataBaseDefault) {
                if (listBox.SelectedIndex >= 0 && listBox.SelectedIndex < vieModel.CurrentDatabases.Count) {
                    database = vieModel.CurrentDatabases[listBox.SelectedIndex];
                    id = database.DBId;
                    ConfigManager.Settings.DefaultDBID = id;
                } else {
                    return;
                }
            } else {
                // 默认打开上一次的库
                id = ConfigManager.Settings.DefaultDBID;

                if (appDatabases != null || appDatabases.Count > 0)
                    database = appDatabases.Where(arg => arg.DBId == id).FirstOrDefault();
            }

            Main main = GetWindowByName("Main", App.Current.Windows) as Main;
            // 检测该 id 是否在数据库中存在
            if (database == null) {
                MessageNotify.Error(LangManager.GetValueByKey("CancelOpenDefault"));
                ConfigManager.Settings.OpenDataBaseDefault = false;
                vieModel.Loading = false;
                tabControl.SelectedIndex = 1;
                return;
            } else {
                vieModel.Loading = false;

                // 次数+1
                appDatabaseMapper.IncreaseFieldById("ViewCount", id);
                ConfigManager.Main.CurrentDBId = id;

                // 是否需要扫描
                if (main == null &&
                    Main.CurrentDataType == DataType.Video &&
                    ConfigManager.ScanConfig.ScanOnStartUp) {
                    // 未打开过 main 的时候才会扫描
                    if (!string.IsNullOrEmpty(database.ScanPath)) {
                        tabControl.SelectedIndex = 0;
                        List<string> toScan = ReelIsle.Common.JsonUtils.TryDeserializeObject<List<string>>(database.ScanPath);
                        try {
                            ScanTask = new ScanTask(toScan, null, ScanTask.VIDEO_EXTENSIONS_LIST);
                            ScanTask.onScanning += (s, ev) => {
                                Dispatcher.Invoke(() => {
                                    vieModel.LoadingText = (ev as MessageCallBackEventArgs).Message;
                                });
                            };
                            ScanTask.Start();
                            while (ScanTask.Running) {
                                await Task.Delay(100);
                                if (CancelScanTask)
                                    break;
                            }
                        } catch (Exception ex) {
                            Logger.Error(ex);
                            MsgBox.Show(ex.Message);
                        }
                    } else {
                        tabControl.SelectedIndex = 1;
                    }
                }
            }

            TagStamp.Init(); // 初始化标签戳

            // 启动主窗口

            if (main == null) {
                main = new Main();
                Application.Current.MainWindow = main;
            } else {
                main.InitDataBases();
                main.SetComboboxID();
                main.LoadAll();
            }

            main.Show();
            if (ScanTask != null)
                App.ScanManager.CurrentTasks.Add(ScanTask);

            // 设置当前状态为：进入库
            EnteringDataBase = true;
            this.Close();
        }

        private void SetImage(object sender, RoutedEventArgs e)
        {
            if (listBox.SelectedIndex >= vieModel.CurrentDatabases.Count || listBox.SelectedIndex < 0) {
                MessageNotify.Error(LangManager.GetValueByKey("InnerError"));
                return;
            }

            AppDatabase info = vieModel.CurrentDatabases[listBox.SelectedIndex];

            System.Windows.Forms.OpenFileDialog dialog = new System.Windows.Forms.OpenFileDialog();
            dialog.Title = SuperControls.Style.LangManager.GetValueByKey("ChooseFile");
            dialog.Filter = "(jpg;jpeg;png)|*.jpg;*.jpeg;*.png";
            dialog.Multiselect = false;
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) {
                string filename = dialog.FileName;
                SetImage(info.DBId, filename);
            }
        }

        private void SetImage(long id, string imagePath)
        {
            if (id <= 0 || !File.Exists(imagePath))
                return;

            // 复制到 ProjectImagePath 下
            string name = Path.GetFileNameWithoutExtension(imagePath);
            string ext = Path.GetExtension(imagePath).ToLower();
            string newName = $"{id}_{name}{ext}";
            string newPath = Path.Combine(PathManager.ProjectImagePath, newName);
            ReelIsle.Common.FileHelper.TryCopyFile(imagePath, newPath);

            AppDatabase app1 = vieModel.Databases.Where(x => x.DBId == id).SingleOrDefault();
            AppDatabase app2 = vieModel.CurrentDatabases.Where(x => x.DBId == id).SingleOrDefault();
            if (app1 != null)
                app1.ImagePath = newPath;
            if (app2 != null)
                app2.ImagePath = newPath;
            appDatabaseMapper.UpdateFieldById("ImagePath", newName, id);
        }

        private void LoadDataBase(object sender, RoutedEventArgs e)
        {
            LoadDataBase();
        }

        private void ShowHideDataBase(object sender, RoutedEventArgs e)
        {
            vieModel.ReadFromDataBase();
        }

        private void HideDataBase(object sender, RoutedEventArgs e)
        {
            if (listBox.SelectedIndex >= vieModel.CurrentDatabases.Count || listBox.SelectedIndex < 0) {
                MessageNotify.Error(LangManager.GetValueByKey("InnerError"));
                return;
            }

            AppDatabase info = vieModel.CurrentDatabases[listBox.SelectedIndex];
            if (info == null)
                return;
            info.Hide = info.Hide == 0 ? 1 : 0;
            appDatabaseMapper.UpdateById(info);
            vieModel.ReadFromDataBase();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            Dispose();
        }

        private void listBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            LoadDataBase();
        }

        private void CancelScan(object sender, RoutedEventArgs e)
        {
            ScanTask?.Cancel();
            CancelScanTask = true;
            tabControl.SelectedIndex = 1;
        }

        private async void RestoreDatabase(object sender, RoutedEventArgs e)
        {
            try {
                if (new MsgBox(LangManager.GetValueByKey("IsToRestore")).ShowDialog(this) == true) {
                    vieModel.Restoring = true;

                    // todo 多数据库
                    MapperManager.Dispose();
                    await Task.Delay(2000);
                    bool success = ReelIsle.Common.FileHelper.TryDeleteFile(SqlManager.DEFAULT_SQLITE_PATH, (error) => {
                        MessageCard.Error(error.Message);
                    });
                    if (success) {

                        MapperManager.ResetInitState();
                        bool loaded = MapperManager.Init();    // 初始化数据库连接
                        await Task.Delay(3000);
                        if (!loaded) {
                            MsgBox.Show($"{LangManager.GetValueByKey("LibraryInitFailed")}");
                            App.Current.Shutdown();
                        }

                        MessageNotify.Success(LangManager.GetValueByKey("Success"));
                    }
                    vieModel.Restoring = false;
                    vieModel.ReadFromDataBase();
                }
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        private void ShowUpgradeWindow(object sender, RoutedEventArgs e)
        {
            UpgradeHelper.OpenWindow();
        }



        private void ShowAbout(object sender, RoutedEventArgs e)
        {
            App.ShowAbout();
        }

        private void RefreshDatabase(object sender, RoutedEventArgs e)
        {
            RefreshDatabase();
        }

        private void Window_StartUp_ContentRendered(object sender, EventArgs e)
        {
            //new Window_Progress().ShowDialog();
        }
    }
}
