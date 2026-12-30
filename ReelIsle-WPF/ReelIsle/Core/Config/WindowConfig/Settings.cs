using ReelIsle.Core.Config.Base;
using System.Collections.Generic;

namespace ReelIsle.Core.WindowConfig
{
    public class Settings : AbstractConfig
    {
        public const int DEFAULT_BACKUP_PERIOD_INDEX = 1;



        private Settings() : base($"WindowConfig.Settings")
        {
            PicPathMode = 1; // 相对路径
            AutoGenScreenShot = true;
            CloseToTaskBar = true;

            TeenMode = true;
            AutoAddPrefix = true;
            Prefix = string.Empty;
            AutoBackupPeriodIndex = DEFAULT_BACKUP_PERIOD_INDEX;
            AutoBackup = true;
            DetailShowBg = true;
            CurrentLanguage = "zh-CN";
            DownloadWhenTitleNull = true;
            IgnoreCertVal = true;


            HotKeyEnable = false;
            HotKeyModifiers = 0;
            HotKeyVK = 0;

            Debug = false;
            ImageCache = true;
            CacheExpiration = ReelIsle.Core.Media.ImageCache.DEFAULT_CACHE_EXPIRATION;

            DelInfoAfterDelFile = true;

            EnableLanServer = false;
            LanServerPort = ReelIsle.Core.Lan.LanServer.DEFAULT_PORT;

            UpdateAutoCheck = true;
            UpdateAutoDownload = true;
            UpdateLastCheckUtc = string.Empty;
        }

        /// <summary>
        /// 是否启用局域网服务（供平板端访问影片库）。
        /// <para>默认关闭：会占用端口并对外暴露影片列表，需用户主动开启。</para>
        /// </summary>
        public bool EnableLanServer { get; set; }

        /// <summary>
        /// 局域网服务端口。
        /// </summary>
        public int LanServerPort { get; set; }

        /// <summary>
        /// 手机网页版的访问口令。空字符串表示不要求口令。
        /// <para>
        /// 明文存放在本机配置文件里——这是单机媒体库的常见取舍：
        /// 配置文件本身就在用户自己的电脑上，加密与否并不提升实际安全性，
        /// 反而会让「忘记口令」变成无解问题。
        /// 真正的防线是局域网边界，以及失败次数限速。
        /// </para>
        /// </summary>
        public string LanAccessPassword { get; set; } = string.Empty;

        /// <summary>
        /// 启动后是否自动检查更新（每 24 小时最多一次，检查在后台延迟执行）。
        /// </summary>
        public bool UpdateAutoCheck { get; set; }

        /// <summary>
        /// 发现更新后是否自动下载更新包（仍需用户确认后才会安装）。
        /// </summary>
        public bool UpdateAutoDownload { get; set; }

        /// <summary>
        /// 上次自动/手动启动更新检查的 UTC 时间（ISO 8601）。空字符串表示从未检查。
        /// </summary>
        public string UpdateLastCheckUtc { get; set; } = string.Empty;

        public static List<int> BackUpPeriods = new List<int> { 1, 3, 7, 15, 30 };

        private static Settings _instance = null;

        public static Settings CreateInstance()
        {
            if (_instance == null)
                _instance = new Settings();

            return _instance;
        }

        public long CrawlerSelectedIndex { get; set; }

        public long PicPathMode { get; set; }

        public string PicPathJson { get; set; }

        public Dictionary<string, object> PicPaths;

        public string PluginEnabledJson { get; set; }

        public Dictionary<string, bool> PluginEnabled;


        public bool SkipExistImage { get; set; }
        public bool DownloadWhenTitleNull { get; set; }

        public bool IgnoreCertVal { get; set; }

        public bool AutoHandleHeader { get; set; }

        public long TabControlSelectedIndex { get; set; }

        public bool OpenDataBaseDefault { get; set; }

        private bool _CloseToTaskBar = true;
        public bool CloseToTaskBar {
            get { return _CloseToTaskBar; }
            set {
                _CloseToTaskBar = value;
                RaisePropertyChanged();
            }
        }


        /// <summary>
        /// 无封面时将截图作为封面
        /// </summary>
        public bool AutoGenScreenShot { get; set; }

        public long DefaultDBID { get; set; }


        public string CurrentLanguage { get; set; }

        public bool SaveInfoToNFO { get; set; }

        public bool OverwriteNFO { get; set; }

        public string NFOSavePath { get; set; }



        private bool _TeenMode = true;
        public bool TeenMode {
            get { return _TeenMode; }
            set {
                _TeenMode = value;
                RaisePropertyChanged();
            }
        }

        public bool AutoAddPrefix { get; set; }

        public string Prefix { get; set; }

        public bool AutoBackup { get; set; }

        public long AutoBackupPeriodIndex { get; set; }

        // 是否建立可播放索引
        public bool PlayableIndexCreated { get; set; }
        public string VideoPlayerPath { get; set; }
        public bool DelInfoAfterDelFile { get; set; }

        public bool PictureIndexCreated { get; set; }


        private bool _DetailShowBg;
        public bool DetailShowBg {
            get { return _DetailShowBg; }
            set {
                _DetailShowBg = value;
                RaisePropertyChanged();
            }
        }

        // 端口
        public bool ListenEnabled { get; set; }

        public string ListenPort { get; set; }
        public long RemoteIndex { get; set; }


        public bool _HotKeyEnable;
        public bool HotKeyEnable {
            get { return _HotKeyEnable; }
            set {
                _HotKeyEnable = value;
                RaisePropertyChanged();
            }
        }

        public long _HotKeyModifiers;
        public long HotKeyModifiers {
            get { return _HotKeyModifiers; }
            set {
                _HotKeyModifiers = value;
                RaisePropertyChanged();
            }
        }
        public long _HotKeyVK;
        public long HotKeyVK {
            get { return _HotKeyVK; }
            set {
                _HotKeyVK = value;
                RaisePropertyChanged();
            }
        }
        public string _HotKeyString;
        public string HotKeyString {
            get { return _HotKeyString; }
            set {
                _HotKeyString = value;
                RaisePropertyChanged();
            }
        }
        public bool _Debug;
        public bool Debug {
            get { return _Debug; }
            set {
                _Debug = value;
                RaisePropertyChanged();
            }
        }
        public bool _ImageCache;
        public bool ImageCache {
            get { return _ImageCache; }
            set {
                _ImageCache = value;
                RaisePropertyChanged();
            }
        }
        public long _CacheExpiration;
        public long CacheExpiration {
            get { return _CacheExpiration; }
            set {
                _CacheExpiration = value;
                RaisePropertyChanged();
            }
        }
    }
}
