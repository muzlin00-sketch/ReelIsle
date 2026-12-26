using ReelIsle.Core.Global;
using System;
using System.Threading.Tasks;
using System.Windows;
using static ReelIsle.App;

namespace ReelIsle.Upgrade
{
    /// <summary>
    /// 在线更新入口（安全降级）。
    /// 旧上游 Jvedio 的更新源（hitchao.github.io/jvedioupdate 等）不是片屿 ReelIsle 的发布渠道：
    /// 在自有更新 feed 托管之前，这里不创建 SuperUpgrader、不读取旧 UpgradeSourceDict、不发起任何更新检查/下载请求。
    /// 手动入口只提示前往本项目 Releases 页面查看。
    /// </summary>
    public static class UpgradeHelper
    {
        /// <summary>保留常量以兼容旧调用方；内置自动检查已停用，不再使用该延时。</summary>
        public const int AUTO_CHECK_UPGRADE_DELAY = 60 * 1000;

        /// <summary>内置在线更新是否可用。自有 feed 未托管前固定为 false。</summary>
        public static bool BuiltInUpgradeEnabled { get { return false; } }

        public static void Init(Window parent)
        {
            // 不创建 SuperUpgrader、不设置 UpgradeSourceDict/UpgradeSourceIndex；parent 仅保留签名兼容。
            Logger?.Info("built-in online upgrade disabled: legacy Jvedio update feed is not used; manual Releases page: " + UrlManager.ReleaseUrl);
        }

        public static Task<(string LatestVersion, string ReleaseDate, string ReleaseNote)> GetUpgradeInfo()
        {
            // 安全降级：不请求旧更新 feed，也不报告“有新版本”。
            Logger?.Info("online upgrade check skipped: disabled (no request to legacy update feed)");
            return Task.FromResult<(string, string, string)>((null, null, null));
        }

        public static void OpenWindow()
        {
            string tip = "片屿 ReelIsle 暂不提供内置在线更新。" + Environment.NewLine +
                         "新的更新源托管前不会检查或下载旧版 Jvedio 的更新包。" + Environment.NewLine + Environment.NewLine +
                         "请手动前往 Releases 页面查看新版：" + Environment.NewLine +
                         UrlManager.ReleaseUrl + Environment.NewLine +
                         "（可复制上面的地址到浏览器打开。）";
            try {
                Logger?.Info("manual upgrade info shown: " + UrlManager.ReleaseUrl);
                System.Windows.MessageBox.Show(tip, "片屿 ReelIsle · 检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
            } catch (Exception ex) {
                Logger?.Error("show manual upgrade hint failed: " + ex.Message);
            }
        }
    }
}
