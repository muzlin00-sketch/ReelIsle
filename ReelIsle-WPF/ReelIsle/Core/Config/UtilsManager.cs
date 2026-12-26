using ReelIsle.Core.Crawler;
using static ReelIsle.App;

namespace ReelIsle.Core.Config
{
    public class UtilsManager
    {
        public static void OnUtilSettingChange()
        {
            ReelIsle.Core.Net.NetSetting.HttpTimeout = (int)ConfigManager.ProxyConfig.HttpTimeout;
            ReelIsle.Core.Net.NetSetting.IgnoreCertVal = ConfigManager.Settings.IgnoreCertVal;

            // 代理设置
            CrawlerHeader.Init();

            Logger.Info("util setting changed");
        }
    }
}
