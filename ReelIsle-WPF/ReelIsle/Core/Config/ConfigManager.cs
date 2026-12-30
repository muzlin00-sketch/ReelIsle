using ReelIsle.Core.Config;
using ReelIsle.Core.Config.Base;
using ReelIsle.Core.Enums;
using ReelIsle.Core.Global;
using ReelIsle.Core.WindowConfig;
using Newtonsoft.Json;
using ReelIsle.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using static ReelIsle.App;

namespace ReelIsle
{
    public static class ConfigManager
    {
        public const string RELEASE_DATE = "2026-12-31";

        private static bool Loaded { get; set; } = false;

        public static StartUp StartUp { get; set; }
        public static Core.WindowConfig.Main Main { get; set; }
        public static Filter Filter { get; set; }
        public static Edit Edit { get; set; }
        public static Detail Detail { get; set; }
        public static MetaData MetaData { get; set; }
        public static Settings Settings { get; set; }

        public static ReelIsle.Core.Config.ServerConfig ServerConfig { get; set; }
        public static ReelIsle.Core.Config.ProxyConfig ProxyConfig { get; set; }
        public static ReelIsle.Core.Config.ScanConfig ScanConfig { get; set; }
        public static ReelIsle.Core.Config.FFmpegConfig FFmpegConfig { get; set; }
        public static ReelIsle.Core.Config.RenameConfig RenameConfig { get; set; }
        public static ReelIsle.Core.Config.PluginConfig PluginConfig { get; set; }
        public static ReelIsle.Core.Config.ThemeConfig ThemeConfig { get; set; }
        public static ReelIsle.Core.Config.DownloadConfig DownloadConfig { get; set; }
        public static ReelIsle.Core.Config.JavaServerConfig JavaServerConfig { get; set; }
        public static ReelIsle.Core.Config.Data.VideoConfig VideoConfig { get; set; }
        public static ReelIsle.Core.Config.Data.FilterConfig FilterConfig { get; set; }

        private static void CreateInstance()
        {
            StartUp = StartUp.CreateInstance();
            Main = Core.WindowConfig.Main.CreateInstance();
            Filter = Core.WindowConfig.Filter.CreateInstance();
            Edit = Edit.CreateInstance();
            Detail = Detail.CreateInstance();
            MetaData = MetaData.CreateInstance();
            Settings = Settings.CreateInstance();


            ServerConfig = ReelIsle.Core.Config.ServerConfig.CreateInstance();
            ProxyConfig = ReelIsle.Core.Config.ProxyConfig.CreateInstance();
            ScanConfig = ReelIsle.Core.Config.ScanConfig.CreateInstance();
            FFmpegConfig = ReelIsle.Core.Config.FFmpegConfig.CreateInstance();
            RenameConfig = ReelIsle.Core.Config.RenameConfig.CreateInstance();
            PluginConfig = ReelIsle.Core.Config.PluginConfig.CreateInstance();
            ThemeConfig = ReelIsle.Core.Config.ThemeConfig.CreateInstance();
            DownloadConfig = ReelIsle.Core.Config.DownloadConfig.CreateInstance();
            JavaServerConfig = ReelIsle.Core.Config.JavaServerConfig.CreateInstance();

            VideoConfig = ReelIsle.Core.Config.Data.VideoConfig.CreateInstance();
            FilterConfig = ReelIsle.Core.Config.Data.FilterConfig.CreateInstance();
        }

        public static void SaveAll()
        {
            StartUp.Save();
            Main.Save();
            Filter.Save();
            Edit.Save();
            Detail.Save();
            MetaData.Save();
            Settings.Save();


            ServerConfig.Save();
            ProxyConfig.Save();
            ScanConfig.Save();
            FFmpegConfig.Save();
            RenameConfig.Save();
            PluginConfig.Save();
            ThemeConfig.Save();
            DownloadConfig.Save();
            JavaServerConfig.Save();
            VideoConfig.Save();
            FilterConfig.Save();
        }

        public static void Restore()
        {
            Settings.TeenMode = true;
        }

        private static void Init()
        {
            CreateInstance();

            System.Reflection.PropertyInfo[] propertyInfos = typeof(ConfigManager)
                .GetProperties(BindingFlags.Public | BindingFlags.Static);

            foreach (var item in propertyInfos) {
                AbstractConfig config = item.GetValue(null) as AbstractConfig;
                if (config == null) {
                    Logger.Error(new Exception("无法识别的 AbstractConfig"));
                    continue;
                }

                try {
                    config.Read();
                } catch (Exception ex) {
                    // 单个配置读失败（启动早期 SQLITE_BUSY 很常见）只是该项回到默认值，
                    // 不能让整个软件起不来；记日志并继续读下一个配置。
                    Logger.Error($"读取配置失败，该项保持默认值：{item.Name}：{ex}");
                }
            }
        }

        public static void Init(Action onLoaded)
        {
            if (Loaded)
                return;

            Logger.Info("init config");
            Init();

            // 配置 ffmpeg 路径
            if (!File.Exists(ConfigManager.FFmpegConfig.Path) && File.Exists("ffmpeg.exe"))
                ConfigManager.FFmpegConfig.Path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");

            EnsurePicPaths(); // 必须在配置加载后
            onLoaded?.Invoke();
            Loaded = true;
        }

        public static void EnsurePicPaths()
        {
            if (string.IsNullOrEmpty(Settings.PicPathJson)) {
                Logger.Info("pic path is empty, init new");
                Dictionary<string, object> dict = new Dictionary<string, object>();
                dict.Add(PathType.Absolute.ToString(), PathManager.PicPath);
                dict.Add(PathType.RelativeToApp.ToString(), "./Pic");

                Dictionary<string, string> d = new Dictionary<string, string>();
                d.Add("BigImagePath", "./fanart");
                d.Add("SmallImagePath", "./poster");
                d.Add("PreviewImagePath", "./.preview");
                d.Add("ScreenShotPath", "./.screenshot");
                d.Add("ActorImagePath", "./.actor");
                dict.Add(PathType.RelativeToData.ToString(), d);
                Settings.PicPathJson = JsonConvert.SerializeObject(dict);
                Settings.PicPaths = dict;
            } else {
                Dictionary<string, object> dictionary =
                    ReelIsle.Common.JsonUtils.TryDeserializeObject<Dictionary<string, object>>(Settings.PicPathJson);
                if (dictionary == null)
                    return;
                string str = dictionary[PathType.RelativeToData.ToString()].ToString();
                dictionary[PathType.RelativeToData.ToString()] = ReelIsle.Common.JsonUtils.TryDeserializeObject<Dictionary<string, string>>(str);
                Settings.PicPaths = dictionary;
            }
        }
    }
}
