using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace ReelIsle.Core.Legacy
{
    /// <summary>
    /// 首次启动时从旧版 Jvedio 安装导入用户数据（只读旧目录，写入新目录的一份副本）。
    /// <para>
    /// 必须在 <see cref="ReelIsle.App.Init"/> 的最前面调用：此时 PathManager、Logger、
    /// SqlManager 都还没有初始化，新目录的 data\&lt;用户&gt;\app_datas.sqlite 也还不存在，
    /// 因此不会出现「空库已经建好、导入却被跳过」的情况。
    /// </para>
    /// <para>
    /// 设计约束：
    /// - 不引用 PathManager / Logger / ConfigManager（避免静态初始化顺序耦合），自带迁移日志；
    /// - 只在 新 data\&lt;用户&gt;\app_datas.sqlite 不存在 且 发现旧安装数据 时运行一次；
    /// - 旧目录只读：先复制到 staging，逐个文件校验 SHA-256/长度，再用 SQLite 做
    ///   PRAGMA integrity_check，全部通过后才把 staging 落到 data\&lt;用户&gt;；
    /// - 任何失败都不改动旧目录，也不留下半成品的新库；以 Blocked + 明确文案阻止启动，
    ///   用户排除问题后重启即可重试；设置环境变量 ReelIsle_LEGACY_IMPORT=0 可跳过导入；
    /// - 测试可用 ReelIsle_LEGACY_INSTALL_ROOT 显式指定旧安装根（只认这一个目录，不做全盘扫描）。
    /// </para>
    /// </summary>
    /// <summary>一次旧数据导入的结果（App / WindowStartUp 据此提示用户）。</summary>
    public sealed class LegacyImportResult
    {
        /// <summary>no-legacy / disabled / already-initialized / imported / blocked-running / blocked-space / failed。</summary>
        public string Status { get; set; }
        /// <summary>true 时 App.OnStartup 显示 Message 后退出，不建新库，下次启动可重试。</summary>
        public bool Blocked { get; set; }
        public string Message { get; set; }
        public string Summary { get; set; }
        public string LogPath { get; set; }
        public string ManifestPath { get; set; }
    }

    public static class LegacyDataImporter
    {
        /// <summary>旧版 Inno 安装器的 AppId（Jvedio.iss 历史值），只用于查找旧卸载项。</summary>
        private const string LegacyAppId = "{8C2A5F41-6B7D-4E93-A2C5-1D9F3E7B8A64}";

        private const string LegacyDefaultFolderName = "Jvedio";
        private const string LegacyProcessName = "Jvedio";

        /// <summary>显式指定旧安装根（测试/fixture）；一旦设置就只检查这个目录。</summary>
        public const string EnvInstallRoot = "ReelIsle_LEGACY_INSTALL_ROOT";

        /// <summary>设为 0/false/off 可跳过自动导入，直接以新库启动。</summary>
        public const string EnvDisable = "ReelIsle_LEGACY_IMPORT";

        private static readonly object SyncRoot = new object();
        private static LegacyImportResult _result;

        /// <summary>本次进程的导入结果；<see cref="RunBeforeStartup"/> 之前为 null。</summary>
        public static LegacyImportResult Result {
            get {
                lock (SyncRoot) {
                    return _result;
                }
            }
        }

        /// <summary>
        /// 幂等：一个进程只真正执行一次。任何异常都不会向外抛出。
        /// </summary>
        public static LegacyImportResult RunBeforeStartup()
        {
            lock (SyncRoot) {
                if (_result != null)
                    return _result;

                Run run = new Run(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory));
                Mutex mutex = null;
                bool acquired = false;
                try {
                    // 同一机器上可能同时启动两个新实例：串行化导入，后到者等前者落盘后直接走「已初始化」分支
                    try {
                        mutex = new Mutex(false, @"Local\ReelIsle_LegacyDataImport");
                        try {
                            acquired = mutex.WaitOne(TimeSpan.FromMinutes(10));
                        } catch (AbandonedMutexException) {
                            acquired = true;
                        }
                    } catch {
                        acquired = true; // 无法创建命名互斥体时不阻塞正常启动
                    }
                    if (!acquired) {
                        run.Log("blocked: another ReelIsle instance is still importing legacy data");
                        _result = new LegacyImportResult {
                            Status = "blocked-busy",
                            Blocked = true,
                            Message = "另一个片屿 ReelIsle 实例正在导入旧版 Jvedio 数据，请稍候再启动。" + Environment.NewLine +
                                      "（如果并没有其他实例在运行，请查看迁移日志：" + run.LogPath + "）",
                            LogPath = run.LogPath
                        };
                        return _result;
                    }

                    try {
                        _result = run.Execute();
                    } catch (Exception ex) {
                        run.Log("FAILED unexpected: " + ex.GetType().Name + ": " + ex.Message);
                        _result = new LegacyImportResult {
                            Status = "failed",
                            Blocked = true,
                            Message = "未能从旧版 Jvedio 导入数据（旧数据未被改动）：" + ex.Message + Environment.NewLine +
                                      "详情见迁移日志：" + run.LogPath + Environment.NewLine +
                                      "请排除问题后重新启动重试；如不想导入、直接用新库启动，可在启动前设置环境变量 " + EnvDisable + "=0。",
                            LogPath = run.LogPath
                        };
                    }
                    return _result;
                } finally {
                    if (acquired) {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                    if (mutex != null) {
                        try { mutex.Dispose(); } catch { }
                    }
                }
            }
        }

        private sealed class SqliteSummary
        {
            public string File;
            public string Sha256;
            public long Bytes;
            public string IntegrityCheck;
            public Dictionary<string, long> TableRows;
        }

        /// <summary>提交事务日志（落盘在 data\legacy-import\commit.json，成功收尾后删除）。</summary>
        private sealed class CommitJournal
        {
            public string State;
            public string Stamp;
            public string StagingDir;
            public string TargetDir;
            public string PreservedDir;
            public string StartedAtUtc;
        }

        /// <summary>随完整 staging 原子切换进目标目录的完成标记。</summary>
        private sealed class ImportMarker
        {
            public int SchemaVersion;
            public string Stamp;
            public string ImportedAtUtc;
            public int FilesCopied;
            public bool HasImageDir;
            public bool HasPicDir;
            public int ImageFiles;
            public long ImageBytes;
            public int PicFiles;
            public long PicBytes;
            public List<MarkerDbFile> DbFiles;
            public List<MarkerDbFile> KeyFiles;
            public List<MarkerPluginFile> PluginFiles;
            public string SourceInstallRoot;
        }

        private sealed class MarkerDbFile
        {
            public string File;
            public string Sha256;
            public long Bytes;
        }

        private sealed class MarkerPluginFile
        {
            public string SourceRel;
            public string DestRel;
            public string Sha256;
            public long Bytes;
        }

        private sealed class Run
        {
            private const long SpaceMarginBytes = 32L * 1024 * 1024;
            private const int ProgressEveryFiles = 200;

            /// <summary>提交时随 staging 整目录一起移动的“完整副本”完成标记（只由导入器在全部校验通过后写入 staging）。</summary>
            private const string MarkerFileName = ".reelisle-legacy-import.json";
            /// <summary>提交事务日志：{stamp, staging/target/preserved 绝对路径}；存在即表示上次提交未明确收尾，下次启动先恢复。</summary>
            private const string CommitJournalFileName = "commit.json";
            /// <summary>提交前写进 staging 的清单副本（不写进 data\legacy-import，避免提交失败/回滚后留下“成功”清单）。</summary>
            private const string PreCommitManifestFileName = ".reelisle-import-manifest.json";
            /// <summary>提交前已存在目标目录（例如被拦截启动留下的空 data\&lt;用户&gt;\log）时的重命名备份前缀，与目标同卷。</summary>
            private const string PreExistingBackupPrefix = ".legacy_import_prev_";

            private readonly string _baseDir;
            private readonly string _dataRoot;
            private readonly string _userName;
            private readonly string _targetDir;
            private readonly string _newDbPath;
            private readonly string _importDir;
            private readonly string _logPath;
            private readonly string _commitJournalPath;

            private readonly string _stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            private string _stagingDir;
            private string _pendingPluginsDir;
            private string _legacyRoot;
            private string _legacyDataDir;
            private string _preservedDir;
            private bool _commitSwitched;
            private bool _commitVerified;

            private int _copiedFiles;
            private long _copiedBytes;
            private int _copiedImageFiles;
            private long _copiedImageBytes;
            private readonly List<string> _verifiedSqliteFiles = new List<string>();
            private readonly List<SqliteSummary> _sqliteSummaries = new List<SqliteSummary>();
            private readonly List<string> _rewrittenFields = new List<string>();
            private readonly List<string> _warnings = new List<string>();
            private readonly List<KeyValuePair<string, string>> _writableRemaps = new List<KeyValuePair<string, string>>();
            private readonly List<string> _pendingPluginRelPaths = new List<string>();
            private readonly List<string> _copiedPlugins = new List<string>();
            private readonly List<string> _skippedPlugins = new List<string>();
            private bool _rewroteUserConfigRoot;

            internal Run(string baseDir)
            {
                _baseDir = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                _dataRoot = Path.Combine(_baseDir, "data");
                _userName = Environment.UserName;
                _targetDir = Path.Combine(_dataRoot, _userName);
                _newDbPath = Path.Combine(_targetDir, "app_datas.sqlite");
                _importDir = Path.Combine(_dataRoot, "legacy-import");
                _logPath = Path.Combine(_importDir, "import.log");
                _commitJournalPath = Path.Combine(_importDir, CommitJournalFileName);
            }

            internal string LogPath {
                get { return _logPath; }
            }

            internal void Log(string line)
            {
                try {
                    Directory.CreateDirectory(_importDir);
                    File.AppendAllText(_logPath,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + line + "\r\n",
                        new UTF8Encoding(false));
                } catch {
                    // 日志失败不能影响导入本身
                }
            }

            internal LegacyImportResult Execute()
            {
                // 0. 先恢复上次未收尾的提交事务（被 kill / 断电 / 目录切换失败）：完成标记齐全则收尾，否则回滚到提交前状态。
                //    绝不在未恢复的情况下把“有新库但可能不完整”的目录当成已初始化。
                bool recoveredCompleted = false;
                try {
                    recoveredCompleted = RecoverPendingCommit();
                } catch (Exception ex) {
                    Log("recovery warning: " + ex.GetType().Name + ": " + ex.Message);
                }
                // 若恢复没有安全收尾（事务日志仍在，例如隔离/还原旧目录失败），宁可阻止启动也不能把可能不完整的副本当已初始化。
                if (File.Exists(_commitJournalPath)) {
                    Log("blocked: pending commit journal still present after recovery attempt; refusing to treat target as initialized");
                    return Blocked("failed",
                        "上次旧数据导入事务未能安全恢复，已停止启动以避免使用可能不完整的副本（旧数据未被改动）。" + Environment.NewLine +
                        "迁移日志：" + _logPath + Environment.NewLine +
                        "请关闭占用 data 目录的程序后重新启动重试；如仍失败，可查看迁移日志与 data\\legacy-import\\commit.json，或设置环境变量 " + EnvDisable + "=0 跳过导入（需自行确认旧数据副本完整）。");
                }

                // 1. 新目录已经有数据（无论是导入来的还是自己用出来的）：永不重复导入
                if (File.Exists(_newDbPath)) {
                    if (recoveredCompleted) {
                        try {
                            string recoveredManifest = Path.Combine(_importDir, "manifest.json");
                            string recSummary = "已恢复并完成上次中断的旧版 Jvedio 数据导入。" + Environment.NewLine +
                                                "导入的数据副本已经过完成标记核验；旧版数据未被改动，仍可继续使用旧版作为回滚点。";
                            Log("recovered interrupted commit: already-initialized");
                            return Result("imported", false, recSummary, recSummary, File.Exists(recoveredManifest) ? recoveredManifest : null);
                        } catch {
                            // 提示失败不影响已经核验完成的数据
                        }
                    } else {
                        ValidateMarkerIfPresent();
                    }
                    return Result("already-initialized", false, null, null, null);
                }

                // 2. 显式关闭
                string disable = Environment.GetEnvironmentVariable(EnvDisable);
                if (IsDisabled(disable)) {
                    Log("disabled by " + EnvDisable + "=" + disable + "; skip legacy import");
                    return Result("disabled", false, null, null, null);
                }

                // 3. 发现旧安装（注册表卸载项 InstallLocation / 默认目录 / 测试 override）
                List<string> roots = DiscoverLegacyRoots(out bool envOverride);
                if (envOverride)
                    Log("legacy root override: " + string.Join(" | ", roots));

                string foundRoot = null;
                string foundData = null;
                foreach (string root in roots) {
                    string dataDir = FindLegacyDataDir(root);
                    if (dataDir != null) {
                        foundRoot = NormalizeDir(root);
                        foundData = NormalizeDir(dataDir);
                        break;
                    }
                }

                if (foundRoot == null) {
                    if (envOverride)
                        Log("no legacy data found under override root; continue with fresh data");
                    return Result("no-legacy", false, null, null, null);
                }

                _legacyRoot = foundRoot;
                _legacyDataDir = foundData;
                Log("legacy install discovered: root=" + _legacyRoot + " data=" + _legacyDataDir);
                Log("new target: " + _targetDir);

                // 4. 不能导入自己/父目录/子目录
                string pathError = CheckPathRelation(_baseDir, _legacyRoot);
                if (pathError != null)
                    return Blocked("failed", pathError + "，已停止导入，旧数据未被改动。");

                // 5. 旧进程必须已关闭（不能复制正在写的 SQLite）。
                //    只把「可执行文件位于旧安装根内」的旧 Jvedio 进程视为正在使用这份数据；
                //    其它目录的 Jvedio（例如用户另开的便携调试版）不会写这个旧安装的 data，不误拦截。
                int running = CountLegacyProcesses(_legacyRoot);
                if (running != 0) {
                    Log("blocked: legacy process running check result=" + running + " legacyRoot=" + _legacyRoot);
                    string reason = running < 0
                        ? "检测到旧版 Jvedio 进程，但无法确认它是否正在使用旧数据（枚举进程路径失败）。"
                        : "检测到旧版 Jvedio 仍在运行（" + running + " 个进程），它正在使用这份旧数据。";
                    return Blocked("blocked-running",
                        reason + Environment.NewLine +
                        "请先退出旧版 Jvedio，再重新启动片屿 ReelIsle：首次启动会自动把旧数据复制到新目录（不会改动旧数据）。" + Environment.NewLine +
                        "如不想导入并直接用新库启动，可在启动前设置环境变量 " + EnvDisable + "=0。");
                }

                // 6. 计算体量、检查磁盘空间
                long needed = EstimateSourceBytes();
                long free = GetFreeBytes();
                Log("source bytes=" + needed + " free=" + free + " margin=" + SpaceMarginBytes);
                if (needed < 0) {
                    return Blocked("failed", "统计旧数据大小时失败（旧数据未被改动），请检查旧安装目录权限后重试。迁移日志：" + _logPath);
                }
                if (free >= 0 && free < needed + SpaceMarginBytes) {
                    return Blocked("blocked-space",
                        "目标磁盘剩余空间不足，未导入旧版 Jvedio 数据（旧数据未被改动）。" + Environment.NewLine +
                        "需要约 " + FormatMB(needed + SpaceMarginBytes) + " MB（含安全余量），当前可用 " + FormatMB(free) + " MB。" + Environment.NewLine +
                        "请清理空间后重新启动重试；如不想导入、直接用新库启动，可在启动前设置环境变量 " + EnvDisable + "=0。");
                }

                // 7. 开始 staging（清掉本程序以前失败遗留的 staging；此时没有挂起事务，恢复已在上一步完成）
                try {
                    CleanupStaleStaging();
                    Directory.CreateDirectory(_dataRoot);
                    _stagingDir = Path.Combine(_dataRoot, ".legacy_import_staging_" + _stamp + "_" + Process.GetCurrentProcess().Id);
                    Directory.CreateDirectory(_stagingDir);
                    _pendingPluginsDir = Path.Combine(_importDir, "pending-plugins-" + _stamp);
                } catch (Exception ex) {
                    return Blocked("failed", "无法创建迁移暂存目录（旧数据未被改动）：" + ex.Message + "。迁移日志：" + _logPath);
                }

                string manifestPath = null;
                try {
                    // 8. 复制数据库（含 WAL/SHM/journal）、XML 配置、图片目录
                    foreach (string db in new[] { "app_datas.sqlite", "app_configs.sqlite", "Translate.sqlite" }) {
                        CopyStagedRootFile(db);
                        CopyStagedRootFile(db + "-wal");
                        CopyStagedRootFile(db + "-shm");
                        CopyStagedRootFile(db + "-journal");
                    }
                    CopyStagedRootFile("ScanPathConfig.xml");
                    CopyStagedRootFile("ServersConfigPath.xml");
                    CopyStagedRootFile("user-config.xml");
                    CopyStagedRootFile("theme.json");
                    CopyStagedDirectory("image", true);
                    CopyStagedDirectory("pic", true);

                    if (!File.Exists(Path.Combine(_stagingDir, "app_datas.sqlite")))
                        throw new FileNotFoundException("旧数据里找不到 app_datas.sqlite，已停止导入");

                    Log("copied " + _copiedFiles + " files, " + _copiedBytes + " bytes into staging");

                    // 9. 校验数据库完整性并做保守的路径改写
                    VerifyAndRewriteDatabases();
                    _rewroteUserConfigRoot = RewriteUserConfigRoot();
                    if (_rewroteUserConfigRoot)
                        Log("user-config.xml: settings group renamed to ReelIsle.Properties.Settings in the new copy");

                    // 9b. 可写应用路径（封面目录/PicPathJson、NFO 目录等）：即使新目标此刻不存在也已经映射到新根；
                    //     把旧目录/文件复制到 staging（保留空目录/缺失时创建目标目录），保证新根实际可写、旧树不被新版写入。
                    MaterializeWritableRemaps();
                    FlushDirectoryDurable(_stagingDir);

                    // 10. 用户额外插件（只暂存，数据目录落位后再安装；新包自带的同名插件优先）
                    StageExtraPlugins();

                    // 11. 提交前最后确认新库仍不存在（防止并发启动）
                    if (File.Exists(_newDbPath))
                        throw new IOException("目标目录已存在 app_datas.sqlite，放弃本次导入");

                    // 12. 完成标记 + 预写清单：完成标记写进 staging，只有完整且校验通过的 staging 才会带着它被整目录切换进目标。
                    ImportMarker marker = BuildMarker();
                    WriteDurableAtomic(Path.Combine(_stagingDir, MarkerFileName), JsonConvert.SerializeObject(marker, Formatting.Indented));
                    WritePreCommitManifest(needed); // 清单副本随 staging 一起切换；提交成功后才在 data\legacy-import 写正式清单
                    FlushDirectoryDurable(_stagingDir);

                    // 13. 事务提交：整目录级切换（不再逐项搬入文件）。
                    //     目标目录已存在（例如上次被拦截启动留下的空 data\<user>\log）时，先把旧目录原子改名保留，
                    //     再把 staging 原子改名为 target；任何时刻 target 要么不存在、要么是旧目录、要么是完整 staging，
                    //     不会出现“已有 app_datas.sqlite 却缺 image”的半成品目录。
                    string preserved = null;
                    if (Directory.Exists(_targetDir)) {
                        preserved = Path.Combine(_dataRoot, PreExistingBackupPrefix + _stamp + "_" + Process.GetCurrentProcess().Id);
                        if (File.Exists(preserved) || Directory.Exists(preserved))
                            throw new IOException("旧的预置目标备份路径已存在：" + preserved);
                    }
                    CommitJournal journal = new CommitJournal {
                        State = "committing",
                        Stamp = _stamp,
                        StagingDir = _stagingDir,
                        TargetDir = _targetDir,
                        PreservedDir = preserved,
                        StartedAtUtc = DateTime.UtcNow.ToString("o")
                    };
                    WriteCommitJournal(journal);
                    Log("commit begin: staging=" + _stagingDir + " target=" + _targetDir + (preserved == null ? " (target absent)" : " preserved=" + preserved));

                    if (preserved != null) {
                        Directory.Move(_targetDir, preserved);
                        _preservedDir = preserved;
                        FlushDirectoryDurable(_dataRoot);
                        Log("pre-existing target dir preserved by rename: " + preserved);
                    }
                    TestFault("exit-after-preserve", false);
                    TestFault("fail-before-move", true);
                    Directory.Move(_stagingDir, _targetDir);
                    FlushDirectoryDurable(_dataRoot);
                    _stagingDir = null;
                    _commitSwitched = true;
                    Log("commit switched: complete staging moved to target");
                    TestFault("exit-after-move", false);

                    // 14. 提交后核验：完成标记 + 数据库哈希 + 图片文件总量（全部通过才允许宣布成功）
                    VerifyCommittedCopy(marker);
                    _commitVerified = true;
                    Log("commit verified: marker + db hashes + image totals ok");

                    // 15. 把提交前目标目录里的旧内容（例如 log\）并入新目标：仅并入不冲突的项，冲突项留在备份目录并记 warning
                    if (_preservedDir != null) {
                        MergePreservedDirectory(_preservedDir, _stamp);
                        _preservedDir = null;
                    }

                    // 16. 安装用户额外插件（尽力而为：失败只记为 warning，不影响数据副本）
                    CommitPendingPlugins();

                    // 17. 写最终清单（含插件安装结果），清除事务日志与临时状态
                    manifestPath = WriteManifest(needed);
                    DeleteCommitJournalQuiet();
                    Log("IMPORT OK files=" + _copiedFiles + " bytes=" + _copiedBytes +
                        " dbs=" + string.Join(",", _sqliteSummaries.Select(x => x.File + ":" + x.IntegrityCheck).ToArray()));

                    string summary = "已从旧版 Jvedio 导入数据副本：" + _copiedFiles + " 个文件，" + FormatMB(_copiedBytes) + " MB。" + Environment.NewLine +
                                     "旧版数据未被改动，仍可继续使用旧版作为回滚点；今后新版的修改不会自动同步回旧版。";
                    return Result("imported", false, summary, summary, manifestPath);
                } catch (Exception ex) {
                    if (_commitVerified) {
                        // 数据副本已经原子落位并通过完成标记/哈希/图片总量核验；后续步骤（插件安装/最终清单/清理）失败不回滚已提交的数据。
                        Log("import committed and verified but post-step failed: " + ex.GetType().Name + ": " + ex.Message);
                        try { manifestPath = WriteManifest(needed); } catch { EnsureManifestAfterRecovery(_stamp, TryReadMarker(_targetDir)); }
                        try { DeleteCommitJournalQuiet(); } catch { }
                        string postSummary = "已从旧版 Jvedio 导入数据副本：" + _copiedFiles + " 个文件，" + FormatMB(_copiedBytes) + " MB。" + Environment.NewLine +
                                             "旧版数据未被改动，仍可继续使用旧版作为回滚点；今后新版的修改不会自动同步回旧版。" + Environment.NewLine +
                                             "（迁移收尾步骤出现异常：" + ex.Message + "，详见迁移日志）";
                        return Result("imported", false, postSummary, postSummary, manifestPath);
                    }
                    Log("IMPORT FAILED: " + ex.GetType().Name + ": " + ex.Message);
                    if (_commitSwitched) {
                        // 已切换但未通过提交后核验：隔离这份未通过核验的副本，恢复提交前的旧目录（若存在），下次启动重新导入
                        RollbackSwitchedUnverified();
                    } else {
                        RollbackBeforeSwitch();
                        QuarantineStaging();
                    }
                    return Blocked("failed",
                        "未能从旧版 Jvedio 导入数据（旧数据未被改动，新版尚未创建数据库）：" + ex.Message + Environment.NewLine +
                        "迁移日志：" + _logPath + Environment.NewLine +
                        "请排除问题后重新启动重试；如不想导入、直接用新库启动，可在启动前设置环境变量 " + EnvDisable + "=0。");
                }
            }

            // ************************************************************
            // 发现
            // ************************************************************

            private static bool IsDisabled(string value)
            {
                if (string.IsNullOrWhiteSpace(value))
                    return false;
                string v = value.Trim();
                return v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("off", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("skip", StringComparison.OrdinalIgnoreCase);
            }

            private List<string> DiscoverLegacyRoots(out bool envOverride)
            {
                envOverride = false;
                List<string> roots = new List<string>();

                string over = Environment.GetEnvironmentVariable(EnvInstallRoot);
                if (!string.IsNullOrWhiteSpace(over)) {
                    envOverride = true;
                    AddUnique(roots, over.Trim().Trim('"'));
                    return roots;
                }

                // 旧 Inno 卸载注册表项：HKCU（PrivilegesRequired=lowest 默认）与 HKLM（管理员安装）
                foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine }) {
                    foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 }) {
                        try {
                            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                            using (RegistryKey key = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + LegacyAppId + "_is1")) {
                                if (key == null)
                                    continue;
                                AddUnique(roots, key.GetValue("InstallLocation") as string);
                                AddUnique(roots, key.GetValue("Inno Setup: App Path") as string);
                            }
                        } catch {
                            // 注册表视图不可用等：忽略，继续后面的候选
                        }
                    }
                }

                // 旧安装器默认目录
                try {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(local))
                        AddUnique(roots, Path.Combine(local, "Programs", LegacyDefaultFolderName));
                } catch {
                }

                return roots;
            }

            private static void AddUnique(List<string> list, string raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                string p;
                try {
                    p = NormalizeDir(raw);
                } catch {
                    return;
                }
                if (string.IsNullOrEmpty(p))
                    return;
                if (!list.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                    list.Add(p);
            }

            /// <summary>在旧安装根下按 data\&lt;当前用户&gt;、data\ 两步找旧库；都不存在返回 null。</summary>
            private static string FindLegacyDataDir(string root)
            {
                try {
                    string userDir = Path.Combine(root, "data", Environment.UserName);
                    if (File.Exists(Path.Combine(userDir, "app_datas.sqlite")))
                        return userDir;
                    string fallback = Path.Combine(root, "data");
                    if (File.Exists(Path.Combine(fallback, "app_datas.sqlite")))
                        return fallback;
                } catch {
                }
                return null;
            }

            private static string CheckPathRelation(string newBase, string oldRoot)
            {
                string n = NormalizeDir(newBase) + Path.DirectorySeparatorChar;
                string o = NormalizeDir(oldRoot) + Path.DirectorySeparatorChar;
                if (string.Equals(n, o, StringComparison.OrdinalIgnoreCase))
                    return "新目录与旧安装目录相同";
                if (n.StartsWith(o, StringComparison.OrdinalIgnoreCase))
                    return "新目录位于旧安装目录之内";
                if (o.StartsWith(n, StringComparison.OrdinalIgnoreCase))
                    return "旧安装目录位于新目录之内";
                return null;
            }

            /// <summary>
            /// 统计正在使用旧安装数据的 Jvedio 进程数：
            /// 只统计可执行文件路径位于旧安装根之内的进程；路径读取失败（例如更高权限进程）时返回 -1 保守拦截。
            /// </summary>
            private static int CountLegacyProcesses(string legacyRoot)
            {
                try {
                    Process[] processes = Process.GetProcessesByName(LegacyProcessName);
                    int count = 0;
                    try {
                        string root = NormalizeDir(legacyRoot);
                        string rootPrefix = root + Path.DirectorySeparatorChar;
                        foreach (Process p in processes) {
                            try {
                                string exePath = p.MainModule.FileName;
                                if (!string.IsNullOrEmpty(exePath) &&
                                    (string.Equals(exePath, root, StringComparison.OrdinalIgnoreCase) ||
                                     exePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)))
                                    count++;
                            } catch {
                                // 读不到进程路径：不知道它是否在用旧数据，按「可能在用」保守处理
                                return -1;
                            } finally {
                                try { p.Dispose(); } catch { }
                            }
                        }
                    } finally {
                        if (processes != null) {
                            foreach (Process p in processes) {
                                try { p.Dispose(); } catch { }
                            }
                        }
                    }
                    return count;
                } catch {
                    // 枚举进程失败时不把它当作「没有运行」：宁可保守
                    return -1;
                }
            }

            // ************************************************************
            // 体积/磁盘
            // ************************************************************

            private IEnumerable<FileInfo> EnumerateFilesSafe(string dir)
            {
                if (!Directory.Exists(dir))
                    yield break;
                Stack<string> stack = new Stack<string>();
                stack.Push(dir);
                while (stack.Count > 0) {
                    string current = stack.Pop();
                    string[] files;
                    try {
                        files = Directory.GetFiles(current);
                    } catch {
                        throw;
                    }
                    foreach (string f in files) {
                        FileInfo fi = new FileInfo(f);
                        yield return fi;
                    }
                    string[] subs;
                    try {
                        subs = Directory.GetDirectories(current);
                    } catch {
                        throw;
                    }
                    foreach (string sub in subs) {
                        FileAttributes attr;
                        try { attr = File.GetAttributes(sub); } catch { continue; }
                        if ((attr & FileAttributes.ReparsePoint) != 0) {
                            _warnings.Add("跳过重解析点（不跟随符号链接/联接）：" + sub);
                            continue;
                        }
                        stack.Push(sub);
                    }
                }
            }

            private long EstimateSourceBytes()
            {
                try {
                    long total = 0;
                    string[] rootFiles = {
                        "app_datas.sqlite", "app_datas.sqlite-wal", "app_datas.sqlite-shm", "app_datas.sqlite-journal",
                        "app_configs.sqlite", "app_configs.sqlite-wal", "app_configs.sqlite-shm", "app_configs.sqlite-journal",
                        "Translate.sqlite", "Translate.sqlite-wal", "Translate.sqlite-shm", "Translate.sqlite-journal",
                        "ScanPathConfig.xml", "ServersConfigPath.xml", "user-config.xml", "theme.json"
                    };
                    foreach (string name in rootFiles) {
                        string p = Path.Combine(_legacyDataDir, name);
                        if (File.Exists(p))
                            total = AddClamped(total, new FileInfo(p).Length);
                    }
                    foreach (string dirName in new[] { "image", "pic" }) {
                        string dir = Path.Combine(_legacyDataDir, dirName);
                        foreach (FileInfo fi in EnumerateFilesSafe(dir))
                            total = AddClamped(total, fi.Length);
                    }
                    foreach (string[] pair in EnumerateExtraPluginSourceDirs())
                        foreach (FileInfo fi in EnumerateFilesSafe(pair[1]))
                            total = AddClamped(total, fi.Length);
                    return total;
                } catch (Exception ex) {
                    Log("estimate source size failed: " + ex.Message);
                    return -1;
                }
            }

            private static long AddClamped(long a, long b)
            {
                if (a < 0 || b < 0 || a > long.MaxValue - b)
                    return long.MaxValue / 2;
                return a + b;
            }

            private long GetFreeBytes()
            {
                try {
                    // 测试专用：只有显式设置了 fixture override（ReelIsle_LEGACY_INSTALL_ROOT）时才认这个值，
                    // 用于在正常磁盘上模拟「目标磁盘空间不足」路径；生产发现流程绝不会读取它。
                    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvInstallRoot))) {
                        long testFree;
                        if (long.TryParse(Environment.GetEnvironmentVariable("ReelIsle_LEGACY_TEST_FREE_BYTES"),
                            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out testFree))
                            return testFree;
                    }
                    string root = Path.GetPathRoot(_baseDir);
                    if (string.IsNullOrEmpty(root) || root.StartsWith("\\\\", StringComparison.Ordinal))
                        return -1;
                    return new DriveInfo(root).AvailableFreeSpace;
                } catch {
                    return -1;
                }
            }

            private static string FormatMB(long bytes)
            {
                if (bytes < 0)
                    return "0.0";
                return (bytes / 1024.0 / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            }

            // ************************************************************
            // staging 复制
            // ************************************************************

            // ************************************************************
            // 提交事务：完成标记 / 提交日志 / 启动恢复 / 回滚
            // ************************************************************

            private void CountDirectoryFiles(string dir, out int files, out long bytes)
            {
                files = 0;
                bytes = 0;
                if (!Directory.Exists(dir))
                    return;
                foreach (FileInfo fi in EnumerateFilesSafe(dir)) {
                    files++;
                    bytes += fi.Length;
                }
            }

            private List<MarkerDbFile> BuildKeyFiles()
            {
                List<MarkerDbFile> list = new List<MarkerDbFile>();
                foreach (string rel in new[] { "ScanPathConfig.xml", "ServersConfigPath.xml", "user-config.xml", "theme.json" }) {
                    string p = Path.Combine(_stagingDir, rel);
                    if (!File.Exists(p))
                        continue;
                    list.Add(new MarkerDbFile { File = rel, Sha256 = Sha256File(p), Bytes = new FileInfo(p).Length });
                }
                return list;
            }

            private List<MarkerPluginFile> BuildPluginFiles()
            {
                List<MarkerPluginFile> list = new List<MarkerPluginFile>();
                if (string.IsNullOrEmpty(_pendingPluginsDir) || !Directory.Exists(_pendingPluginsDir))
                    return list;
                foreach (string rel in _pendingPluginRelPaths) {
                    string srcDir = Path.Combine(_pendingPluginsDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!Directory.Exists(srcDir))
                        continue;
                    foreach (FileInfo fi in EnumerateFilesSafe(srcDir)) {
                        string inner = fi.FullName.Substring(srcDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
                        string sourceRel = rel + "/" + inner;
                        list.Add(new MarkerPluginFile {
                            SourceRel = sourceRel,
                            DestRel = "plugins/" + sourceRel,
                            Sha256 = Sha256File(fi.FullName),
                            Bytes = fi.Length
                        });
                    }
                }
                return list;
            }

            private ImportMarker BuildMarker()
            {
                int imageFiles, picFiles;
                long imageBytes, picBytes;
                CountDirectoryFiles(Path.Combine(_stagingDir, "image"), out imageFiles, out imageBytes);
                CountDirectoryFiles(Path.Combine(_stagingDir, "pic"), out picFiles, out picBytes);
                return new ImportMarker {
                    SchemaVersion = 1,
                    Stamp = _stamp,
                    ImportedAtUtc = DateTime.UtcNow.ToString("o"),
                    FilesCopied = _copiedFiles,
                    HasImageDir = Directory.Exists(Path.Combine(_stagingDir, "image")),
                    HasPicDir = Directory.Exists(Path.Combine(_stagingDir, "pic")),
                    ImageFiles = imageFiles,
                    ImageBytes = imageBytes,
                    PicFiles = picFiles,
                    PicBytes = picBytes,
                    DbFiles = _sqliteSummaries.Select(s => new MarkerDbFile {
                        File = s.File,
                        Sha256 = s.Sha256,
                        Bytes = s.Bytes
                    }).ToList(),
                    KeyFiles = BuildKeyFiles(),
                    PluginFiles = BuildPluginFiles(),
                    SourceInstallRoot = _legacyRoot
                };
            }

            private static ImportMarker TryReadMarker(string dir)
            {
                try {
                    string p = Path.Combine(dir, MarkerFileName);
                    if (!File.Exists(p))
                        return null;
                    return JsonConvert.DeserializeObject<ImportMarker>(File.ReadAllText(p));
                } catch {
                    return null;
                }
            }

            /// <summary>完成标记自身记录的数据库文件/图片目录必须都在；标记里没有 app_datas.sqlite 视为无效。</summary>
            private static bool MarkerRequiredFilesPresent(string dir, ImportMarker marker)
            {
                if (marker == null || marker.SchemaVersion != 1 || string.IsNullOrEmpty(marker.Stamp) || marker.DbFiles == null)
                    return false;
                bool hasAppDatas = false;
                foreach (MarkerDbFile db in marker.DbFiles) {
                    if (db == null || string.IsNullOrEmpty(db.File))
                        return false;
                    if (!File.Exists(Path.Combine(dir, db.File)))
                        return false;
                    if (string.Equals(db.File, "app_datas.sqlite", StringComparison.OrdinalIgnoreCase))
                        hasAppDatas = true;
                }
                if (!hasAppDatas)
                    return false;
                if (marker.HasImageDir && !Directory.Exists(Path.Combine(dir, "image")))
                    return false;
                if (marker.HasPicDir && !Directory.Exists(Path.Combine(dir, "pic")))
                    return false;
                return true;
            }

            /// <summary>普通启动时的核验（只读、只记异常日志，不删除用户数据）：若目标带完成标记，确认记录的文件仍在。</summary>
            private void ValidateMarkerIfPresent()
            {
                ImportMarker m = TryReadMarker(_targetDir);
                if (m == null)
                    return;
                // 正常启动不写 import.log（保持“二次启动 import.log 不变”），只对异常标记留痕。
                if (!MarkerRequiredFilesPresent(_targetDir, m))
                    Log("startup marker check warning: completion marker present but some recorded files/dirs are missing; existing data left untouched");
            }

            private static bool IsSafeRelativeFile(string rel)
            {
                if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel) || rel.IndexOf(':') >= 0)
                    return false;
                string[] parts = rel.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    return false;
                foreach (string part in parts) {
                    if (part == "." || part == "..")
                        return false;
                }
                return true;
            }

            private static bool SameMarkerFiles(List<MarkerDbFile> a, List<MarkerDbFile> b)
            {
                if (a == null || b == null || a.Count != b.Count)
                    return false;
                for (int i = 0; i < a.Count; i++) {
                    MarkerDbFile x = a[i], y = b[i];
                    if (x == null || y == null)
                        return false;
                    if (!string.Equals(x.File, y.File, StringComparison.OrdinalIgnoreCase)
                        || x.Bytes != y.Bytes
                        || !string.Equals(x.Sha256, y.Sha256, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }

            private static bool SameMarkerPlugins(List<MarkerPluginFile> a, List<MarkerPluginFile> b)
            {
                if (a == null || b == null || a.Count != b.Count)
                    return false;
                for (int i = 0; i < a.Count; i++) {
                    MarkerPluginFile x = a[i], y = b[i];
                    if (x == null || y == null)
                        return false;
                    if (!string.Equals(x.SourceRel, y.SourceRel, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(x.DestRel, y.DestRel, StringComparison.OrdinalIgnoreCase)
                        || x.Bytes != y.Bytes
                        || !string.Equals(x.Sha256, y.Sha256, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return true;
            }

            private static bool FileMatches(string path, string sha256, long bytes)
            {
                try {
                    if (!File.Exists(path))
                        return false;
                    if (new FileInfo(path).Length != bytes)
                        return false;
                    return string.Equals(Sha256File(path), sha256, StringComparison.OrdinalIgnoreCase);
                } catch {
                    return false;
                }
            }

            /// <summary>
            /// 提交后/恢复时共用的完整核验：journal 期望 stamp == marker schema/stamp；
            /// 逐 DB 存在 + 字节数 + SHA-256；image/pic 文件计数 + 字节总量；XML/theme 关键文件哈希；用户插件文件哈希
            /// （仍在 pending-plugins 暂存目录或已装入 plugins\ 均可）；并拒绝目标里残留任何 SQLite -wal/-shm/-journal。
            /// 任一不符返回 false 并给出 error；调用方必须按失败处理（回滚/隔离/阻断），不得宣布成功。
            /// </summary>
            private bool TryVerifyCommittedTarget(string expectedStamp, ImportMarker expected, out string error)
            {
                error = null;
                if (string.IsNullOrEmpty(expectedStamp)) {
                    error = "缺少期望的提交 stamp";
                    return false;
                }
                ImportMarker m = TryReadMarker(_targetDir);
                if (m == null) {
                    error = "完成标记缺失或无法解析";
                    return false;
                }
                if (m.SchemaVersion != 1) {
                    error = "完成标记 schema 不受支持：" + m.SchemaVersion;
                    return false;
                }
                if (!string.Equals(m.Stamp, expectedStamp, StringComparison.Ordinal)) {
                    error = "完成标记 stamp 与提交事务不一致（marker=" + m.Stamp + ", expected=" + expectedStamp + "）";
                    return false;
                }
                if (expected != null) {
                    if (!string.Equals(m.Stamp, expected.Stamp, StringComparison.Ordinal)
                        || m.SchemaVersion != expected.SchemaVersion
                        || m.FilesCopied != expected.FilesCopied
                        || m.HasImageDir != expected.HasImageDir || m.HasPicDir != expected.HasPicDir
                        || m.ImageFiles != expected.ImageFiles || m.ImageBytes != expected.ImageBytes
                        || m.PicFiles != expected.PicFiles || m.PicBytes != expected.PicBytes
                        || !SameMarkerFiles(m.DbFiles, expected.DbFiles)
                        || !SameMarkerFiles(m.KeyFiles, expected.KeyFiles)
                        || !SameMarkerPlugins(m.PluginFiles, expected.PluginFiles)) {
                        error = "提交后的完成标记与提交前构建的期望不一致";
                        return false;
                    }
                }
                if (m.DbFiles == null || m.KeyFiles == null || m.PluginFiles == null) {
                    error = "完成标记缺少文件清单（DbFiles/KeyFiles/PluginFiles）";
                    return false;
                }

                // 残留的 SQLite WAL/SHM/rollback journal 意味着目标不是同一份已 checkpoint 的静态副本，拒绝放行
                foreach (string dbName in new[] { "app_datas.sqlite", "app_configs.sqlite", "Translate.sqlite" }) {
                    foreach (string suffix in new[] { "-wal", "-shm", "-journal" }) {
                        string side = Path.Combine(_targetDir, dbName + suffix);
                        if (File.Exists(side)) {
                            error = "目标残留 SQLite 日志/WAL 文件：" + dbName + suffix;
                            return false;
                        }
                    }
                }

                bool hasAppDatas = false;
                foreach (MarkerDbFile d in m.DbFiles) {
                    if (d == null || !IsSafeRelativeFile(d.File) || string.IsNullOrEmpty(d.Sha256)) {
                        error = "完成标记的数据库条目无效";
                        return false;
                    }
                    string p = Path.Combine(_targetDir, d.File.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(p)) {
                        error = "缺少数据库文件：" + d.File;
                        return false;
                    }
                    if (new FileInfo(p).Length != d.Bytes) {
                        error = "数据库长度不一致：" + d.File;
                        return false;
                    }
                    string h = Sha256File(p);
                    if (!string.Equals(h, d.Sha256, StringComparison.OrdinalIgnoreCase)) {
                        error = "数据库 SHA-256 不一致：" + d.File;
                        return false;
                    }
                    if (string.Equals(d.File, "app_datas.sqlite", StringComparison.OrdinalIgnoreCase))
                        hasAppDatas = true;
                }
                if (!hasAppDatas) {
                    error = "完成标记未包含 app_datas.sqlite";
                    return false;
                }

                int files;
                long bytes;
                string imageDir = Path.Combine(_targetDir, "image");
                if (m.HasImageDir && !Directory.Exists(imageDir)) {
                    error = "缺少 image 目录";
                    return false;
                }
                CountDirectoryFiles(imageDir, out files, out bytes);
                if (!m.HasImageDir && files > 0) {
                    error = "完成标记未声明 image 目录但目标存在图片文件";
                    return false;
                }
                if (files != m.ImageFiles || bytes != m.ImageBytes) {
                    error = "image 文件计数/字节不一致（实际 " + files + "/" + bytes + "，marker " + m.ImageFiles + "/" + m.ImageBytes + "）";
                    return false;
                }
                string picDir = Path.Combine(_targetDir, "pic");
                if (m.HasPicDir && !Directory.Exists(picDir)) {
                    error = "缺少 pic 目录";
                    return false;
                }
                CountDirectoryFiles(picDir, out files, out bytes);
                if (!m.HasPicDir && files > 0) {
                    error = "完成标记未声明 pic 目录但目标存在图片文件";
                    return false;
                }
                if (files != m.PicFiles || bytes != m.PicBytes) {
                    error = "pic 文件计数/字节不一致（实际 " + files + "/" + bytes + "，marker " + m.PicFiles + "/" + m.PicBytes + "）";
                    return false;
                }

                foreach (MarkerDbFile k in m.KeyFiles) {
                    if (k == null || !IsSafeRelativeFile(k.File) || string.IsNullOrEmpty(k.Sha256)) {
                        error = "完成标记的 XML/JSON 关键文件条目无效";
                        return false;
                    }
                    string p = Path.Combine(_targetDir, k.File.Replace('/', Path.DirectorySeparatorChar));
                    if (!FileMatches(p, k.Sha256, k.Bytes)) {
                        error = "XML/JSON 关键文件核验失败：" + k.File;
                        return false;
                    }
                }

                string pendingDir = Path.Combine(_importDir, "pending-plugins-" + m.Stamp);
                foreach (MarkerPluginFile pf in m.PluginFiles) {
                    if (pf == null || !IsSafeRelativeFile(pf.SourceRel) || !IsSafeRelativeFile(pf.DestRel) || string.IsNullOrEmpty(pf.Sha256)) {
                        error = "完成标记的用户插件条目无效";
                        return false;
                    }
                    string dest = Path.Combine(_baseDir, pf.DestRel.Replace('/', Path.DirectorySeparatorChar));
                    string pending = Path.Combine(pendingDir, pf.SourceRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!FileMatches(dest, pf.Sha256, pf.Bytes) && !FileMatches(pending, pf.Sha256, pf.Bytes)) {
                        error = "用户插件文件核验失败：" + pf.DestRel;
                        return false;
                    }
                }
                return true;
            }

            /// <summary>提交后的成功路径核验：失败抛异常，由调用方回滚（绝不把未通过核验的副本当成功）。</summary>
            private void VerifyCommittedCopy(ImportMarker expected)
            {
                string error;
                if (!TryVerifyCommittedTarget(_stamp, expected, out error))
                    throw new IOException("提交后核验失败：" + error);
            }

            private bool IsUnderDataRoot(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return false;
                try {
                    string root = Path.GetFullPath(_dataRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string full = Path.GetFullPath(path);
                    return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
                } catch {
                    return false;
                }
            }

            private void WriteCommitJournal(CommitJournal j)
            {
                Directory.CreateDirectory(_importDir);
                WriteDurableAtomic(_commitJournalPath, JsonConvert.SerializeObject(j, Formatting.Indented));
            }

            // ************************************************************
            // 落盘持久化：Flush(true) / FlushFileBuffers 目录 / 临时文件 + 原子替换
            // ************************************************************

            private const uint GENERIC_READ = 0x80000000;
            private const uint GENERIC_WRITE = 0x40000000;
            private const uint FILE_SHARE_READ_WRITE_DELETE = 0x7;
            private const uint OPEN_EXISTING = 3;
            private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool FlushFileBuffers(IntPtr hFile);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr hObject);

            /// <summary>把目录项（创建/改名/删除）刷到磁盘。尽力而为：不支持目录刷盘的卷上忽略失败。</summary>
            private static void FlushDirectoryDurable(string dir)
            {
                try {
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        return;
                    IntPtr h = CreateFileW(dir, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ_WRITE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
                    if (h == IntPtr.Zero || h == new IntPtr(-1))
                        return;
                    try {
                        FlushFileBuffers(h);
                    } finally {
                        CloseHandle(h);
                    }
                } catch {
                    // 目录持久化是 best-effort；数据/标记/日志文件本身的写穿透见 WriteDurableAtomic
                }
            }

            /// <summary>把已复制的文件内容刷到磁盘（FlushFileBuffers）。只读属性文件先去掉只读再刷新；失败不影响复制校验结果。</summary>
            private static void FlushFileDurable(string path)
            {
                for (int attempt = 0; attempt < 2; attempt++) {
                    try {
                        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                            fs.Flush(true);
                        }
                        return;
                    } catch {
                        try {
                            FileAttributes attr = File.GetAttributes(path);
                            if ((attr & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
                        } catch {
                            return;
                        }
                    }
                }
            }

            /// <summary>
            /// 关键元数据（完成标记 / 预写清单 / 提交 journal / 正式清单）：写临时文件 → Flush(true) → 原子替换目标文件 → 刷目录项。
            /// 写失败会抛异常，调用方不得忽略。绝不用裸 File.WriteAllText 写这些文件。
            /// </summary>
            private static void WriteDurableAtomic(string path, string content)
            {
                string dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir))
                    throw new IOException("路径缺少所在目录：" + path);
                Directory.CreateDirectory(dir);
                string tmp = path + ".tmp-" + Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                try {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                    using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true);
                    }
                    try {
                        if (File.Exists(path))
                            File.Replace(tmp, path, null);
                        else
                            File.Move(tmp, path);
                    } catch (IOException) {
                        if (File.Exists(path))
                            File.Delete(path);
                        File.Move(tmp, path);
                    }
                    FlushDirectoryDurable(dir);
                } finally {
                    try {
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    } catch {
                    }
                }
            }

            private void DeleteCommitJournalQuiet()
            {
                try {
                    if (File.Exists(_commitJournalPath))
                        File.Delete(_commitJournalPath);
                } catch {
                }
            }

            /// <summary>测试故障注入：仅当同时设置了 fixture override（ReelIsle_LEGACY_INSTALL_ROOT）时生效。</summary>
            private void TestFault(string name, bool throwIo)
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvInstallRoot)))
                    return;
                string f = Environment.GetEnvironmentVariable("ReelIsle_LEGACY_TEST_FAULT");
                if (string.IsNullOrWhiteSpace(f) || !string.Equals(f.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return;
                Log("TEST FAULT injected: " + name + (throwIo ? " (IOException)" : " (process exit 77)"));
                if (throwIo)
                    throw new IOException("injected test fault: " + name);
                Environment.Exit(77);
            }

            /// <summary>
            /// 启动时（拿到迁移互斥体之后、判断 newDb 之前）处理上次未收尾的提交：
            /// - 目标带有效完成标记 + 新库：提交实际已完成，补齐收尾（并入旧目标内容/安装待装插件/清日志）并告知调用方；
            /// - 目标有新库但无有效完成标记：不可信的不完整副本 → 整体隔离，恢复旧目标，重试导入；
            /// - 尚未切换：恢复被改名的旧目标目录、删除 staging，清除日志后重新完整导入。
            /// 任何无法安全恢复的情况都保留事务日志并返回 false（不会把可疑目录当成功初始化）。
            /// </summary>
            private bool RecoverPendingCommit()
            {
                if (!File.Exists(_commitJournalPath))
                    return false;
                CommitJournal j = null;
                try {
                    j = JsonConvert.DeserializeObject<CommitJournal>(File.ReadAllText(_commitJournalPath));
                } catch (Exception ex) {
                    Log("recovery: commit journal unreadable: " + ex.Message);
                }
                if (j == null || string.IsNullOrEmpty(j.TargetDir) || string.IsNullOrEmpty(j.Stamp)) {
                    DeleteCommitJournalQuiet();
                    return false;
                }
                if (!string.Equals(NormalizeDir(j.TargetDir), NormalizeDir(_targetDir), StringComparison.OrdinalIgnoreCase)
                    || !IsUnderDataRoot(j.StagingDir)
                    || (!string.IsNullOrEmpty(j.PreservedDir) && !IsUnderDataRoot(j.PreservedDir))) {
                    Log("recovery: commit journal paths are unexpected; ignored");
                    DeleteCommitJournalQuiet();
                    return false;
                }
                string target = j.TargetDir;
                string staging = j.StagingDir;
                string preserved = j.PreservedDir;
                Log("recovery: pending commit journal found: stamp=" + j.Stamp + " state=" + j.State + " target=" + target);
                bool targetHasDb = File.Exists(Path.Combine(target, "app_datas.sqlite"));
                ImportMarker marker = null;

                if (targetHasDb) {
                    // 恢复绝不只看“标记/文件存在”：与成功提交共用同一 TryVerifyCommittedTarget——
                    // journal stamp == marker schema/stamp、逐 DB 长度+SHA-256、image/pic 文件计数+字节、XML/theme 哈希、
                    // 用户插件文件哈希、且不得残留 -wal/-shm/-journal。任一不符即视为未核验副本，隔离并恢复旧目标重试。
                    string verifyError;
                    if (TryVerifyCommittedTarget(j.Stamp, null, out verifyError)) {
                        marker = TryReadMarker(target);
                        Log("recovery: target passed full completion verification (stamp + db sha256 + image/pic totals + key files + plugins); finalizing interrupted commit");
                        try {
                            if (!string.IsNullOrEmpty(preserved) && Directory.Exists(preserved)) {
                                _preservedDir = preserved;
                                MergePreservedDirectory(preserved, j.Stamp);
                                _preservedDir = null;
                            }
                        } catch (Exception ex) {
                            Log("recovery: merge preserved contents warning: " + ex.Message);
                        }
                        try {
                            string pending = Path.Combine(_importDir, "pending-plugins-" + j.Stamp);
                            InstallPendingPluginsFromDir(pending);
                        } catch (Exception ex) {
                            Log("recovery: pending plugin install warning: " + ex.Message);
                        }
                        EnsureManifestAfterRecovery(j.Stamp, marker);
                        DeleteCommitJournalQuiet();
                        Log("recovery: finalized committed import for stamp=" + j.Stamp);
                        return true;
                    }

                    Log("recovery: target failed completion verification: " + verifyError + "; quarantining it");
                    string q = Path.Combine(_importDir, "failed-unverified-" + j.Stamp);
                    try {
                        Directory.CreateDirectory(_importDir);
                        if (Directory.Exists(q))
                            DeleteDirectoryQuiet(q);
                        Directory.Move(target, q);
                        FlushDirectoryDurable(_dataRoot);
                        Log("recovery: unverified target quarantined to " + q + " (reason: " + verifyError + ")");
                        targetHasDb = false;
                    } catch (Exception ex) {
                        Log("recovery: quarantine of unverified target failed: " + ex.Message);
                        return false; // 保留事务日志，下一次启动继续尝试恢复；Execute 会阻断启动
                    }
                }

                // 未切换完成（或刚隔离了不可信目标）：恢复被改名保留的旧目标
                try {
                    if (!string.IsNullOrEmpty(preserved) && Directory.Exists(preserved) && !Directory.Exists(target)) {
                        Directory.Move(preserved, target);
                        Log("recovery: restored pre-existing target dir from " + preserved);
                    }
                } catch (Exception ex) {
                    Log("recovery: restore pre-existing target failed: " + ex.Message);
                    return false; // 保留日志与备份，下次继续恢复
                }
                try {
                    if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging)) {
                        DeleteDirectoryQuiet(staging);
                        Log("recovery: removed interrupted staging: " + staging);
                    }
                } catch (Exception ex) {
                    Log("recovery: staging cleanup warning: " + ex.Message);
                }
                if (!string.IsNullOrEmpty(preserved) && Directory.Exists(preserved)) {
                    _warnings.Add("恢复回滚后保留了旧目标的备份目录：" + preserved);
                    Log("recovery: backup dir kept for manual inspection: " + preserved);
                }
                DeleteCommitJournalQuiet();
                Log("recovery: rolled back interrupted commit; import will be retried");
                return false;
            }

            /// <summary>把提交前已存在目标目录（仅被拦截启动留下的 log\ 等）中的不冲突项并入新目标。</summary>
            private void MergePreservedDirectory(string preservedDir, string stamp)
            {
                if (string.IsNullOrEmpty(preservedDir) || !Directory.Exists(preservedDir))
                    return;
                if (!IsUnderDataRoot(preservedDir)) {
                    _warnings.Add("提交前目标备份目录不在 data 根下，未处理：" + preservedDir);
                    return;
                }
                try {
                    MergePreservedEntries(preservedDir, _targetDir, "");
                    RemoveEmptyDirectoriesQuiet(preservedDir);
                } catch (Exception ex) {
                    _warnings.Add("合并提交前目标目录内容失败：" + ex.Message);
                    Log("merge preserved contents failed: " + ex.Message);
                }
                try {
                    if (Directory.Exists(preservedDir) && !Directory.EnumerateFileSystemEntries(preservedDir).Any()) {
                        Directory.Delete(preservedDir, false);
                        Log("preserved target dir merged and removed: " + preservedDir);
                    } else if (Directory.Exists(preservedDir)) {
                        _warnings.Add("提交前目标目录的部分项目未并入（同名冲突或失败），已保留在备份目录：" + preservedDir);
                        Log("preserved target dir kept (conflicts): " + preservedDir);
                    }
                } catch (Exception ex) {
                    _warnings.Add("清理已合并的旧目标目录失败：" + ex.Message);
                }
            }

            private void MergePreservedEntries(string srcDir, string dstDir, string relPrefix)
            {
                foreach (string file in Directory.GetFiles(srcDir)) {
                    string name = Path.GetFileName(file);
                    string dst = Path.Combine(dstDir, name);
                    if (File.Exists(dst) || Directory.Exists(dst)) {
                        _warnings.Add("提交前目标内容与导入副本同名，留在备份目录：" + relPrefix + name);
                        continue;
                    }
                    try {
                        File.Move(file, dst);
                    } catch (Exception ex) {
                        _warnings.Add("并入提交前目标文件失败：" + relPrefix + name + "：" + ex.Message);
                    }
                }
                foreach (string dir in Directory.GetDirectories(srcDir)) {
                    string name = Path.GetFileName(dir);
                    string dst = Path.Combine(dstDir, name);
                    if (File.Exists(dst)) {
                        _warnings.Add("提交前目标目录项与导入副本同名，留在备份目录：" + relPrefix + name);
                        continue;
                    }
                    if (!Directory.Exists(dst)) {
                        try {
                            Directory.Move(dir, dst);
                            continue;
                        } catch {
                            try {
                                Directory.CreateDirectory(dst);
                            } catch (Exception ex) {
                                _warnings.Add("并入提交前目标目录失败：" + relPrefix + name + "：" + ex.Message);
                                continue;
                            }
                        }
                    }
                    MergePreservedEntries(dir, dst, relPrefix + name + "/");
                }
            }

            /// <summary>合并后清掉备份目录里已经搬空的子目录（仅删空目录），让备份根目录可以被整体清理。</summary>
            private static void RemoveEmptyDirectoriesQuiet(string dir)
            {
                try {
                    foreach (string sub in Directory.GetDirectories(dir))
                        RemoveEmptyDirectoriesQuiet(sub);
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir, false);
                } catch {
                    // 清理空目录失败不影响后续“备份目录保留并记 warning”的保守处理
                }
            }

            /// <summary>恢复时安装上次已暂存但尚未装入 plugins\ 的用户额外插件（不覆盖新包同名项）。</summary>
            private void InstallPendingPluginsFromDir(string pendingDir)
            {
                if (string.IsNullOrEmpty(pendingDir) || !Directory.Exists(pendingDir))
                    return;
                foreach (string type in new[] { "themes", "crawlers" }) {
                    string typeSrc = Path.Combine(pendingDir, type);
                    if (!Directory.Exists(typeSrc))
                        continue;
                    foreach (string src in Directory.GetDirectories(typeSrc)) {
                        string name = Path.GetFileName(src);
                        string dst = Path.Combine(_baseDir, "plugins", type, name);
                        if (Directory.Exists(dst) || File.Exists(dst)) {
                            Log("recovery plugin skipped (new baseline exists): " + type + "/" + name);
                            continue;
                        }
                        try {
                            Directory.CreateDirectory(Path.GetDirectoryName(dst));
                            Directory.Move(src, dst);
                            Log("recovery plugin installed: " + type + "/" + name);
                        } catch (Exception ex) {
                            Log("recovery plugin install failed: " + type + "/" + name + "：" + ex.Message);
                        }
                    }
                }
            }

            /// <summary>切换前失败：恢复被改名的旧目标目录（仅当目标当前不存在）、删除事务日志；staging 由 QuarantineStaging 隔离。</summary>
            private void RollbackBeforeSwitch()
            {
                try {
                    if (!string.IsNullOrEmpty(_preservedDir) && Directory.Exists(_preservedDir) && !Directory.Exists(_targetDir)) {
                        Directory.Move(_preservedDir, _targetDir);
                        Log("rollback: restored pre-existing target dir from " + _preservedDir);
                        _preservedDir = null;
                    }
                } catch (Exception ex) {
                    Log("rollback: restore pre-existing target failed: " + ex.Message + "; commit journal kept for next-start recovery");
                    return; // 保留事务日志，下次启动 RecoverPendingCommit 恢复旧目标并重试
                }
                DeleteCommitJournalQuiet();
                _preservedDir = null;
            }

            /// <summary>已切换但未通过提交后核验：移除完成标记、隔离未通过核验的副本、恢复旧目标目录。</summary>
            private void RollbackSwitchedUnverified()
            {
                try {
                    // 先移除完成标记，确保即使后续移动失败，下次恢复也不会把未通过核验的副本当作成功
                    string m = Path.Combine(_targetDir, MarkerFileName);
                    if (File.Exists(m))
                        File.Delete(m);
                } catch (Exception ex) {
                    Log("rollback: removing completion marker failed: " + ex.Message);
                }
                try {
                    string failedDir = Path.Combine(_importDir, "failed-unverified-" + _stamp);
                    if (Directory.Exists(_targetDir)) {
                        Directory.CreateDirectory(_importDir);
                        if (Directory.Exists(failedDir))
                            DeleteDirectoryQuiet(failedDir);
                        Directory.Move(_targetDir, failedDir);
                        Log("rollback: unverified target isolated to " + failedDir);
                    }
                    if (!string.IsNullOrEmpty(_preservedDir) && Directory.Exists(_preservedDir) && !Directory.Exists(_targetDir)) {
                        Directory.Move(_preservedDir, _targetDir);
                        Log("rollback: restored pre-existing target dir from " + _preservedDir);
                        _preservedDir = null;
                    }
                    DeleteCommitJournalQuiet();
                } catch (Exception ex) {
                    Log("rollback (switched-unverified) failed: " + ex.Message + "; commit journal kept for next-start recovery");
                }
                _stagingDir = null;
            }

            private void CleanupStaleStaging()
            {
                if (!Directory.Exists(_dataRoot))
                    return;
                foreach (string dir in Directory.GetDirectories(_dataRoot, ".legacy_import_staging_*")) {
                    // 只清理本程序命名的 staging，且要求它在 data 根下
                    string full = Path.GetFullPath(dir);
                    string parent = Path.GetFullPath(_dataRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!full.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                        continue;
                    DeleteDirectoryQuiet(full);
                }
                if (Directory.Exists(_importDir)) {
                    foreach (string dir in Directory.GetDirectories(_importDir, "pending-plugins-*")) {
                        // 上次导入若已成功，pending 目录会被移走/清空；残留的可直接清理
                        DeleteDirectoryQuiet(dir);
                    }
                }
            }

            private void CopyStagedRootFile(string relativeName)
            {
                string src = Path.Combine(_legacyDataDir, relativeName);
                if (!File.Exists(src))
                    return;
                CopyAndVerify(src, Path.Combine(_stagingDir, relativeName), relativeName, false);
            }

            private void CopyStagedDirectory(string relativeDir, bool isImageData)
            {
                string srcDir = Path.Combine(_legacyDataDir, relativeDir);
                if (!Directory.Exists(srcDir))
                    return;
                string dstDir = Path.Combine(_stagingDir, relativeDir);
                Directory.CreateDirectory(dstDir);
                long beforeFiles = _copiedFiles;
                long beforeBytes = _copiedBytes;
                foreach (FileInfo fi in EnumerateFilesSafe(srcDir)) {
                    string rel = relativeDir + Path.DirectorySeparatorChar + fi.FullName.Substring(srcDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    CopyAndVerify(fi.FullName, Path.Combine(_stagingDir, rel), rel, false);
                    if (_copiedFiles % ProgressEveryFiles == 0)
                        Log("copied " + _copiedFiles + " files (" + FormatMB(_copiedBytes) + " MB)");
                }
                if (isImageData) {
                    _copiedImageFiles += (int)(_copiedFiles - beforeFiles);
                    _copiedImageBytes += _copiedBytes - beforeBytes;
                }
            }

            private void CopyAndVerify(string source, string dest, string relativeForLog, bool isPlugin)
            {
                string srcHash = Sha256File(source);
                long srcLen = new FileInfo(source).Length;
                string parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.Copy(source, dest, false);
                FileInfo dstInfo = new FileInfo(dest);
                if (dstInfo.Length != srcLen)
                    throw new IOException("复制后长度不一致：" + relativeForLog);
                string dstHash = Sha256File(dest);
                if (!string.Equals(srcHash, dstHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("复制后 SHA-256 不一致：" + relativeForLog);
                FlushFileDurable(dest); // 写穿透：数据先落盘，之后才可能写完成标记/提交 journal

                _copiedFiles++;
                _copiedBytes += srcLen;
                if (relativeForLog.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                    relativeForLog.EndsWith(".sqlite-wal", StringComparison.OrdinalIgnoreCase) ||
                    relativeForLog.EndsWith(".sqlite-shm", StringComparison.OrdinalIgnoreCase) ||
                    relativeForLog.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                    relativeForLog.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    _verifiedSqliteFiles.Add(relativeForLog + ":" + srcLen + ":" + srcHash);
            }

            private static string Sha256File(string path)
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (SHA256 sha = SHA256.Create()) {
                    byte[] hash = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(hash.Length * 2);
                    foreach (byte b in hash)
                        sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }

            // ************************************************************
            // SQLite 校验 + 路径改写
            // ************************************************************

            private void VerifyAndRewriteDatabases()
            {
                foreach (string db in new[] { "app_datas.sqlite", "app_configs.sqlite", "Translate.sqlite" }) {
                    string staged = Path.Combine(_stagingDir, db);
                    if (!File.Exists(staged))
                        continue;
                    SqliteSummary summary = new SqliteSummary {
                        File = db,
                        TableRows = new Dictionary<string, long>()
                    };
                    using (SQLiteConnection conn = new SQLiteConnection("Data Source=" + staged + ";Version=3;Pooling=False;FailIfMissing=True")) {
                        conn.Open();
                        using (SQLiteCommand cmd = new SQLiteCommand("PRAGMA integrity_check;", conn)) {
                            object value = cmd.ExecuteScalar();
                            string result = Convert.ToString(value);
                            summary.IntegrityCheck = result;
                            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException(db + " 完整性检查未通过：" + (result ?? "<null>"));
                        }

                        List<string> tables = new List<string>();
                        using (SQLiteCommand cmd = new SQLiteCommand("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;", conn))
                        using (SQLiteDataReader reader = cmd.ExecuteReader()) {
                            while (reader.Read())
                                tables.Add(reader.GetString(0));
                        }
                        foreach (string table in tables) {
                            using (SQLiteCommand cmd = new SQLiteCommand("SELECT COUNT(*) FROM \"" + table.Replace("\"", "\"\"") + "\";", conn)) {
                                object v = cmd.ExecuteScalar();
                                summary.TableRows[table] = v == null || v == DBNull.Value ? 0 : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
                            }
                        }

                        if (db == "app_configs.sqlite")
                            RewriteConfigPaths(conn);

                        try {
                            using (SQLiteCommand cmd = new SQLiteCommand("PRAGMA wal_checkpoint(TRUNCATE);", conn))
                                cmd.ExecuteNonQuery();
                        } catch {
                            // 非 WAL 模式等：忽略
                        }
                        conn.Close();
                    }
                    // checkpoint + close 后 staging 的 DB 不应再残留 WAL/SHM/journal：非空残留说明未成功 checkpoint，拒绝提交
                    foreach (string suffix in new[] { "-wal", "-shm", "-journal" }) {
                        string side = staged + suffix;
                        if (!File.Exists(side))
                            continue;
                        if (new FileInfo(side).Length > 0)
                            throw new InvalidDataException(db + " 在 checkpoint 后仍残留非空 " + suffix + "，已停止提交");
                        File.Delete(side);
                    }
                    summary.Bytes = new FileInfo(staged).Length;
                    summary.Sha256 = Sha256File(staged);
                    _sqliteSummaries.Add(summary);
                    Log("sqlite " + db + ": integrity_check=" + summary.IntegrityCheck + ", bytes=" + summary.Bytes + ", tables=" + summary.TableRows.Count);
                }
            }

            private void RewriteConfigPaths(SQLiteConnection conn)
            {
                List<KeyValuePair<string, string>> updates = new List<KeyValuePair<string, string>>();
                using (SQLiteCommand cmd = new SQLiteCommand("SELECT ConfigName, ConfigValue FROM app_configs WHERE ConfigName IN ('WindowConfig.Settings','FFmpegConfig');", conn))
                using (SQLiteDataReader reader = cmd.ExecuteReader()) {
                    while (reader.Read()) {
                        string configName = reader.IsDBNull(0) ? null : reader.GetString(0);
                        string configValue = reader.IsDBNull(1) ? null : reader.GetString(1);
                        if (string.IsNullOrEmpty(configName) || string.IsNullOrEmpty(configValue))
                            continue;
                        JObject obj;
                        try {
                            obj = JObject.Parse(configValue);
                        } catch {
                            _warnings.Add("配置 " + configName + " 不是合法 JSON，未改写路径");
                            continue;
                        }
                        bool changed = false;
                        foreach (JProperty prop in obj.Properties().ToList()) {
                            if (prop.Value.Type != JTokenType.String)
                                continue;
                            string s = (string)prop.Value;
                            if (configName == "WindowConfig.Settings" && prop.Name == "PicPathJson") {
                                string rewritten = RewriteEmbeddedJsonPaths(s, configName + ".PicPathJson");
                                if (!ReferenceEquals(rewritten, s) && rewritten != s) {
                                    prop.Value = rewritten;
                                    changed = true;
                                }
                            } else if (configName == "WindowConfig.Settings" || (configName == "FFmpegConfig" && prop.Name == "Path")) {
                                // PicPathJson 内部的 Absolute 单独递归处理；NFOSavePath 是应用可写目录；其余（FFmpeg/VideoPlayer/自定义工具）按只读处理
                                bool writable = configName == "WindowConfig.Settings" && prop.Name == "NFOSavePath";
                                string rw = RewritePathPrefix(s, out bool did, writable);
                                if (did) {
                                    prop.Value = rw;
                                    changed = true;
                                    _rewrittenFields.Add(configName + "." + prop.Name);
                                }
                            }
                        }
                        if (changed)
                            updates.Add(new KeyValuePair<string, string>(configName, obj.ToString(Formatting.None)));
                    }
                }
                foreach (KeyValuePair<string, string> pair in updates) {
                    using (SQLiteCommand update = new SQLiteCommand("UPDATE app_configs SET ConfigValue=@value WHERE ConfigName=@name;", conn)) {
                        update.Parameters.AddWithValue("@value", pair.Value);
                        update.Parameters.AddWithValue("@name", pair.Key);
                        update.ExecuteNonQuery();
                    }
                }
            }

            /// <summary>PicPathJson 是「JSON 字符串装在 JSON 字符串里」：解析内层，改写所有以旧安装根开头的绝对路径。</summary>
            private string RewriteEmbeddedJsonPaths(string json, string fieldLabel)
            {
                try {
                    JToken token = JToken.Parse(json);
                    bool changed = RewriteTokenPaths(token, fieldLabel);
                    return changed ? token.ToString(Formatting.None) : json;
                } catch {
                    _warnings.Add("无法解析 " + fieldLabel + " 内的 JSON，未改写其中的路径");
                    return json;
                }
            }

            private bool RewriteTokenPaths(JToken token, string fieldLabel)
            {
                bool changed = false;
                if (token is JObject) {
                    foreach (JProperty prop in ((JObject)token).Properties().ToList()) {
                        if (prop.Value.Type == JTokenType.String) {
                            string value = (string)prop.Value;
                            // PicPathJson.Absolute 是应用写图片的目录：必须映射到新根（可写应用路径），其余嵌套相对配置按只读规则
                            bool absolutePic = fieldLabel.Equals("WindowConfig.Settings.PicPathJson", StringComparison.OrdinalIgnoreCase)
                                && prop.Name.Equals("Absolute", StringComparison.OrdinalIgnoreCase);
                            string rw = RewritePathPrefix(value, out bool did, absolutePic);
                            if (did) {
                                prop.Value = rw;
                                _rewrittenFields.Add(fieldLabel + "." + prop.Name);
                                changed = true;
                            }
                        } else if (prop.Value is JObject) {
                            if (RewriteTokenPaths(prop.Value, fieldLabel + "." + prop.Name))
                                changed = true;
                        }
                    }
                } else if (token is JArray) {
                    JArray arr = (JArray)token;
                    for (int i = 0; i < arr.Count; i++) {
                        if (arr[i].Type == JTokenType.String) {
                            string rw = RewritePathPrefix((string)arr[i], out bool did, false);
                            if (did) {
                                arr[i] = rw;
                                changed = true;
                            }
                        } else if (arr[i] is JObject) {
                            if (RewriteTokenPaths(arr[i], fieldLabel + "[" + i + "]"))
                                changed = true;
                        }
                    }
                }
                return changed;
            }

            private static bool TryGetRelativeSuffix(string value, string root, out string suffix)
            {
                suffix = null;
                if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(root))
                    return false;
                string r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (value.Length < r.Length || !value.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (value.Length == r.Length) {
                    suffix = "";
                    return true;
                }
                char next = value[r.Length];
                if (next != '\\' && next != '/')
                    return false;
                suffix = value.Substring(r.Length);
                return true;
            }

            /// <summary>
            /// 区分“可写应用路径”与“只读外部工具路径”：
            /// - writable=true（PicPathJson.Absolute、NFOSavePath）：位于旧安装根/旧用户数据下的路径必须映射到新根
            ///   （旧用户数据 → 新 data\&lt;user&gt;；旧安装其它位置 → 新安装根），并登记到 _writableRemaps 由 MaterializeWritableRemaps()
            ///   复制旧目录/文件（保留空目录；旧不存在时创建目标目录）。绝不保留旧根可写路径让新版写旧安装。
            /// - writable=false（FFmpegConfig.Path、VideoPlayerPath、未知自定义工具等只读路径）：仅当新根下映射目标实际存在才改写，
            ///   否则保留旧绝对路径（旧安装只读保留，这些路径不会被新版写入）。
            /// - 外部路径（不在旧安装根/旧用户数据下）一律不改写。
            /// </summary>
            private string RewritePathPrefix(string value, out bool changed, bool writable)
            {
                changed = false;
                if (string.IsNullOrEmpty(value))
                    return value;
                string suffix;
                string mapped;
                if (TryGetRelativeSuffix(value, _legacyDataDir, out suffix)) {
                    mapped = _targetDir + suffix; // 旧安装 data\<user> 下的受管用户数据 → 新 data\<user>
                } else if (TryGetRelativeSuffix(value, _legacyRoot, out suffix)) {
                    mapped = _baseDir + suffix;   // 旧安装根下其它位置 → 新安装根
                } else {
                    return value;                 // 外部路径
                }
                if (writable) {
                    changed = true;
                    _writableRemaps.Add(new KeyValuePair<string, string>(value, mapped));
                    return mapped;
                }
                // 只读工具/资源：映射目标真实存在才改写；否则保留旧只读绝对路径（旧安装保留可回滚，不写）
                string probe = mapped.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrEmpty(probe) || !(File.Exists(probe) || Directory.Exists(probe)))
                    return value;
                changed = true;
                return mapped;
            }

            /// <summary>
            /// 把配置里已映射的可写应用目录/文件落实到新根：
            /// - 目标在新 data\&lt;user&gt; 下：写入 staging 对应位置（空目录也创建；旧目录已有文件逐个补拷并校验/刷盘；旧缺失时按目录形态创建）；
            ///   随整目录切换一起原子进入新 data，配置指向的路径必定真实存在。
            /// - 目标在新安装根下（旧安装根内、用户数据外的可写目录，如自定义 NFO 目录）：在安装根下创建/复制（新目录，旧树只读）。
            /// 旧安装树不做任何写入。
            /// </summary>
            private void MaterializeWritableRemaps()
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> kv in _writableRemaps) {
                    string oldValue = kv.Key ?? "";
                    string mappedValue = kv.Value ?? "";
                    string oldPath = oldValue.TrimEnd('\\', '/');
                    string mappedPath = mappedValue.TrimEnd('\\', '/');
                    if (oldPath.Length == 0 || mappedPath.Length == 0)
                        continue;

                    bool inTarget = mappedPath.Equals(_targetDir, StringComparison.OrdinalIgnoreCase)
                        || (mappedPath.Length > _targetDir.Length && mappedPath.StartsWith(_targetDir, StringComparison.OrdinalIgnoreCase)
                            && (mappedPath[_targetDir.Length] == '\\' || mappedPath[_targetDir.Length] == '/'));
                    bool inBase = !inTarget && (mappedPath.Equals(_baseDir, StringComparison.OrdinalIgnoreCase)
                        || (mappedPath.Length > _baseDir.Length && mappedPath.StartsWith(_baseDir, StringComparison.OrdinalIgnoreCase)
                            && (mappedPath[_baseDir.Length] == '\\' || mappedPath[_baseDir.Length] == '/')));
                    if (!inTarget && !inBase) {
                        _warnings.Add("可写路径映射目标不在新安装/新数据根下，未创建：" + mappedValue);
                        continue;
                    }

                    string destRoot;
                    string destPath;
                    if (inTarget) {
                        string rel = mappedPath.Substring(_targetDir.Length).TrimStart('\\', '/');
                        string relStage = rel.Replace('/', Path.DirectorySeparatorChar);
                        destRoot = _stagingDir;
                        destPath = string.IsNullOrEmpty(relStage) ? _stagingDir : Path.Combine(_stagingDir, relStage);
                        if (!seen.Add("T|" + destPath))
                            continue;
                    } else {
                        string rel = mappedPath.Substring(_baseDir.Length).TrimStart('\\', '/');
                        destRoot = _baseDir;
                        destPath = string.IsNullOrEmpty(rel) ? _baseDir : Path.Combine(_baseDir, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (!seen.Add("B|" + destPath))
                            continue;
                    }
                    string logRel = destPath.Substring(destRoot.Length).TrimStart('\\', '/');

                    bool oldIsDir = Directory.Exists(oldPath);
                    bool oldIsFile = File.Exists(oldPath);
                    if (oldIsDir) {
                        if (inTarget)
                            MirrorWritableDirectoryToStaging(oldPath, destPath, logRel);
                        else
                            MirrorWritableDirectoryToBase(oldPath, destPath, logRel);
                    } else if (oldIsFile) {
                        if (!File.Exists(destPath)) {
                            if (inTarget) {
                                Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                                CopyAndVerify(oldPath, destPath, "writable/" + logRel, false);
                            } else {
                                Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                                File.Copy(oldPath, destPath, false);
                                FlushFileDurable(destPath);
                                Log("materialized writable file under new install root: " + logRel);
                            }
                        }
                    } else {
                        // 旧路径不存在：按目录形态（结尾分隔符 / 无扩展名 / pic|image 等已知目录）在新根创建目录，保证可写路径落在新根
                        string trimmedName = Path.GetFileName(oldPath);
                        bool looksDir = oldValue.EndsWith("\\") || oldValue.EndsWith("/")
                            || string.IsNullOrEmpty(Path.GetExtension(oldPath))
                            || trimmedName.Equals("pic", StringComparison.OrdinalIgnoreCase)
                            || trimmedName.Equals("image", StringComparison.OrdinalIgnoreCase)
                            || trimmedName.Equals("pictures", StringComparison.OrdinalIgnoreCase)
                            || trimmedName.Equals("pics", StringComparison.OrdinalIgnoreCase);
                        if (looksDir && !File.Exists(destPath)) {
                            Directory.CreateDirectory(destPath);
                            Log("created writable directory for remapped config: " + (inTarget ? "data/" + logRel : "install/" + logRel));
                        }
                    }
                    if (inTarget)
                        FlushDirectoryDurable(string.IsNullOrEmpty(logRel) ? _stagingDir : Path.GetDirectoryName(destPath));
                }
            }

            private void MirrorWritableDirectoryToStaging(string oldDir, string stageDir, string logRel)
            {
                Directory.CreateDirectory(stageDir);
                MirrorDirectoryStructure(oldDir, stageDir, logRel, true);
            }

            private void MirrorWritableDirectoryToBase(string oldDir, string destDir, string logRel)
            {
                Directory.CreateDirectory(destDir);
                MirrorDirectoryStructure(oldDir, destDir, logRel, false);
                Log("materialized writable directory under new install root: " + logRel);
            }

            /// <summary>递归镜像目录结构：创建所有子目录（含空目录），缺失的文件补拷（staging 内走校验计数；新安装根内不计数）。</summary>
            private void MirrorDirectoryStructure(string oldDir, string destDir, string logRel, bool stagingTarget)
            {
                Directory.CreateDirectory(destDir);
                foreach (string sub in Directory.GetDirectories(oldDir)) {
                    string name = Path.GetFileName(sub);
                    MirrorDirectoryStructure(sub, Path.Combine(destDir, name), (logRel.Length > 0 ? logRel + "/" : "") + name, stagingTarget);
                }
                foreach (string file in Directory.GetFiles(oldDir)) {
                    string name = Path.GetFileName(file);
                    string dst = Path.Combine(destDir, name);
                    if (File.Exists(dst))
                        continue; // 已在 staging 由 CopyStagedDirectory 复制校验过（或先前已复制）
                    if (stagingTarget) {
                        CopyAndVerify(file, dst, "writable/" + ((logRel.Length > 0 ? logRel + "/" : "") + name), false);
                    } else {
                        File.Copy(file, dst, false);
                        FlushFileDurable(dst);
                    }
                }
            }

            private bool RewriteUserConfigRoot()
            {
                string path = Path.Combine(_stagingDir, "user-config.xml");
                if (!File.Exists(path))
                    return false;
                try {
                    XDocument doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                    XElement userSettings = doc.Root == null ? null : doc.Root.Element("userSettings");
                    if (userSettings == null)
                        return false;
                    XElement oldGroup = userSettings.Element("Jvedio.Properties.Settings");
                    if (oldGroup == null)
                        return false;
                    if (userSettings.Element("ReelIsle.Properties.Settings") != null)
                        throw new InvalidDataException("user-config.xml 同时包含新旧两个设置节点");
                    oldGroup.Name = "ReelIsle.Properties.Settings";
                    doc.Save(path);
                    return true;
                } catch (Exception ex) {
                    // 不在这里失败：CustomSettingsProvider 仍能直接读取旧根节点
                    _warnings.Add("user-config.xml 根节点未改写（旧节点仍可被兼容读取）：" + ex.Message);
                    return false;
                }
            }

            // ************************************************************
            // 用户额外插件
            // ************************************************************

            private IEnumerable<string[]> EnumerateExtraPluginSourceDirs()
            {
                foreach (string type in new[] { "themes", "crawlers" }) {
                    string dir = Path.Combine(_legacyRoot, "plugins", type);
                    if (!Directory.Exists(dir))
                        continue;
                    string[] subDirs;
                    try {
                        subDirs = Directory.GetDirectories(dir);
                    } catch {
                        continue;
                    }
                    foreach (string sub in subDirs) {
                        string name = Path.GetFileName(sub);
                        if (string.IsNullOrEmpty(name) || name.Equals("temp", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string target = Path.Combine(_baseDir, "plugins", type, name);
                        if (Directory.Exists(target) || File.Exists(target)) {
                            // 新包自带的同名插件（四个原爬虫等）优先，旧目录里的同名项不覆盖，只在清单里留痕
                            string relKey = type + "/" + name;
                            if (!_skippedPlugins.Contains(relKey))
                                _skippedPlugins.Add(relKey);
                            continue;
                        }
                        yield return new[] { type, sub };
                    }
                }
            }

            private void StageExtraPlugins()
            {
                foreach (string[] pair in EnumerateExtraPluginSourceDirs()) {
                    string type = pair[0];
                    string srcDir = pair[1];
                    string name = Path.GetFileName(srcDir);
                    string rel = type + "/" + name;
                    try {
                        string dstDir = Path.Combine(_pendingPluginsDir, type, name);
                        Directory.CreateDirectory(dstDir);
                        foreach (FileInfo fi in EnumerateFilesSafe(srcDir)) {
                            string inner = fi.FullName.Substring(srcDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            string dst = Path.Combine(dstDir, inner);
                            CopyAndVerify(fi.FullName, dst, "plugins/" + rel + "/" + inner, true);
                        }
                        _pendingPluginRelPaths.Add(rel);
                        Log("staged user plugin: " + rel);
                    } catch (Exception ex) {
                        _warnings.Add("用户插件 " + rel + " 暂存失败，已跳过：" + ex.Message);
                    }
                }
            }

            private void CommitPendingPlugins()
            {
                foreach (string rel in _pendingPluginRelPaths) {
                    string[] parts = rel.Split('/');
                    string type = parts[0];
                    string name = parts[1];
                    string src = Path.Combine(_pendingPluginsDir, type, name);
                    string dst = Path.Combine(_baseDir, "plugins", type, name);
                    try {
                        if (Directory.Exists(dst) || File.Exists(dst)) {
                            _skippedPlugins.Add(rel);
                            continue;
                        }
                        if (!Directory.Exists(src)) {
                            _warnings.Add("插件暂存目录丢失，已跳过：" + rel);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(dst));
                        try {
                            Directory.Move(src, dst);
                        } catch {
                            CopyDirectory(src, dst);
                            DeleteDirectoryQuiet(src);
                        }
                        _copiedPlugins.Add(rel);
                    } catch (Exception ex) {
                        _warnings.Add("用户插件 " + rel + " 安装到新目录失败（暂存保留在 " + _importDir + "）：" + ex.Message);
                    }
                }
            }

            private static void CopyDirectory(string sourceDir, string destDir)
            {
                Directory.CreateDirectory(destDir);
                foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)) {
                    string rel = file.Substring(sourceDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string dst = Path.Combine(destDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Copy(file, dst, false);
                }
            }

            // ************************************************************
            // 清单 / 回滚 / 清理
            // ************************************************************

            private string BuildManifestJson(long estimatedBytes)
            {
                object manifest = new {
                    product = "ReelIsle",
                    schemaVersion = 1,
                    status = "success",
                    importedAtUtc = DateTime.UtcNow.ToString("o"),
                    sourceInstallRoot = _legacyRoot,
                    sourceDataDir = _legacyDataDir,
                    targetDataDir = _targetDir,
                    newInstallRoot = _baseDir,
                    filesCopied = _copiedFiles,
                    bytesCopied = _copiedBytes,
                    estimatedSourceBytes = estimatedBytes,
                    commitMode = "atomic-directory-switch",
                    completionMarker = MarkerFileName,
                    imageData = new { files = _copiedImageFiles, bytes = _copiedImageBytes },
                    sqlite = _sqliteSummaries.Select(s => new {
                        file = s.File,
                        sha256 = s.Sha256,
                        bytes = s.Bytes,
                        integrityCheck = s.IntegrityCheck,
                        tableRows = s.TableRows
                    }).ToArray(),
                    rewrittenConfigFields = _rewrittenFields,
                    rewrittenUserConfigRoot = _rewroteUserConfigRoot,
                    userPlugins = new {
                        copied = _copiedPlugins,
                        skippedBecauseNewBaselineExists = _skippedPlugins
                    },
                    notCopied = new[] { "log", "backup", "olddata", "Cache", "PlaybackCache", "lan_early.json" },
                    warnings = _warnings
                };
                return JsonConvert.SerializeObject(manifest, Formatting.Indented);
            }

            /// <summary>提交前把清单副本写进 staging；data\legacy-import 的正式清单只在提交并核验成功后写入（失败/回滚不留成功清单）。</summary>
            private void WritePreCommitManifest(long estimatedBytes)
            {
                string prePath = Path.Combine(_stagingDir, PreCommitManifestFileName);
                WriteDurableAtomic(prePath, BuildManifestJson(estimatedBytes));
            }

            /// <summary>把清单写入 data\legacy-import（manifest.json 与 manifest-&lt;stamp&gt;.json）；不含任何配置值/凭据。</summary>
            private string WriteManifest(long estimatedBytes)
            {
                Directory.CreateDirectory(_importDir);
                string manifestPath = Path.Combine(_importDir, "manifest.json");
                string historyPath = Path.Combine(_importDir, "manifest-" + _stamp + ".json");
                string json = BuildManifestJson(estimatedBytes);
                WriteDurableAtomic(manifestPath, json);
                WriteDurableAtomic(historyPath, json);
                return manifestPath;
            }

            /// <summary>恢复提交成功后补写正式清单：优先使用随 staging 切换进来的清单副本；没有则按完成标记生成最小清单。</summary>
            private void EnsureManifestAfterRecovery(string stamp, ImportMarker marker)
            {
                try {
                    string manifestPath = Path.Combine(_importDir, "manifest.json");
                    string historyPath = Path.Combine(_importDir, "manifest-" + stamp + ".json");
                    if (File.Exists(manifestPath))
                        return;
                    Directory.CreateDirectory(_importDir);
                    string pre = Path.Combine(_targetDir, PreCommitManifestFileName);
                    string json;
                    if (File.Exists(pre)) {
                        json = File.ReadAllText(pre);
                        Log("recovery: final manifest restored from committed staging manifest");
                    } else {
                        object m = new {
                            product = "ReelIsle",
                            schemaVersion = 1,
                            status = "success",
                            recoveredFromInterruptedCommit = true,
                            importedAtUtc = marker != null ? marker.ImportedAtUtc : DateTime.UtcNow.ToString("o"),
                            targetDataDir = _targetDir,
                            filesCopied = marker != null ? marker.FilesCopied : 0,
                            commitMode = "atomic-directory-switch",
                            completionMarker = MarkerFileName
                        };
                        json = JsonConvert.SerializeObject(m, Formatting.Indented);
                        Log("recovery: final manifest rebuilt from completion marker");
                    }
                    WriteDurableAtomic(manifestPath, json);
                    if (!File.Exists(historyPath))
                        WriteDurableAtomic(historyPath, json);
                } catch (Exception ex) {
                    Log("recovery: manifest finalize warning: " + ex.Message);
                }
            }

            private void QuarantineStaging()
            {
                try {
                    if (!string.IsNullOrEmpty(_stagingDir) && Directory.Exists(_stagingDir)) {
                        Directory.CreateDirectory(_importDir);
                        string failedDir = Path.Combine(_importDir, "failed-staging-" + _stamp);
                        try {
                            Directory.Move(_stagingDir, failedDir);
                        } catch {
                            DeleteDirectoryQuiet(_stagingDir);
                        }
                    }
                } catch {
                    // 隔离失败不影响旧数据与错误提示
                } finally {
                    _stagingDir = null;
                }
                try {
                    if (!string.IsNullOrEmpty(_pendingPluginsDir) && Directory.Exists(_pendingPluginsDir))
                        DeleteDirectoryQuiet(_pendingPluginsDir);
                } catch {
                }
            }

            private static void DeleteDirectoryQuiet(string dir)
            {
                try {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, true);
                } catch {
                }
            }

            private static string NormalizeDir(string path)
            {
                string full = Path.GetFullPath(path.Trim().Trim('"'));
                string root = Path.GetPathRoot(full);
                if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return full;
            }

            private LegacyImportResult Result(string status, bool blocked, string message, string summary, string manifestPath)
            {
                return new LegacyImportResult {
                    Status = status,
                    Blocked = blocked,
                    Message = message,
                    Summary = summary,
                    LogPath = _logPath,
                    ManifestPath = manifestPath
                };
            }

            private LegacyImportResult Blocked(string status, string message)
            {
                Log("BLOCKED(" + status + "): " + message.Replace("\r", " ").Replace("\n", " "));
                return Result(status, true, message, null, null);
            }
        }
    }
}
