namespace ReelIsle.Updater
{
    /// <summary>
    /// 更新源常量。
    /// appcast 固定指向本项目 GitHub 最新正式 Release 的资产（GitHub 静态资产重定向，不占 API 限额）。
    /// PublicKey 是 Ed25519 验签公钥；私钥只保存在发布机本地，不进仓库、不进应用。
    /// </summary>
    internal static class UpdateConstants
    {
        public const string AppName = "片屿 ReelIsle";
        public const string AppcastUrl = "https://github.com/muzlin00-sketch/ReelIsle/releases/latest/download/appcast.xml";
        public const string PublicKey = "UmD3gvTKpSaWZwvzihqWPYNW/aZZy89yseFzSBcOjY8=";
        public const string ReleasesPageUrl = "https://github.com/muzlin00-sketch/ReelIsle/releases";
        /// <summary>NetSparkle JSON 配置（上次检查时间、跳过版本等）的文件名，保存在 %LOCALAPPDATA%\ReelIsle\Update\。</summary>
        public const string StateFileName = "appcast-state.json";
    }
}
