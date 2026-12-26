using System.Collections.Generic;

namespace ReelIsle.Entity.Dto
{
    /// <summary>
    /// 影片列表项，供局域网 API / 平板端消费。
    /// <para>
    /// 与 <see cref="ReelIsle.Entity.Video"/> 的区别：本类只含可序列化的纯数据，
    /// 图片以 URL 形式给出而非 <c>BitmapSource</c>，因此可直接 JSON 序列化。
    /// 字段与桌面端卡片显示的信息保持一致。
    /// </para>
    /// </summary>
    public class VideoSummaryDto
    {
        public long DataID { get; set; }

        public long DBId { get; set; }

        /// <summary>识别码，如 IPZ-229</summary>
        public string VID { get; set; }

        /// <summary>
        /// 文件名（不含目录与扩展名）。
        /// <para>
        /// 用于「没有识别码的短片」——这类记录 VID 为空，
        /// 前端若只显示识别码会全是"未知编号"，用它作为兜底显示名。
        /// </para>
        /// </summary>
        public string FileName { get; set; }

        public string Title { get; set; }

        /// <summary>发行日期，格式 yyyy-MM-dd</summary>
        public string ReleaseDate { get; set; }

        public int ReleaseYear { get; set; }

        /// <summary>文件大小（字节）</summary>
        public long Size { get; set; }

        /// <summary>时长（秒）</summary>
        public int Duration { get; set; }

        /// <summary>评分 0-5</summary>
        public float Grade { get; set; }

        public float Rating { get; set; }

        public int ViewCount { get; set; }

        public int FavoriteCount { get; set; }

        /// <summary>标签戳名称列表（HD、中文字幕等）</summary>
        public List<string> Tags { get; set; } = new List<string>();

        /// <summary>
        /// 桌面自定义标签（<c>metadata_to_label</c>），与上方标签戳 <see cref="Tags"/> 不是同一套数据。
        /// 默认空列表；网页详情在「自定义标签」分区展示。
        /// </summary>
        public List<string> Labels { get; set; } = new List<string>();

        /// <summary>
        /// 类别 token 列表。
        /// <para>
        /// 来源是库里的 <c>metadata.Genre</c>：以 <c>'\u0007'</c>（<c>ConstValues.Separator</c>）
        /// 拼接的一串 token，这里已按同一分隔符切分。
        /// 「相似推荐」的类别维度就用这份 token 做<b>整 token 精确匹配</b>
        /// （见 <c>LanServer.GenreOverlap</c>），所以前端不要再按逗号/子串二次切分——
        /// 子串匹配会让「巨乳」命中「巨乳好き」这种不同类别。
        /// </para>
        /// </summary>
        public List<string> Genres { get; set; } = new List<string>();

        /// <summary>演员名列表</summary>
        public List<string> Actors { get; set; } = new List<string>();

        /// <summary>
        /// 「分类文件夹」：磁盘上相对库根的第 3 级目录名（如 jk / 女仆 / 丝）。
        /// <para>
        /// 这是用户真正的分类方式，但库里没有任何字段存它，只能从
        /// <c>metadata.Path</c> 现场取；取不到时为空串（文件直接放在库根下）。
        /// 口径与筛选接口 <c>folders=</c> 完全一致，见 LanServer.FolderOf。
        /// </para>
        /// </summary>
        public string Folder { get; set; }

        /// <summary>小图（卡片封面）URL，带 <c>?v=&lt;version&gt;</c> 缓存版本查询</summary>
        public string SmallImageUrl { get; set; }

        /// <summary>大图（海报）URL，带 <c>?v=&lt;version&gt;</c> 缓存版本查询</summary>
        public string BigImageUrl { get; set; }

        /// <summary>是否存在分段视频</summary>
        public bool HasSubSection { get; set; }

        /// <summary>是否有可播放的源文件</summary>
        public bool Playable { get; set; }
    }

    /// <summary>
    /// 影片详情，供平板端详情页使用。
    /// </summary>
    public class VideoDetailDto : VideoSummaryDto
    {
        public string Plot { get; set; }

        public string Outline { get; set; }

        public string Director { get; set; }

        public string Studio { get; set; }

        public string Publisher { get; set; }

        public string Series { get; set; }

        public string Country { get; set; }

        /// <summary>预览截图 URL 列表</summary>
        public List<string> PreviewImageUrls { get; set; } = new List<string>();

        /// <summary>演员详情（含头像 URL）</summary>
        public List<ActorDto> ActorList { get; set; } = new List<ActorDto>();

        /// <summary>视频流地址</summary>
        public string StreamUrl { get; set; }

        /// <summary>原始文件路径（桌面端调试用，平板端可忽略）</summary>
        public string FilePath { get; set; }

        /// <summary>
        /// 原画之外的可选播放档位。源探测失败时为 null，不影响 <see cref="StreamUrl"/> 原画直出。
        /// </summary>
        public VideoPlaybackDto Playback { get; set; }
    }

    /// <summary>
    /// 影片可选的按需 HLS 转码信息。原画不在 <see cref="Renditions"/> 中，由前端继续使用 StreamUrl。
    /// </summary>
    public class VideoPlaybackDto
    {
        public int Width { get; set; }

        public int Height { get; set; }

        public int BitrateKbps { get; set; }

        /// <summary>源片帧率异常提示；无问题时为空串。</summary>
        public string Warning { get; set; } = string.Empty;

        /// <summary>按画质从高到低排列，不含原画。</summary>
        public List<VideoRenditionDto> Renditions { get; set; } = new List<VideoRenditionDto>();
    }

    /// <summary>
    /// 一个可选 HLS 转码档位（含不规则源片的兼容重编码档）。
    /// </summary>
    public class VideoRenditionDto
    {
        public string Key { get; set; }

        public string Label { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public int BitrateKbps { get; set; }

        public string PlaylistUrl { get; set; }
    }

    /// <summary>
    /// 演员信息，供列表与详情页展示。
    /// </summary>
    public class ActorDto
    {
        public long ActorID { get; set; }

        public string ActorName { get; set; }

        /// <summary>头像 URL</summary>
        public string ImageUrl { get; set; }

        public int Age { get; set; }

        public string Country { get; set; }

        public string Birthday { get; set; }

        public int Height { get; set; }

        public int Weight { get; set; }

        public string Cup { get; set; }
    }

    /// <summary>
    /// 分页列表响应。
    /// </summary>
    public class PagedResult<T>
    {
        public int Page { get; set; }

        public int PageSize { get; set; }

        public long TotalCount { get; set; }

        public int TotalPages { get; set; }

        public List<T> Items { get; set; } = new List<T>();
    }

    /// <summary>
    /// 影片库信息。
    /// </summary>
    public class LibraryDto
    {
        public long DBId { get; set; }

        public string Name { get; set; }

        public long Count { get; set; }

        /// <summary>库封面 URL</summary>
        public string ImageUrl { get; set; }
    }
}
