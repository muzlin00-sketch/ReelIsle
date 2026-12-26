using SuperControls.Style.Upgrade;
using System.Collections.Generic;
using System.Linq;
using static ReelIsle.App;

namespace ReelIsle.Core.Global
{
    public static class UrlManager
    {
        #region "const"
        private const string DonateJsonBasePath = "SuperStudio-Donate";

        // ---- 本项目（片屿 ReelIsle）自有地址 ----
        // GitHub 仓库由 Jvedio-open 改名为 ReelIsle（owner 不变）。
        public const string ProjectUrl = "https://github.com/muzlin00-sketch/ReelIsle";
        public const string WebPage = "https://github.com/muzlin00-sketch/ReelIsle";
        public const string ReleaseUrl = "https://github.com/muzlin00-sketch/ReelIsle/releases";
        public const string WebPageUrl = "https://github.com/muzlin00-sketch/ReelIsle";
        public const string FeedBackUrl = "https://github.com/muzlin00-sketch/ReelIsle/issues";

        // ---- 已停用的旧上游更新/公告通道（不发起请求；保留空值以表明不是可用地址） ----
        // 自有更新 feed 与公告源托管之前，内置在线更新与公告检查固定关闭：
        // UpgradeHelper 不再创建 SuperUpgrader、不请求更新接口；Window_Main.InitNotice 不再配置/拉取公告。
        // 旧的 hitchao jvedioupdate / notice.json 不是片屿 ReelIsle 的发布渠道，禁止再用于自动请求。
        public const string UpgradeSource = "";
        public const string NoticeUrl = "";

        // ---- 上游 Jvedio 的历史离线/手动资源（hitchao 的 Wiki / 插件列表 / 服务端 jar），不随改名迁移 ----
        // 这些不是本仓库托管的地址，改归属只会得到不存在的页面；插件列表与 jar 仍被当前插件体系使用。
        public const string ServerHelpUrl = "https://github.com/hitchao/Jvedio/wiki";
        public const string ServerUrl = "https://hitchao.github.io/hitchao/jvedio-server/jvedio-server.jar";
        public const string WikiUrl = "https://github.com/hitchao/Jvedio/wiki/02_Beginning";
        public const string ThemeDIY = "https://hitchao.github.io/JvedioWebPage/theme.html";
        public const string PLUGIN_LIST_URL = "https://hitchao.github.io/Jvedio-Plugin/pluginlist.json";
        public const string PLUGIN_LIST_BASE_URL = "https://hitchao.github.io/Jvedio-Plugin/";
        public const string FFMPEG_URL = "https://www.gyan.dev/ffmpeg/builds/";
        public const string PLUGIN_UPLOAD_HELP = "https://github.com/hitchao/Jvedio/wiki/08_Plugin";
        public const string HEADER_HELP = "https://github.com/hitchao/Jvedio/wiki/05_Headers";


        #endregion

        #region "属性"

        /// <summary>
        /// 旧上游更新源表已停用（内置在线更新关闭，不再创建 SuperUpgrader、不请求任何更新 feed）。
        /// 保留空字典只为兼容旧成员签名；自有更新 feed 托管后再在此登记新源。
        /// </summary>
        public static Dictionary<string, UpgradeSource> UpgradeSourceDict { get; set; } = new Dictionary<string, UpgradeSource>();

        public static List<string> UpgradeSourceKeys { get; set; } = UpgradeSourceDict.Keys.ToList();

        /// <summary>
        /// 用户切换源的时候存储起来
        /// </summary>
        private static int RemoteIndex { get; set; } = (int)ConfigManager.Settings.RemoteIndex;

        #endregion

        public static int GetRemoteIndex()
        {
            return RemoteIndex;
        }
        public static void SetRemoteIndex(int idx)
        {
            RemoteIndex = idx;
            Logger.Info($"set remote index: {RemoteIndex}");
        }
        public static string GetRemoteBasePath()
        {
            if (RemoteIndex < 0 || RemoteIndex >= UpgradeSourceKeys.Count)
                RemoteIndex = 0;

            if (RemoteIndex >= UpgradeSourceKeys.Count)
                return "";

            return UpgradeSourceDict[UpgradeSourceKeys[RemoteIndex]].BaseUrl;
        }

        public static string GetDonateJsonUrl()
        {
            return $"{GetRemoteBasePath()}{DonateJsonBasePath}/config.json";
        }

        public static string GetPluginUrl()
        {
            return PLUGIN_LIST_BASE_URL;
        }
    }
}
