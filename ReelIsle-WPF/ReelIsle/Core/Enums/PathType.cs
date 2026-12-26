namespace ReelIsle.Core.Enums
{
    /// <summary>
    /// 0-绝对路径
    /// 1-相对于ReelIsle路径
    /// 2-相对于影片路径
    /// 3-网络绝对路径
    /// </summary>
    public enum PathType
    {
        Absolute,
        RelativeToApp,
        RelativeToData,
        AbsoluteUrl,
    }
}
