using ReelIsle.Core.Enums;
using ReelIsle.Core.Scan;
using ReelIsle.Entity;
using ReelIsle.Common;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Permissions;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using static ReelIsle.App;

namespace ReelIsle
{
    public class VideoParser : IScan
    {
        /// <summary>
        /// 兜底最小文件大小（字节）。0 表示不限制。
        /// <para>
        /// 正常路径一律走 <see cref="MinFileSizeBytes"/>（读 ScanConfig），
        /// 这里只用于配置读出异常值时的兜底。
        /// </para>
        /// </summary>
        public const long DEFAULT_MIN_FILESIZE_BYTES = 0;

        private Action<string> Log { get; set; }

        public VideoParser(Action<string> log = null)
        {
            Log = log;
            Log?.Invoke("init video scan");
        }

        #region "属性"

        /// <summary>
        /// 最小文件大小（字节）。唯一来源是 <see cref="ConfigManager.ScanConfig"/>。
        /// <para>
        /// 曾有一个同名的静态可写属性，默认 0 且从不与配置同步，
        /// 而 <see cref="IsProperMovie"/>、<see cref="FilterFiles"/> 都用它做筛选，
        /// 结果是用户在设置里配的最小文件大小在这两条路径上永远不生效——
        /// 静默失效，没有任何日志。现改为只读派生：配置存 MB，这里换算成字节。
        /// </para>
        /// </summary>
        public static long MinFileSizeBytes => (long)ConfigManager.ScanConfig.MinFileSize * 1024 * 1024;

        /// <summary>
        /// 旧版分段特征串（形如 <c>-,_,cd,-cd,hd,whole</c>）。
        /// <para>
        /// 分段判定已改为固定识别 <c>cd</c> / <c>part</c> / <c>disc</c> 后缀 + 末尾数字
        /// （见 <see cref="HandleSubSection"/>），<b>不再读取本配置</b>：旧实现把这里的词当成
        /// 「文件名任意位置出现」的正则片段，正是 <c>onez-128</c> 的 <c>-12</c> 被当作序号、
        /// 4 部互不相关的短片凑出 1~4 的根因。保留属性只为兼容既有引用。
        /// </para>
        /// </summary>
        public static string SubSectionFeature { get; set; } = "-,_,cd,-cd,hd,whole";

        public static List<string> FilePattern { get; set; } = new List<string>();

        #endregion

        public static void InitSearchPattern()
        {
            // 视频后缀来自 Everything (位置：搜索-管理筛选器-视频-编辑)
            FilePattern = ScanTask.VIDEO_EXTENSIONS_LIST;
        }

        public long GetMinFileSize()
        {
            Log?.Invoke($"min file size: {ConfigManager.ScanConfig.MinFileSize}");
            return MinFileSizeBytes;
        }

        public (List<Video> import, Dictionary<string, NotImportReason> notImport, List<string> failNFO)
            ParseMovie(List<string> filepaths, List<string> fileExt, CancellationToken ct,
            bool insertNFO = true, Action<string> callBack = null, long minFileSize = 0)
        {
            if (filepaths == null || filepaths.Count == 0)
                return (new List<Video>(), new Dictionary<string, NotImportReason>(), new List<string>());

            List<Video> import = new List<Video>();
            List<string> failNFO = new List<string>();
            Dictionary<string, NotImportReason> notImport = new Dictionary<string, NotImportReason>();

            List<string> nfoPaths = new List<string>();
            List<string> videoPaths = new List<string>();


            minFileSize = GetMinFileSize();
            if (minFileSize < 0)
                minFileSize = DEFAULT_MIN_FILESIZE_BYTES;

            foreach (var item in filepaths) {
                if (string.IsNullOrEmpty(item))
                    continue;
                string path = item.ToLower().Trim();
                if (string.IsNullOrEmpty(path))
                    continue;

                if (path.EndsWith(".nfo"))
                    nfoPaths.Add(item);
                else {
                    if (fileExt.Contains(Path.GetExtension(item).ToLower()))
                        videoPaths.Add(item);
                    else
                        // 同一个文件可能被重复枚举（扫描根目录重叠、父目录与子目录同时加入），
                        // Dictionary.Add 遇到重复键会抛 ArgumentException，而这行在 try 之外——
                        // 抛出去就是整趟扫描静默中止、界面没有任何提示。
                        notImport[item] = NotImportReason.NotInExtension;
                }
            }

            // 1. 先识别 nfo 再导入视频，避免路径覆盖
            if (insertNFO && nfoPaths.Count > 0) {
                foreach (var item in nfoPaths) {
                    Video video = null;
                    try {
                        Movie movie = Movie.GetInfoFromNfo(item);
                        if (movie != null) {
                            // toVideo / ComputeFast 也可能抛（字段畸形、文件被占用），
                            // 一并放进 try：否则一个坏 nfo 会把整趟扫描打断且不计入任何统计
                            video = movie.toVideo();
                            video.Path = item;
                            video.LastScanDate = ReelIsle.Common.DateHelper.Now();
                            video.Hash = ReelIsle.Common.FileHash.ComputeFast(video.Path);
                        }
                    } catch (Exception ex) {
                        // 解析失败不能只是 continue：这个文件在「导入/未导入/NFO失败」三处都不出现，
                        // 用户看到的只是"这个 nfo 好像没生效"。记进 failNFO 并在扫描详情里可见。
                        Logger.Error($"NFO 解析失败：{item}");
                        Logger.Error(ex);
                        failNFO.Add(item);
                        continue;
                    }

                    if (video != null)
                        import.Add(video);
                    else
                        failNFO.Add(item); // 未从 nfo 中识别出有效的信息
                }
            }

            // 2. 导入视频
            if (videoPaths.Count > 0) {
                try {
                    List<Video> videos = DistinctMovie(videoPaths, ct, (list) => {
                        foreach (var key in list.Keys) {
                            notImport.Add(key, list[key]);
                        }
                    });

                    // 检查是否大于给定大小的影片
                    foreach (var item in videos.Where(arg => arg.Size < minFileSize).Select(arg => arg.Path)) {
                        if (notImport.ContainsKey(item))
                            continue;
                        notImport.Add(item, NotImportReason.SizeTooSmall);
                    }

                    videos.RemoveAll(arg => arg.Size < minFileSize);
                    import.AddRange(videos);
                } catch (OperationCanceledException) {
                    callBack?.Invoke($"{SuperControls.Style.LangManager.GetValueByKey("Cancel")}");
                } catch (Exception ex) {
                    // 原来只回调一条消息（任务内存日志，不落盘），事后无从排查
                    Logger.Error("识别视频失败");
                    Logger.Error(ex);
                    callBack?.Invoke(ex.Message);
                }
            }


            return (import, notImport, failNFO);
        }

        public static bool IsProperMovie(string filePath)
        {
            return File.Exists(filePath) &&
                FilePattern.Contains(System.IO.Path.GetExtension(filePath).ToLower()) &&
                new System.IO.FileInfo(filePath).Length >= MinFileSizeBytes;
        }

        /// <summary>扫描时一律跳过的系统垃圾文件名（按文件名全等、忽略大小写比较）。</summary>
        private static readonly string[] JUNK_FILE_NAMES = { "Thumbs.db", ".DS_Store", "desktop.ini" };

        /// <summary>
        /// 扫描时一律跳过的系统目录名（路径中任一级命中即跳过，含子目录）。
        /// <para>
        /// 这里只保留<b>不以 <c>.</c> 开头</b>的目录名。原数组里的 <c>.Trashes</c>（macOS 废纸篓）
        /// 已被 <see cref="IsSystemJunk"/> 的「点号目录」通用规则覆盖，故移除：留着是一条永远命中
        /// 不到第二遍的死配置，还会让人误以为其他点号目录需要逐个登记。
        /// </para>
        /// </summary>
        private static readonly string[] JUNK_DIRECTORIES = { "$RECYCLE.BIN" };

        private static readonly char[] PATH_SEPARATORS = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        /// <summary>
        /// 判断路径是否属于「系统垃圾 / AppleDouble 资源叉 / 点号目录」，扫描枚举与解析时一律不导入。
        /// <para>
        /// 为什么必须过滤：macOS 在非 HFS 磁盘上会为每个文件生成 <c>._原名</c> 的 AppleDouble 文件
        /// 保存资源叉，在 Windows 上它看起来就是同名的 <c>.mp4</c>，只是前缀多了 <c>._</c>，
        /// 大小恒为 4KB 左右。枚举阶段不过滤就会被当成影片：先按「同一部片、路径变了」把已有记录的
        /// <c>Path</c> 改写成这个 stub（大小仍保留原片的 11GB），界面上完全正常、点播放才炸；
        /// 或者直接把 4KB 的 stub 当作新影片导入（<c>Size=4096</c>）。
        /// </para>
        /// <para>
        /// 只按<b>文件名前缀</b> <c>._</c> 判断，不能用 <c>Contains("._")</c>：
        /// <c>abc._mkv</c>、<c>某某._ver2.mp4</c> 这类正常文件名中间也可能出现 <c>._</c>。
        /// </para>
        /// <para>
        /// <b>点号目录规则（路径中任何一级目录以 <c>.</c> 开头 → 整条跳过）</b>：
        /// 媒体目录里出现点号目录基本只有两类来源——系统回收站（macOS 的 <c>.Trashes</c>、
        /// <c>.fseventsd</c>、<c>.Spotlight-V100</c>、<c>.TemporaryItems</c>）与外部工具的
        /// 临时 / 回收目录（如封装工具写的 <c>.remux-trash</c>，7 天后才清理）。这两类都不该入库：
        /// 它们里面往往是同一部片的旧封装（<c>.ts</c> / 中间件），一旦被扫进来就会作为「路径变了的同一部片」
        /// 重新入库或改写在库记录的 <c>Path</c>，而库里的 <c>Path</c> 已经指向新 <c>.mp4</c>。
        /// </para>
        /// <para>
        /// 之所以用「以 <c>.</c> 开头」这条通用规则而不是把工具名写进 <see cref="JUNK_DIRECTORIES"/>：
        /// 硬编码 <c>.remux-trash</c> 等于把某个外部工具的临时目录名固化进产品，工具改名、换工具、
        /// 多工具并存就漏；Windows 又不把点号目录标成隐藏属性，靠 <see cref="FileAttributes.Hidden"/>
        /// 也挡不住。约定俗成的「点号开头 = 元数据 / 临时」才是可维护的判据。
        /// </para>
        /// <para>
        /// 相对路径段 <c>.</c> 与 <c>..</c> 不是目录名，显式放过（<c>G:\a\b\..\c.mp4</c> 不因这两段被误判）。
        /// 盘符段（<c>G:</c>）不以 <c>.</c> 开头，不受影响。带点的<b>文件名</b>（<c>short.mp4</c>、
        /// <c>ssis-881-4k.mp4</c>）同样不受影响；只有文件名的<b>首字符</b>是 <c>.</c> 时才按规则跳过——
        /// 那本身就是「别扫」的点文件，与 <c>._</c> 前缀规则同一个语义。
        /// </para>
        /// <para>
        /// 零字节文件<b>不</b>在这里过滤：是否跳过由「最小文件大小」决定
        /// （<see cref="MinFileSizeBytes"/>，配置默认 0 = 不限制，见 <c>ScanConfig.DEFAULT_MIN_FILE_SIZE</c>），
        /// 库里已有 0 字节记录，改成这里硬跳过会改变既有行为。要排除小文件请让用户调大最小文件大小。
        /// </para>
        /// </summary>
        public static bool IsSystemJunk(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return true; // 空路径不可能对应可导入的影片

            string fileName = Path.GetFileName(path);
            if (fileName.StartsWith("._", StringComparison.Ordinal))
                return true; // AppleDouble 资源叉

            foreach (string junkName in JUNK_FILE_NAMES) {
                if (fileName.Equals(junkName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 目录名判定：路径里任何一级目录（含子目录）命中就整条跳过，
            // 这样 $RECYCLE.BIN\.Trashes 之类嵌套目录里的文件也不会被收进来。
            string[] segments = path.Split(PATH_SEPARATORS, StringSplitOptions.RemoveEmptyEntries);
            foreach (string segment in segments) {
                // 相对路径段 "." / ".." 是导航符，不是目录名：放过它们，
                // 否则 "G:\a\b\..\c.mp4" 会因为中间那个 ".." 被当成点号目录而整条误杀。
                if (segment == "." || segment == "..")
                    continue;

                // 显式名单（不以 "." 开头的那批：$RECYCLE.BIN 等）
                foreach (string junkDir in JUNK_DIRECTORIES) {
                    if (segment.Equals(junkDir, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                // 通用点号规则：任何一级目录以 "." 开头即整条跳过（系统回收站 + 外部工具的临时/回收目录）。
                // 盘符段 "G:" 首字符不是 "."，正常媒体文件名（short.mp4）首字符也不是 "."，不会被误伤。
                if (segment[0] == '.')
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 递归列出目录下全部文件，替代原先闭源 QueryEngine 的 USN 日志枚举。
        /// <para>
        /// 为什么不用 <c>Directory.GetFiles(root, "*", SearchOption.AllDirectories)</c>：
        /// 它在遇到第一个无权限目录时整趟抛异常，全盘扫描会直接中断。
        /// 这里改成显式栈 + 逐目录 try/catch，单个目录不可读只跳过它。
        /// </para>
        /// <para>
        /// 跳过重解析点（junction / 符号链接）：否则目录联接会形成环，
        /// 或把同一批文件重复收集多次。
        /// </para>
        /// </summary>
        public static List<string> GetAllFilesRecursively(string root)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return result;

            var pending = new Stack<string>();
            pending.Push(root);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (pending.Count > 0) {
                string dir = pending.Pop();
                if (!visited.Add(dir))
                    continue;

                try {
                    foreach (string file in Directory.EnumerateFiles(dir)) {
                        if (IsSystemJunk(file))
                            continue;
                        result.Add(file);
                    }
                } catch (Exception e) {
                    // 单个目录不可读（权限、路径过长、设备被弹出）不影响其余部分
                    Logger.Warn($"跳过目录 {dir}：{e.Message}");
                }

                try {
                    foreach (string sub in Directory.EnumerateDirectories(dir)) {
                        if (IsSystemJunk(sub))
                            continue; // 系统垃圾目录整棵跳过（避免进去枚举几百个 ._ 文件）
                        try {
                            FileAttributes attr = File.GetAttributes(sub);
                            if ((attr & FileAttributes.ReparsePoint) != 0)
                                continue;
                        } catch {
                            continue;
                        }
                        pending.Push(sub);
                    }
                } catch (Exception e) {
                    Logger.Warn($"无法展开子目录 {dir}：{e.Message}");
                }
            }

            return result;
        }

        [PermissionSet(SecurityAction.Demand, Name = "FullTrust")]
        public List<string> ScanAllDrives()
        {
            List<string> result = new List<string>();
            foreach (string drive in Environment.GetLogicalDrives()) {
                try {
                    if (!Directory.Exists(drive))
                        continue;
                    result.AddRange(GetAllFilesRecursively(drive));
                } catch (Exception e) {
                    Logger.Error(e);
                }
            }

            return FilterFiles(result);
        }

        // 根据 视频后缀文件大小筛选
        public List<string> FilterFiles(List<string> filePathList, string ID = "")
        {
            if (filePathList == null || filePathList.Count == 0)
                return new List<string>();
            try {
                if (ID == string.Empty) {
                    return filePathList
                        .Where(s => FilePattern.Contains(Path.GetExtension(s).ToLower()))
                        .Where(s => !File.Exists(s) || new FileInfo(s).Length >= MinFileSizeBytes).
                        OrderBy(s => s).ToList();
                } else {
                    return filePathList
                        .Where(s => FilePattern.Contains(Path.GetExtension(s).ToLower()))
                        .Where(s => !File.Exists(s) || new FileInfo(s).Length >= MinFileSizeBytes)
                        .Where(s => {
                            try {
                                // GetVID 已含归一化；ID 来自库中记录，可能带尾字母，需一并归一化
                                string fileVID = ReelIsle.Identity.Identify.GetVID(new FileInfo(s).Name);
                                string targetVID = ReelIsle.Identity.Identify.NormalizeVID(ID);
                                return fileVID.ToUpper() == targetVID.ToUpper();
                            } catch {
                                Logger.Warn($"错误路径：{s}");
                                return false;
                            }
                        })
                        .OrderBy(s => s).ToList();
                }
            } catch (Exception ex) {
                Logger.Error(ex);
            }

            return new List<string>();
        }

        public List<string> ScanTopPaths(StringCollection stringCollection)
        {
            List<string> result = new List<string>();
            if (stringCollection == null || stringCollection.Count == 0)
                return result;
            foreach (var item in stringCollection) {
                try {
                    foreach (var path in Directory.GetFiles(item, "*.*", SearchOption.TopDirectoryOnly)) {
                        if (IsSystemJunk(path))
                            continue;
                        result.Add(path);
                    }
                } catch {
                    continue;
                }
            }

            return result;
        }

        public static List<string> GetSubSectionFeature()
        {
            List<string> result = new List<string>();
            string splitFeature = SubSectionFeature.Replace("，", ",");
            if (splitFeature.Split(',').Count() > 0) {
                foreach (var item in splitFeature.Split(',')) {
                    if (!result.Contains(item))
                        result.Add(item);
                }
            }

            return result;
        }

        #region 分段视频判定

        /// <summary>判定为分段视频的最少段数。单个文件谈不上分段（旧实现 count=1 时只要求出现 "1"）。</summary>
        private const int SUBSECTION_MIN_COUNT = 2;

        /// <summary>判定为分段视频的最多段数。超过 20 段不可能是同一部片的切分。</summary>
        private const int SUBSECTION_MAX_COUNT = 20;

        /// <summary>
        /// 同一组分段文件允许的最大 / 最小文件大小比（同量级上限）。
        /// <para>
        /// 分段是同一部片按时间等分或相近切分，段与段的大小通常差不到 2 倍；互不相关的影片
        /// 可以差几十倍。20 是宽松上限：容忍个别段被截断 / 重新封装 / 分辨率不同，
        /// 同时挡住 4KB 的 <c>._*</c> 垃圾与 7.5GB 正片这种相差 6 个数量级的组合。
        /// </para>
        /// </summary>
        private const double SUBSECTION_MAX_SIZE_RATIO = 20.0;

        /// <summary>
        /// 文件名末尾的分段序号（作用于「去掉扩展名」之后的名字）。
        /// <para>
        /// 支持 <c>-1</c>、<c>_01</c>、<c>cd1</c>、<c>CD03</c>、<c>part2</c>、<c>disc 3</c> 等写法。两条硬约束：
        /// </para>
        /// <list type="bullet">
        /// <item><b>必须贴着末尾</b>（<c>$</c>）：<c>[Thz.la]onez-128</c> 里的 <c>128</c> 是番号的一部分，不是第 128 段；</item>
        /// <item>序号前面<b>不能紧跟数字</b>（<c>(?&lt;![0-9])</c>）：否则上面那个 128 会被截成 <c>28</c> 当成序号。</item>
        /// </list>
        /// </summary>
        private static readonly Regex SubSectionTailIndexRegex = new Regex(
            @"(?<![0-9])[-_ ]?(?:cd|part|disc)?[-_ ]?(?<index>[0-9]{1,2})$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 是否为隐藏文件。读属性失败（文件不存在 / 无权限 / 设备离线）时返回 <c>false</c>：
        /// 隐藏属性只是「别碰它」的附加信号，拿不到就不据此排除；能否导入另有大小筛选与存在性检查。
        /// </summary>
        private static bool IsHiddenFile(string path)
        {
            try {
                return (File.GetAttributes(path) & FileAttributes.Hidden) != 0;
            } catch (Exception) {
                return false;
            }
        }

        /// <summary>
        /// 判断一组「同一个识别码」下的视频路径是否为分段视频，并返回分段列表 / 非分段列表。
        /// <para>
        /// 判定规则（序号精确对应 + 量级一致）：
        /// <list type="number">
        /// <item>先剔除非视频扩展名、系统垃圾（<see cref="IsSystemJunk"/>，含 <c>._*</c>）与隐藏文件；</item>
        /// <item>每个文件去掉扩展名后必须带一个<b>贴着末尾</b>的序号；</item>
        /// <item>去掉序号后的前缀必须全部相同——这是「同一部片被切分」的核心特征；</item>
        /// <item>N 个文件的序号集合必须恰好是 <c>{1..N}</c>：不重复、不缺号、不越界，与「第几个文件」一一对应；</item>
        /// <item>段数 <c>2 &lt;= N &lt;= 20</c>，且各段大小同量级（最大 / 最小 <c>&lt;= 20</c>）。</item>
        /// </list>
        /// </para>
        /// <para>
        /// 旧实现的错误：把每个文件名里 <c>(-|_|cd|hd|whole)[0-9]{1,2}</c> 的<b>全部</b>匹配拼成一个字符串，
        /// 再检查这个字符串里是否出现 1..N。于是序号和「第几个文件」毫无对应：
        /// <c>[Thz.la]onez-128</c> 贡献 "-12"，4KB 的 <c>._[Thz.la]onez-128.mp4</c> 再贡献一份，凑成「2 段」；
        /// 4 个互不相关的 <c>video_2022-04-*</c> 录屏凑出 1~4，被合并成一条记录。
        /// </para>
        /// <para>
        /// <b>取舍：拿不准时一律判「不是分段」。</b> 误判为「是分段」会把几部互不相关的影片合并进一条，
        /// 其余几部从列表里消失（库里 DataID=3377 就这样吞掉了 3 部短片），用户几乎不可能发现；
        /// 误判为「不是分段」最多是同一部片被拆开、或重复视频多报一条，用户看得见也删得掉。
        /// 数据丢失不可逆、重复可逆，所以所有边界一律倒向「不是分段」。
        /// </para>
        /// </summary>
        /// <param name="filePathList">同一个识别码下的全部视频路径。</param>
        /// <param name="independentPaths">
        /// 判定为「互不相关的独立影片」的路径：能确定它们不是同一部片的分段（去掉序号后前缀不同），
        /// 调用方应让它们各自成条导入，而不是按「重复视频」只保留最大的一个。判定为分段时为空。
        /// </param>
        /// <returns>(是否分段, 分段路径（按序号升序）, 不是分段的路径)</returns>
        public static (bool, List<string>, List<string>) HandleSubSection(
            List<string> filePathList, out List<string> independentPaths)
        {
            independentPaths = new List<string>();
            if (filePathList == null || filePathList.Count == 0)
                return (false, new List<string>(), new List<string>());

            HashSet<string> videoExtensions = new HashSet<string>(
                (ScanTask.VIDEO_EXTENSIONS_LIST ?? new List<string>()).Concat(FilePattern ?? new List<string>()),
                StringComparer.OrdinalIgnoreCase);

            List<string> paths = new List<string>();
            foreach (string path in filePathList) {
                if (string.IsNullOrWhiteSpace(path))
                    continue;
                try {
                    // 双重防护：枚举阶段（ScanTask.ScanDir）已按 IsSystemJunk 过滤过，这里不依赖上游——
                    // HandleSubSection 也会被「用户手动选中的文件列表」调用。4KB 的 ._ 资源叉一旦参与判定，
                    // 会被当成「第一段」，整部片的大小也算错。
                    if (IsSystemJunk(path) || IsHiddenFile(path) || !videoExtensions.Contains(Path.GetExtension(path)))
                        continue;
                } catch (Exception) {
                    continue; // 路径畸形：不参与判定
                }
                paths.Add(path);
            }

            if (paths.Count == 0)
                return (false, new List<string>(), new List<string>()); // 整组都是垃圾：一条都不导入

            // 目录最多的那一组参与分段判定（保留历史行为：分段一般就在同一个目录里）；
            // 其余目录的文件交回调用方按重复视频处理，既不参与判定，也不被静默丢掉。
            Dictionary<string, List<string>> folderGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths) {
                string folder;
                try {
                    folder = ReelIsle.Common.FileHelper.TryGetFullName(path) ?? string.Empty;
                } catch (Exception) {
                    folder = string.Empty;
                }
                if (!folderGroups.TryGetValue(folder, out List<string> group)) {
                    group = new List<string>();
                    folderGroups.Add(folder, group);
                }
                group.Add(path);
            }

            List<string> candidates;
            List<string> otherFolders = new List<string>();
            if (folderGroups.Count <= 1) {
                candidates = paths;
            } else {
                KeyValuePair<string, List<string>> mainFolder = folderGroups.OrderByDescending(arg => arg.Value.Count).First();
                candidates = mainFolder.Value;
                foreach (var group in folderGroups) {
                    if (group.Key.Equals(mainFolder.Key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    otherFolders.AddRange(group.Value);
                }
            }

            List<string> notSubSection = new List<string>(candidates);
            notSubSection.AddRange(otherFolders);

            // 1. 段数范围：1 个文件谈不上分段，超过 20 段不可能是同一部片的切分
            if (candidates.Count < SUBSECTION_MIN_COUNT || candidates.Count > SUBSECTION_MAX_COUNT)
                return (false, new List<string>(), notSubSection);

            // 2. 取每个文件「末贴着的」序号（不是全文里的任意数字）
            List<(string Path, string Prefix, int Index)> segments = new List<(string, string, int)>();
            foreach (string path in candidates) {
                string name = Path.GetFileNameWithoutExtension(path);
                Match match = SubSectionTailIndexRegex.Match(name);
                if (!match.Success)
                    return (false, new List<string>(), notSubSection); // 有文件的末尾没有序号
                string prefix = name.Substring(0, match.Index).TrimEnd('-', '_', ' ');
                int index;
                if (!int.TryParse(match.Groups["index"].Value, out index))
                    return (false, new List<string>(), notSubSection);
                segments.Add((path, prefix, index));
            }

            // 3. 去掉序号后的前缀必须全部相同（同一部片被切分的核心特征）。
            //    先判前缀、再判序号：前缀不同说明这压根不是同一部片（只是识别码/末尾数字撞车），
            //    比「序号不连续」更根本——库里 DataID=3377 的 4 部录屏前缀各不相同、序号是 5/34/38/39，
            //    正是这一类，必须认成 4 部独立影片而不是「4 段缺号的分段」。
            string prefix0 = segments[0].Prefix;
            if (prefix0.Length == 0)
                return (false, new List<string>(), notSubSection); // 名字就是 "1" / "cd1"：证据不足
            if (segments.Any(arg => !string.Equals(arg.Prefix, prefix0, StringComparison.OrdinalIgnoreCase))) {
                independentPaths.AddRange(segments.Select(arg => arg.Path));
                return (false, new List<string>(), otherFolders);
            }

            // 4. 序号必须恰好是 {1..N}：升序后第 i 个必须等于 i+1（同时覆盖缺号、重复、越界）
            List<int> indexes = segments.Select(arg => arg.Index).OrderBy(arg => arg).ToList();
            for (int i = 0; i < indexes.Count; i++) {
                if (indexes[i] != i + 1)
                    return (false, new List<string>(), notSubSection);
            }

            // 5. 各段必须同量级。只对同一识别码下的 2~4 个文件各取一次长度（FileInfo），不是目录遍历；
            //    ParseVideo 随后还会再 stat 一次首个文件，这点开销可以忽略。
            List<long> sizes = segments.Select(arg => ReelIsle.Common.FileHelper.TryGetFileLength(arg.Path)).ToList();
            long minSize = sizes.Min();
            long maxSize = sizes.Max();
            if (minSize <= 0)
                return (false, new List<string>(), notSubSection); // 拿不到大小（不存在 / 无权限）→ 证据不足
            if ((double)maxSize / minSize > SUBSECTION_MAX_SIZE_RATIO)
                return (false, new List<string>(), notSubSection);

            List<string> ordered = segments.OrderBy(arg => arg.Index).Select(arg => arg.Path).ToList();
            return (true, ordered, otherFolders);
        }

        #endregion

        public List<string> GetAllFilesFromFolder(string root, CancellationToken cancellationToken, string pattern = "", Action<string> callBack = null)
        {
            Queue<string> folders = new Queue<string>();
            List<string> files = new List<string>();
            folders.Enqueue(root);
            while (folders.Count != 0) {
                cancellationToken.ThrowIfCancellationRequested();
                string currentFolder = folders.Dequeue();
                try {
                    string[] filesInCurrent = System.IO.Directory.GetFiles(currentFolder, pattern == string.Empty ? "*.*" : pattern, System.IO.SearchOption.TopDirectoryOnly);
                    foreach (var file in filesInCurrent) {
                        if (IsSystemJunk(file))
                            continue;
                        files.Add(file);
                        callBack?.Invoke(file);
                    }
                } catch {
                }

                try {
                    string[] foldersInCurrent = System.IO.Directory.GetDirectories(currentFolder, pattern == string.Empty ? "*.*" : pattern, System.IO.SearchOption.TopDirectoryOnly);
                    foreach (string _current in foldersInCurrent) {
                        if (IsSystemJunk(_current))
                            continue;
                        folders.Enqueue(_current);
                        callBack?.Invoke(_current);
                    }
                } catch {
                }
            }

            return files;
        }

        // todo Europe 影片
        /// <summary>
        /// 分类视频并导入
        /// </summary>
        /// <param name="videoPaths"></param>
        /// <param name="ct"></param>
        /// <param name="callBack"></param>
        /// <returns></returns>
        public List<Video> DistinctMovie(List<string> videoPaths, CancellationToken ct, Action<Dictionary<string, NotImportReason>> sameVideoCallBack)
        {
            List<Video> result = new List<Video>();
            Dictionary<string, List<string>> vIDDict = new Dictionary<string, List<string>>();
            string sep = ReelIsle.Common.ConstValues.SeparatorString;
            List<string> noVIDList = new List<string>();

            // 检查无识别码的视频
            foreach (string path in videoPaths) {
                if (!File.Exists(path))
                    continue;
                string VID = string.Empty;
                if (ConfigManager.ScanConfig.FetchVID)
                    VID = ReelIsle.Identity.Identify.GetVID(Path.GetFileNameWithoutExtension(path));
                if (string.IsNullOrEmpty(VID)) {
                    // 无识别码
                    noVIDList.Add(path);
                } else {
                    // 有识别码
                    // 检查分段的视频
                    if (!vIDDict.ContainsKey(VID)) {
                        List<string> pathList = new List<string> { path };
                        vIDDict.Add(VID, pathList);
                    } else {
                        vIDDict[VID].Add(path); // 每个 VID 对应一组视频路径，视频路径 >=2 的可能为分段视频
                    }
                }
            }

            // 检查分段的视频
            foreach (string vID in vIDDict.Keys) {
                List<string> paths = vIDDict[vID];
                if (paths.Count <= 1) {
                    // 一个 VID 对应 一个路径
                    string path = paths[0];

                    result.Add(ParseVideo(vID, path));
                } else {
                    // 一个 VID 对应多个路径，路径个数大于 1 才可能为分段视频
                    (bool isSubSection, List<string> subSectionList, List<string> notSubSection) = (false, new List<string>(), new List<string>());
                    List<string> independentPaths = new List<string>();
                    try {
                        (isSubSection, subSectionList, notSubSection) = HandleSubSection(paths, out independentPaths);
                    } catch (Exception ex) {
                        // 判定本身出错时退回「不是分段、各自成条」：宁可多出一条记录，
                        // 也不把几部片合并成一条（合并会静默丢片）。
                        Logger.Warn("解析分段视频错误");
                        Logger.Error(ex);
                        independentPaths = new List<string>(paths);
                    }

                    // 「互不相关的独立影片」各自成条：同一个识别码只是文件名里的数字撞车
                    // （例如库里 DataID=3377 的 4 部录屏被识别成 VIDEO-2022 后被合并）。
                    // 合并成一条会静默吞掉其余几部（用户几乎不可能发现）；各自成条最多多出一条
                    // 重复记录，用户看得见、删得掉——所以这里选择不合并。
                    foreach (string path in independentPaths)
                        result.Add(ParseVideo(vID, path));

                    if (isSubSection) {
                        // 文件大小视为所有文件之和
                        long size = subSectionList.Sum(arg => ReelIsle.Common.FileHelper.TryGetFileLength(arg));
                        string subsection = string.Join(sep, subSectionList);
                        string firstPath = subSectionList[0];
                        result.Add(ParseVideo(vID, firstPath, subsection, size));
                    } else {
                        // 重复的视频：同一部片的不同版本 / 缺号的分段 —— 仅导入最大的视频
                        List<string> duplicates = notSubSection
                            .Where(arg => !independentPaths.Any(t => t.Equals(arg, StringComparison.OrdinalIgnoreCase)))
                            .ToList();

                        int maxIndex = 0;
                        long maxLength = 0;
                        for (int i = 0; i < duplicates.Count; i++) {
                            string path = duplicates[i];
                            long len = ReelIsle.Common.FileHelper.TryGetFileLength(path);
                            if (len > maxLength) {
                                maxLength = len;
                                maxIndex = i;
                            }
                        }

                        Dictionary<string, NotImportReason> notImportList = new Dictionary<string, NotImportReason>();
                        for (int i = 0; i < duplicates.Count; i++) {
                            string path = duplicates[i];
                            if (i == maxIndex)
                                continue;
                            notImportList.Add(path, NotImportReason.RepetitiveVID);
                        }

                        if (duplicates.Count > 0)
                            result.Add(ParseVideo(vID, duplicates[maxIndex]));
                        sameVideoCallBack?.Invoke(notImportList);
                    }
                }

                ct.ThrowIfCancellationRequested();
            }

            foreach (string path in noVIDList) {
                result.Add(ParseVideo(string.Empty, path, calcHash: true));
            }

            return result;
        }

        private Video ParseVideo(string vID, string path, string subsection = "", long size = -1, bool calcHash = false)
        {
            FileInfo fileInfo = new FileInfo(path); // 原生的速度最快
            Video video = new Video() {
                Path = path,
                VID = vID,
                // 入库即带标题（文件名去扩展名）：列表「标题」排序用 metadata.Title，
                // 显示侧兜底成文件名，不同步就会出现「看着有标题、按标题排序却全空」。
                // 有 VID / 无 VID 两条分支都从这里进，覆盖所有新增影片。
                Title = Path.GetFileNameWithoutExtension(path),
                Size = fileInfo.Length,
                VideoType = (VideoType)ReelIsle.Identity.Identify.GetVideoType(vID),
                FirstScanDate = ReelIsle.Common.DateHelper.Now(),
                CreateDate = ReelIsle.Common.DateHelper.ToLocalDate(fileInfo.CreationTime),
            };
            if (size >= 0)
                video.Size = size;
            if (!string.IsNullOrEmpty(subsection))
                video.SubSection = subsection;
            if (calcHash)
                video.Hash = ReelIsle.Common.FileHash.ComputeFast(path);
            return video;
        }
    }
}
