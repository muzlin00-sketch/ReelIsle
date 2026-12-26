using ReelIsle.Entity;
using ReelIsle.Core.Enums;
using ReelIsle.Entity.Dto;
using ReelIsle.Mapper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ReelIsle.Core.Lan
{
    /// <summary>
    /// 局域网 HTTP 服务，供平板端/移动端访问影片库。
    /// <para>
    /// 设计要点：
    /// - 只读：仅提供查询与媒体读取，不提供任何写操作，避免移动端误改桌面端数据。
    /// - 数据来源复用桌面端同一套 Mapper，保证两端看到的内容完全一致。
    /// - 视频通过 Range 分块传输，平板播放器可拖动进度、断点续播。
    /// - 使用 <see cref="TcpListener"/> 而非 <c>HttpListener</c>：后者绑定所有网卡
    ///   需要管理员权限或 URL ACL 注册，普通用户运行会直接「拒绝访问」。
    /// </para>
    /// </summary>
    public class LanServer
    {
        public const int DEFAULT_PORT = 5200;

        private TcpListener _Listener;

        private CancellationTokenSource _Cts;

        /// <summary>
        /// 预热期标记：true 时只返回「正在启动」页，不碰数据库、不路由。
        /// <para>
        /// 用 volatile 而不是普通字段：写线程是 UI 线程（<c>Start</c>），
        /// 读线程是每条连接上的线程池线程，没有同步点。
        /// </para>
        /// </summary>
        private volatile bool _Warming;

        /// <summary>
        /// 进程启动时刻，用于预热页显示「已等待 N 秒」。
        /// 取进程真实启动时间而不是 bind 时间，用户从双击到看到页面的等待也计入其中。
        /// </summary>
        private DateTime _StartedAt;

        public bool IsRunning { get; private set; }

        /// <summary>是否处于预热期（端口已监听，但初始化未完成）。</summary>
        public bool IsWarming => _Warming;

        public int Port { get; private set; }

        /// <summary>
        /// 对外访问的基础地址，如 http://192.168.1.5:5200。
        /// <para>
        /// **每次读取现算 IP**，不缓存：笔记本换 Wi-Fi、插拔网线、开关 VPN、休眠唤醒后
        /// DHCP 换地址，缓存下来的地址就是死的——手机拿着旧地址连不上，设置页还会
        /// 一本正经地显示一个早就失效的链接。
        /// </para>
        /// </summary>
        public string BaseUrl {
            get {
                int port = Port > 0 ? Port : DEFAULT_PORT;
                return $"http://{GetLocalIpAddress()}:{port}";
            }
        }

        public string LastError { get; private set; }

        /// <summary>
        /// DLNA 投屏控制器。
        /// <para>
        /// 单例持有：设备发现结果和「当前投到哪台设备」要在多次请求间保持，
        /// 每次都 new 会导致前端选完设备、下一次请求又找不到它。
        /// </para>
        /// </summary>
        private readonly DlnaCaster _Caster = new DlnaCaster();

        /// <summary>
        /// 局域网访问鉴权。口令由桌面端设置页控制，
        /// 未设置口令时 <see cref="LanAuth.Enabled"/> 为 false，所有请求放行。
        /// </summary>
        private readonly LanAuth _Auth = new LanAuth();

        public LanAuth Auth => _Auth;

        /// <summary>
        /// 网页文件一致性检查结果。非空表示部署目录的 Web\index.html 与内嵌页面不一致。
        /// <para>
        /// 为什么需要这个：<see cref="TryServeWebPage"/> 优先读磁盘上的
        /// <c>Web\index.html</c>，找不到才用内嵌资源。部署时只换了 exe、
        /// 忘了同步拷 Web\index.html（或拷了旧版），程序会一直发旧页面，
        /// 而日志里没有任何异常——表现就是「代码改了、页面没变」。
        /// </para>
        /// </summary>
        public string WebPageWarning { get; private set; }

        /// <summary>
        /// 比对磁盘页面与内嵌页面。只在两者都存在且内容不同时报警。
        /// </summary>
        private void CheckWebPageConsistency()
        {
            WebPageWarning = null;
            try {
                string diskPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web", "index.html");
                if (!File.Exists(diskPath))
                    return;     // 没有磁盘副本，走内嵌资源，行为正确

                byte[] disk = File.ReadAllBytes(diskPath);

                var asm = typeof(LanServer).Assembly;
                using (var stream = asm.GetManifestResourceStream("ReelIsle.Resources.Web.index.html")) {
                    if (stream == null)
                        return; // 没有内嵌资源，磁盘是唯一来源

                    if (stream.Length != disk.Length) {
                        WebPageWarning = $"Web\\index.html 与程序内嵌页面不一致（磁盘 {disk.Length} 字节 / 内嵌 {stream.Length} 字节）。"
                            + "当前实际发送的是磁盘副本，可能不是本次构建的版本。";
                        return;
                    }

                    // 长度相同也要比内容：同长度不同内容是改了一处后忘记同步拷
                    var embedded = new byte[stream.Length];
                    int read = 0;
                    while (read < embedded.Length) {
                        int n = stream.Read(embedded, read, embedded.Length - read);
                        if (n <= 0)
                            break;
                        read += n;
                    }
                    if (read != embedded.Length)
                        return;

                    for (int i = 0; i < embedded.Length; i++) {
                        if (embedded[i] != disk[i]) {
                            WebPageWarning = "Web\\index.html 与程序内嵌页面内容不一致。"
                                + "当前实际发送的是磁盘副本，可能不是本次构建的版本。";
                            return;
                        }
                    }
                }
            } catch (Exception ex) {
                // 自检失败不影响服务
                WebPageWarning = null;
                App.Logger?.Warn($"网页一致性自检失败：{ex.Message}");
            }
        }


        /// <summary>
        /// 早期绑定：进程刚启动、配置与数据库都还没就绪时先把端口占住。
        /// <para>
        /// 只做两件事：读一个几十字节的上次启动缓存、创建 <see cref="TcpListener"/>。
        /// 读不到缓存（首次运行 / 文件损坏）就返回 null，完全退回原来的「初始化完成后再起」，
        /// **绝不猜端口**——猜错等于抢别人的端口，比晚几秒更糟。
        /// </para>
        /// <para>
        /// 成功后由调用方在 Logger 可用时补一条 <c>[lan] early bind</c> 日志；
        /// 这里不能记日志：本方法在 App 静态构造里执行，此时 Logger 还没初始化。
        /// </para>
        /// </summary>
        /// <param name="error">bind 失败原因；没有缓存时为 null。</param>
        /// <returns>已处于预热监听的实例；无缓存或绑定失败时为 null。</returns>
        public static LanServer TryStartEarly(out string error)
        {
            error = null;

            int port;
            if (!TryReadEarlyBindHint(out port))
                return null;

            var server = new LanServer();
            // 先记启动时刻再 bind：否则第一个连接可能落在「已监听、_StartedAt 还是默认值」的缝隙里
            server._StartedAt = GetProcessStartTime();

            if (!server.Bind(port, warming: true)) {
                error = server.LastError ?? "bind failed";
                server.Stop();
                return null;
            }

            // Bind 内部已经置了 _Warming=true（在 AcceptLoop 启动之前），
            // 避免第一个连接抢在预热标记之前进来
            return server;
        }

        /// <summary>
        /// 只创建一次监听器。预热与正式启动共用它：
        /// 预热期间只换响应内容，就绪后只把 <see cref="_Warming"/> 关掉，不重新 bind。
        /// </summary>
        private bool Bind(int port, bool warming)
        {
            try {
                Port = port;
                _Warming = warming;
                _Cts = new CancellationTokenSource();

                // IPAddress.Any：监听所有网卡，局域网内其他设备可访问；无需特权
                _Listener = new TcpListener(IPAddress.Any, port);
                _Listener.Start();

                IsRunning = true;
                LastError = null;

                // 启动清理两级 PlaybackCache 遗留 .tmp/.part，并恢复/执行磁盘配额；失败完全忽略。
                try { lock (_HlsDiskLock) { EnsureHlsDiskCacheInitializedLocked(); } } catch { }
                try { lock (_FaststartLock) { EnsureFaststartCacheReadyLocked(); } } catch { }

                Task.Run(() => AcceptLoop(_Cts.Token));
                return true;
            } catch (Exception ex) {
                LastError = ex.Message;
                IsRunning = false;
                _Warming = false;
                Stop();
                return false;
            }
        }

        /// <summary>
        /// 启动服务。
        /// <para>
        /// 如果 <see cref="TryStartEarly"/> 已经绑定了同一个端口，这里**不新建监听器**，
        /// 只做「绑定管理器 + 关闭预热标记」；端口与配置不一致时才关掉重绑。
        /// </para>
        /// </summary>
        /// <param name="port">监听端口</param>
        public bool Start(int port = DEFAULT_PORT)
        {
            if (IsRunning) {
                if (!_Warming)
                    return true;

                if (Port != port) {
                    // 缓存里的端口与当前配置不一致（例如用户改端口后异常退出，配置没来得及保存时的极端情况）。
                    // 先 Stop 再重绑：同一时刻只有一个 TcpListener，不会 AddressAlreadyInUse。
                    App.Logger?.Info($"[lan] early bind port {Port} != config port {port}, rebinding");
                    Stop();
                } else {
                    // 预热期结束：不重新 bind，只切换行为
                    StreamTelemetry.Sink = LogStreamTelemetry;
                    _Warming = false;

                    App.Logger?.Info("[lan] warming off, serving normally");

                    // 与正式启动路径保持一致：网页自检只看磁盘文件，不碰数据库
                    CheckWebPageConsistency();
                    if (!string.IsNullOrEmpty(WebPageWarning))
                        App.Logger?.Warn($"网页文件自检：{WebPageWarning}");

                    PersistEarlyBindHint(Port);
                    return true;
                }
            }

            if (!Bind(port, warming: false))
                return false;

            try {
                // /stream 传输遥测：HttpProtocol.cs 在 ReelIsle.Core（netstandard2.0）里，
                // 不能引用 App.Logger，这里把日志出口注入进去。
                // 用 Info 级（Release 下 Logger 级别是 Info，Debug 不落盘）。
                StreamTelemetry.Sink = LogStreamTelemetry;

                // 只记一条启动日志；BaseUrl 是现算属性，不在这里赋值
                App.Logger?.Info($"lan server started: {BaseUrl}");

                // 启动时自检网页文件，避免部署漏拷导致「改完页面没变」却毫无线索。
                // 放在绑定成功之后：自检不影响「能不能启动」，只影响「发的是不是新页面」。
                CheckWebPageConsistency();
                if (!string.IsNullOrEmpty(WebPageWarning))
                    App.Logger?.Warn($"网页文件自检：{WebPageWarning}");

                // 记录本次成功启动的端口，供下次进程启动时早期 bind 使用
                PersistEarlyBindHint(port);
                return true;
            } catch (Exception ex) {
                // 日志 / 自检异常不影响服务本身，与原实现保持一致
                LastError = ex.Message;
                return true;
            }
        }

        public void Stop()
        {
            try {
                _Cts?.Cancel();
                _Listener?.Stop();
            } catch {
                // 停止过程中的异常不影响后续重新启动
            } finally {
                try { StopFaststartWorker(); } catch { }
                _Listener = null;
                IsRunning = false;
                _Warming = false;
            }
        }

        #region 早期绑定的端口缓存

        /// <summary>
        /// 早期绑定缓存的相对路径：data\&lt;用户名&gt;\lan_early.json。
        /// <para>
        /// 与 <c>PathManager.CurrentUserFolder</c> 同一条规则，但这里**不能**调 PathManager：
        /// 它在静态构造里会加载 SuperControls.Style 并创建目录，而本方法要在进程最早期执行。
        /// </para>
        /// </summary>
        private const string EarlyBindFileName = "lan_early.json";

        private static string EarlyBindFilePath {
            get {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "data", Environment.UserName, EarlyBindFileName);
            }
        }

        /// <summary>
        /// 端口缓存的数据形状。字段名固定为 <c>port</c> / <c>enabled</c>，方便人工查看。
        /// </summary>
        public sealed class EarlyBindHint
        {
            [JsonProperty("port")]
            public int Port { get; set; }

            [JsonProperty("enabled")]
            public bool Enabled { get; set; }
        }

        /// <summary>
        /// 读取上次成功启动写下的端口。任何异常（不存在、损坏、字段非法）一律当作「没有」。
        /// </summary>
        private static bool TryReadEarlyBindHint(out int port)
        {
            port = 0;
            try {
                string file = EarlyBindFilePath;
                if (!File.Exists(file))
                    return false;

                var hint = JsonConvert.DeserializeObject<EarlyBindHint>(File.ReadAllText(file));
                if (hint == null || !hint.Enabled)
                    return false;
                if (hint.Port < 1024 || hint.Port > 65535)
                    return false;

                port = hint.Port;
                return true;
            } catch {
                return false;
            }
        }

        /// <summary>
        /// 局域网成功启动后写缓存。失败只记 Warn，不影响服务。
        /// </summary>
        private static void PersistEarlyBindHint(int port)
        {
            try {
                string file = EarlyBindFilePath;
                string dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonConvert.SerializeObject(new EarlyBindHint {
                    Port = port,
                    Enabled = true
                });
                File.WriteAllText(file, json, new UTF8Encoding(false));
            } catch (Exception ex) {
                App.Logger?.Warn($"[lan] 写入早期绑定缓存失败：{ex.Message}");
            }
        }

        private static DateTime GetProcessStartTime()
        {
            try {
                return Process.GetCurrentProcess().StartTime;
            } catch {
                return DateTime.Now;
            }
        }

        #endregion

        #region 预热页

        /// <summary>
        /// 预热期返回的极简页面：无外部资源、无接口调用，1 秒自动刷新。
        /// <para>
        /// 用 200 而不是 503：503 会被浏览器/代理当成错误页缓存，
        /// 甚至弹出「服务不可用」，而这里只是「还没好，马上就好」。
        /// </para>
        /// <para>
        /// 标记 <c>id='jvedio-warming'</c> 只用于自动化验证区分预热页与正式页，
        /// 对用户不可见，不要删。
        /// </para>
        /// </summary>
        private const string WarmingPageTemplate = @"<!doctype html>
<html lang='zh-CN'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'>
<meta http-equiv='refresh' content='1'>
<title>ReelIsle 正在启动</title>
<style>
html,body{height:100%;margin:0}
body{display:flex;align-items:center;justify-content:center;background:#14161a;color:#e8eaed;
font:15px/1.7 system-ui,-apple-system,'Segoe UI','Microsoft YaHei',sans-serif}
main{text-align:center;padding:24px}
h1{font-size:18px;font-weight:600;margin:0 0 8px}
p{margin:0;color:#9aa0a6}
b{color:#e8eaed;font-variant-numeric:tabular-nums}
</style></head>
<body id='jvedio-warming'><main>
<h1>服务正在启动</h1>
<p>已等待 <b>__SECONDS__</b> 秒，就绪后本页会自动刷新</p>
</main></body></html>";

        /// <summary>
        /// 预热期响应。只做字符串替换与写 socket，不查库、不走路由。
        /// </summary>
        private void ServeWarming(HttpResponse response)
        {
            int seconds = (int)(DateTime.Now - _StartedAt).TotalSeconds;
            if (seconds < 0)
                seconds = 0;
            if (seconds > 3600)
                seconds = 3600;

            string html = WarmingPageTemplate.Replace("__SECONDS__", seconds.ToString());
            response.WriteText(200, "text/html; charset=utf-8", html);
        }

        #endregion

        private async Task AcceptLoop(CancellationToken token)
        {
            int consecutiveFailures = 0;

            while (!token.IsCancellationRequested) {
                TcpClient client;
                try {
                    client = await _Listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    consecutiveFailures = 0;
                } catch (Exception ex) {
                    // 主动 Stop()：令牌已取消 / 监听器已关，属正常退出路径
                    if (token.IsCancellationRequested || !IsRunning)
                        break;

                    // 以前这里无条件 break：瞬时 socket 错误（连接被 RST、句柄暂时耗尽）
                    // 被当成「停止中」，于是端口还在监听、手机也连得上，但再没人 accept，
                    // 表现为「卡死，要刷新页面」。现在退避后继续，只在连续失败过多时放弃。
                    consecutiveFailures++;
                    App.Logger?.Warn($"LAN accept 失败（连续第 {consecutiveFailures} 次）：{ex.Message}");

                    if (consecutiveFailures >= MaxAcceptFailures) {
                        // 放弃前把监听器关掉：否则 IsRunning=false 但端口仍被绑着，
                        // 下一次 Start() 会因端口占用直接失败。
                        try { _Listener?.Stop(); } catch { }
                        IsRunning = false;
                        LastError = "accept loop gave up: " + ex.Message;
                        App.Logger?.Error(
                            $"LAN accept 连续失败 {consecutiveFailures} 次，服务已停止接受连接：{ex.Message}");
                        break;
                    }

                    try {
                        // 200ms 起步、最长 1000ms，避免异常时打满 CPU 反复重试
                        int delay = Math.Min(1000, 200 * consecutiveFailures);
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    } catch {
                        break;      // 退避期间被 Stop()：正常退出
                    }
                    continue;
                }

                // 每个连接独立处理，避免大文件传输阻塞其他请求
                _ = Task.Run(() => HandleClient(client));
            }
        }

        /// <summary>accept 连续失败多少次后放弃（避免死循环，同时容忍瞬时错误）。</summary>
        private const int MaxAcceptFailures = 10;

        /// <summary>
        /// 单条连接最多处理多少个请求：达到上限就发 <c>Connection: close</c> 并关闭。
        /// <para>
        /// 长连接若允许无限复用，一个客户端就能长期占住服务端连接；
        /// 200 次足够覆盖一次播放（起播 + 若干次 seek + 补块通常几十次），
        /// 又不会让复用累积成资源泄漏。
        /// </para>
        /// </summary>
        private const int MaxRequestsPerConnection = 200;

        /// <summary>
        /// 长连接空闲超时（毫秒）：连接上没有新请求时最多等这么久，超时即关。
        /// <para>
        /// 20 秒是视频场景的下限——播放中浏览器可能停几十秒才发下一个 Range，
        /// 太短会把正常播放的连接白白断掉，反而制造卡顿；太长则空闲连接一直占着线程。
        /// </para>
        /// </summary>
        private const int KeepAliveIdleTimeoutMs = 20000;

        private void HandleClient(TcpClient client)
        {
            // 声明在 try 之外：异常处理要知道「响应是否已经开始写」
            HttpResponse response = null;

            try {
                // 流式传输必须关 Nagle：Nagle 会把小片攒着等前一个 ACK 才发，
                // 视频输出是「大块数据 + 频繁小块」混合，攒包只会让起播 / seek 多等一个 RTT。
                client.NoDelay = true;

                // ReceiveTimeout 顺便充当长连接的空闲超时（见 KeepAliveIdleTimeoutMs）：
                // 空闲时阻塞在「等下一条请求的第一字节」上，超时抛 IOException 走关闭路径。
                client.ReceiveTimeout = KeepAliveIdleTimeoutMs;
                client.SendTimeout = 300000;

                using (client)
                using (var stream = client.GetStream()) {
                    int served = 0;

                    // 一条 TCP 连接上循环处理多个请求（HTTP/1.1 持久连接）。
                    // 只在真正结束时关连接——using 在循环外，不会每响应一次就关一次。
                    //
                    // 循环退出条件只有这四个：
                    //   1) 客户端关闭连接 → Parse 读到 EOF 返回 null
                    //   2) 空闲超时 → ReceiveTimeout 到期，读操作抛 IOException
                    //   3) 达到单连接请求上限 MaxRequestsPerConnection
                    //   4) 出错，或本次响应要求关连接（客户端 Connection: close、
                    //      4xx/5xx 错误响应、请求体边界未知）
                    while (true) {
                        HttpRequest request = HttpRequest.Parse(stream);
                        if (request == null)
                            break;                          // 条件 1

                        served++;

                        // 记录来源 IP：登录失败限速按 IP 统计
                        try {
                            request.RemoteEndPoint = client.Client.RemoteEndPoint?.ToString();
                        } catch {
                            request.RemoteEndPoint = null;
                        }

                        // 「这条响应之后必须关连接」的三种来源先合并，再交给响应对象：
                        // 这样最后一个响应头里能诚实地写 Connection: close，
                        // 客户端不会在下一条请求上白等一个超时。
                        bool closeAfterResponse = WantsConnectionClose(request)   // 条件 4（客户端要求）
                            || !request.BodyDrained                              // body 残留会污染下一个请求
                            || served >= MaxRequestsPerConnection;               // 条件 3

                        response = new HttpResponse(stream) {
                            // HEAD 只写头：路由放行了 HEAD，但处理器不按方法分支，
                            // 以前 curl -I /stream/4546 会把整部片写进 socket。
                            HeadOnly = IsHeadMethod(request.Method),
                            ConnectionCloseRequested = closeAfterResponse
                        };
                        // CORS 头只在同源时下发（跨域读取一律不给）
                        response.SetRequestOrigin(request);

                        // HLS 的等待/转码可能很长，单独监听本连接的 TCP 断开并传播取消。
                        // 只对 /hls/ 启用，其它接口与 keep-alive 行为完全不变。
                        CancellationTokenSource requestAbort = null;
                        if (request.Path != null
                            && request.Path.StartsWith("/hls/", StringComparison.Ordinal)) {
                            CancellationToken serverToken = _Cts != null ? _Cts.Token : CancellationToken.None;
                            requestAbort = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                            request.Aborted = requestAbort.Token;
                            _ = Task.Run(() => WatchHlsClientDisconnectAsync(client, requestAbort));
                        }
                        try {
                            // 预热期：所有请求只回「正在启动」页。
                            // 这里刻意绕开 Route：初始化完成前任何路由都可能摸数据库/配置表，
                            // 而此刻它们还没就绪。
                            if (_Warming)
                                ServeWarming(response);
                            else
                                Route(request, response);
                        } finally {
                            if (requestAbort != null) {
                                try { requestAbort.Cancel(); } catch { }
                                requestAbort.Dispose();
                            }
                        }

                        // 处理器一个字都没写：长连接下客户端会一直等响应头，直接关连接最安全
                        if (!response.HeadersWritten) {
                            App.Logger?.Warn(
                                $"LAN 请求未写出任何响应，关闭连接：{request.Method} {request.Path}");
                            break;                              // 条件 4（异常路径）
                        }

                        if (!response.KeepAlive)
                            break;                              // 条件 4（错误响应 / 客户端要求关闭）
                    }
                }
            } catch (Exception ex) {
                // 客户端中断（如播放器 seek 后断开）属正常，但其他异常必须记录，
                // 否则表现为「服务返回空响应」，排查时毫无线索。
                if (IsClientDisconnect(ex)) {
                    return;
                }
                App.Logger?.Error($"LAN 请求处理失败 [{client?.Client?.RemoteEndPoint}]: {ex}");

                // 响应头已经写出去了就不要再补一个 500：它会被插到 body 中间，
                // 客户端收到的是一堆乱码。直接关连接，让客户端知道这条废了。
                if (response != null && response.HeadersWritten)
                    return;

                try {
                    using (var s = client.GetStream()) {
                        HttpResponse.WriteErrorTo(s, 500, ex.Message);
                    }
                } catch {
                    // 连错误响应都发不出去，只能放弃
                }
            }
        }

        /// <summary>
        /// 客户端是否要求本次响应后关闭连接。
        /// <para>
        /// HTTP/1.1 默认持久，只有显式 <c>Connection: close</c> 才关；
        /// HTTP/1.0 默认关闭，只有显式 <c>Connection: keep-alive</c> 才复用。
        /// 头值可能是逗号分隔的列表（<c>keep-alive, close</c>），按 token 判而不是整串比对。
        /// </para>
        /// </summary>
        private static bool WantsConnectionClose(HttpRequest request)
        {
            string raw;
            request.Headers.TryGetValue("Connection", out raw);

            bool close = false;
            bool keepAlive = false;

            if (!string.IsNullOrEmpty(raw)) {
                foreach (string part in raw.Split(',')) {
                    string token = part.Trim();
                    if (string.Equals(token, "close", StringComparison.OrdinalIgnoreCase))
                        close = true;
                    else if (string.Equals(token, "keep-alive", StringComparison.OrdinalIgnoreCase))
                        keepAlive = true;
                }
            }

            if (close)
                return true;

            bool isHttp10 = string.Equals(request.Version, "HTTP/1.0", StringComparison.OrdinalIgnoreCase);
            return isHttp10 && !keepAlive;
        }

        /// <summary>
        /// 判断异常是否属于「客户端主动断开」这类正常情况。
        /// </summary>
        private static bool IsClientDisconnect(Exception ex)
        {
            if (ex is System.IO.IOException || ex is ObjectDisposedException || ex is OperationCanceledException)
                return true;
            if (ex is System.Net.Sockets.SocketException se) {
                // 10054 连接被重置 / 10053 软件导致连接中止
                return se.ErrorCode == 10054 || se.ErrorCode == 10053;
            }
            return false;
        }

        private static bool IsHeadMethod(string method)
        {
            return string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 低开销检测本连接是否已断开：可读且 Available==0 表示收到 FIN/RST。
        /// 仅在 HLS 请求等待期间由后台轮询，不消费任何请求字节。
        /// </summary>
        private static bool IsTcpClientDisconnected(TcpClient client)
        {
            try {
                if (client == null || client.Client == null || !client.Client.Connected)
                    return true;
                return client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0;
            } catch {
                return true;
            }
        }

        private static async Task WatchHlsClientDisconnectAsync(TcpClient client, CancellationTokenSource requestAbort)
        {
            try {
                while (!requestAbort.IsCancellationRequested) {
                    if (IsTcpClientDisconnected(client)) {
                        // 请求级取消：shared 转码只会在最后一个等待者离开时被取消。
                        requestAbort.Cancel();
                        return;
                    }
                    await Task.Delay(80, requestAbort.Token).ConfigureAwait(false);
                }
            } catch (OperationCanceledException) {
            } catch (ObjectDisposedException) {
            } catch {
                // 取消监听失败不能影响请求本身
            }
        }

        /// <summary>
        /// 投屏里会改变播放状态的动作，按写路径处理。
        /// <para>
        /// <c>/api/cast/devices</c>（搜设备）与 <c>/api/cast/status</c>（读进度）是只读查询，
        /// 前端用 GET 调用，不能并进写路径，否则会被 405 拦住。
        /// </para>
        /// </summary>
        private static bool IsCastWritePath(string path)
        {
            if (!path.StartsWith("/api/cast/"))
                return false;

            string action = path.Substring("/api/cast/".Length);
            return action.StartsWith("play/") || action == "pause" || action == "resume"
                || action == "stop" || action == "seek";
        }

        /// <summary>
        /// 写接口的来源校验（CSRF 防护）。
        /// <para>
        /// 只要求 POST 挡不住跨站：任意网页一个 <c>&lt;form method=post&gt;</c> 就能改评分、
        /// 刷播放量、让投影仪停播。这里比对 <c>Origin</c>（没有就看 <c>Referer</c>）里的
        /// host:port 与请求的 <c>Host</c> 头，不一致就拒绝；<c>Origin: null</c>
        /// （file:// 页面、沙箱 iframe）同样拒绝。
        /// </para>
        /// <para>
        /// 前端不用改：浏览器对同源 POST 一定带 <c>Origin</c>（旧浏览器至少带 <c>Referer</c>）。
        /// </para>
        /// <para>
        /// 限定：<c>Host</c> 是客户端自己发的，**不是安全边界**，伪造请求可以轻易把两个头写一致；
        /// 这里防的是「浏览器替用户自动发出的跨站请求」，不是防伪造，身份校验仍靠令牌。
        /// 两个头都没有时放行（curl / 播放器 / 投屏客户端不会带来源头）。
        /// </para>
        /// </summary>
        private static bool IsSameOriginWrite(HttpRequest request)
        {
            string host;
            request.Headers.TryGetValue("Host", out host);

            string origin;
            if (request.Headers.TryGetValue("Origin", out origin) && !string.IsNullOrEmpty(origin))
                return HttpOrigin.IsSameOrigin(origin, host);

            string referer;
            if (request.Headers.TryGetValue("Referer", out referer) && !string.IsNullOrEmpty(referer))
                return HttpOrigin.IsSameOrigin(referer, host);

            return true;
        }

        private void Route(HttpRequest request, HttpResponse response)
        {
            string path = (request.Path ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path))
                path = "/";

            if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) {
                WriteError(response, 405, "only GET/HEAD/POST supported");
                return;
            }

            // 写操作只接受 POST，避免被浏览器预取或爬虫误触发。
            // 投屏控制同样是写操作：/api/cast/stop 之类以前 GET 就能触发（拿图片标签就能停播），
            // 之前漏在写路径外，一并纳入。
            bool isWritePath = path.StartsWith("/api/rate/")
                || path.StartsWith("/api/watched/")
                || path.StartsWith("/api/labels/")
                || IsCastWritePath(path);
            if (isWritePath) {
                if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)) {
                    WriteError(response, 405, "this endpoint requires POST");
                    return;
                }

                // POST 还不够：跨站表单也能发 POST，必须校验来源（只改服务端，前端同源 fetch 自带 Origin）
                if (!IsSameOriginWrite(request)) {
                    string logHost, logOrigin, logReferer;
                    request.Headers.TryGetValue("Host", out logHost);
                    request.Headers.TryGetValue("Origin", out logOrigin);
                    request.Headers.TryGetValue("Referer", out logReferer);
                    App.Logger?.Warn($"拒绝跨站写请求：{path} Host={logHost} Origin={logOrigin} Referer={logReferer}");
                    WriteError(response, 403, "cross-site write rejected");
                    return;
                }
            }

            if (path == "/" || path == "/index.html") {
                // 优先返回内嵌的移动端页面；找不到则退回 API 说明
                if (TryServeWebPage(response, "index.html"))
                    return;

                response.WriteText(200, "text/plain; charset=utf-8",
                    "ReelIsle LAN API\n\nGET /api/libraries\nGET /api/videos?page=1&pageSize=20&dbId=&keyword=&sort=\nGET /api/video/{dataId}\nGET /image/{small|big|preview}/{dataId}\nGET /image/actor/{actorId}\nGET /stream/{dataId}");
                return;
            }

            /* ---- 鉴权相关接口：本身不要求令牌 ---- */
            if (path == "/api/health") {
                // 排障用：明确告诉调用方「现在发的是不是本次构建的页面」。
                // 不校验口令——被口令锁在门外时更需要这个信息。
                HandleHealth(response);
                return;
            }

            if (path == "/api/auth/status") {
                HandleAuthStatus(request, response);
                return;
            }

            if (path == "/api/auth/login") {
                HandleAuthLogin(request, response);
                return;
            }

            if (path == "/api/auth/logout") {
                // 令牌是自包含的（无服务端会话表），退出只需客户端丢弃令牌。
                // 这里返回成功让前端流程完整，真正的失效靠桌面端改口令。
                WriteJson(response, new { ok = true });
                return;
            }

            /* ---- 以下全部需要鉴权 ---- */
            if (!CheckAccess(request, response, path))
                return;

            if (path == "/api/hls/stats") {
                WriteJson(response, BuildHlsStatsSnapshot());
                return;
            }

            if (path == "/api/libraries") {
                WriteJson(response, HandleLibraries());
                return;
            }

            if (path == "/api/videos") {
                HandleVideoList(request, response);
                return;
            }

            if (path.StartsWith("/api/video/")) {
                HandleVideoDetail(request, response, path);
                return;
            }

            if (path.StartsWith("/image/")) {
                HandleImage(request, response, path);
                return;
            }

            if (path.StartsWith("/stream/")) {
                HandleStream(request, response, path);
                return;
            }

            if (path.StartsWith("/faststream/")) {
                HandleFaststream(request, response, path);
                return;
            }

            if (path.StartsWith("/hls/")) {
                HandleHls(request, response, path);
                return;
            }

            // 随机推荐
            if (path == "/api/random") {
                HandleRandom(request, response);
                return;
            }

            // 相似推荐
            if (path.StartsWith("/api/similar/")) {
                HandleSimilar(request, response, path);
                return;
            }

            // 筛选维度列表
            if (path == "/api/filters") {
                HandleFilters(request, response);
                return;
            }

            // 收藏 / 评分（写操作）
            if (path.StartsWith("/api/rate/")) {
                HandleRate(request, response, path);
                return;
            }

            // 标记已看（写操作）
            if (path.StartsWith("/api/watched/")) {
                HandleWatched(request, response, path);
                return;
            }

            // 自定义标签增删（写操作，只改 metadata_to_label）
            if (path.StartsWith("/api/labels/")) {
                HandleLabels(request, response, path);
                return;
            }

            // 投屏（DLNA）
            if (path == "/api/cast/devices") {
                HandleCastDevices(request, response);
                return;
            }

            if (path.StartsWith("/api/cast/")) {
                HandleCastControl(request, response, path);
                return;
            }

            // 其它静态资源（页面引用的 css/js/图片等）
            if (TryServeWebPage(response, path.TrimStart('/'))) {
                return;
            }

            WriteError(response, 404, "Not Found");
        }

        #region "收藏与评分"

        /// <summary>
        /// POST /api/rate/{dataId}?grade=4.5
        /// <para>
        /// 设置评分。桌面端把「我的收藏」定义为 <c>Grade &gt; 0</c>，
        /// 所以「收藏一部片」= 给它打分，取消收藏 = 设为 0。
        /// 这里沿用同一语义，保证手机端与桌面端数据完全一致。
        /// </para>
        /// </summary>
        private void HandleRate(HttpRequest request, HttpResponse response, string path)
        {
            try {
                long dataId = ParseLong(path.Substring("/api/rate/".Length), 0);
                if (dataId <= 0) {
                    WriteError(response, 400, "invalid dataId");
                    return;
                }

                string raw = GetQuery(request, "grade");
                double grade;
                if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out grade)) {
                    WriteError(response, 400, "invalid grade");
                    return;
                }
                // 评分范围 0-5，0 表示取消收藏
                if (grade < 0) grade = 0;
                if (grade > 5) grade = 5;

                var mapper = MapperManager.metaDataMapper;
                if (mapper == null) {
                    WriteError(response, 500, "mapper unavailable");
                    return;
                }

                string sql = "update metadata set Grade=" +
                    grade.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    $", UpdateDate='{DateTime.Now:yyyy-MM-dd HH:mm:ss}' where DataID={dataId}";
                int affected = mapper.ExecuteNonQuery(sql);
                if (affected <= 0) {
                    // update 一行都没命中 = 这个 DataID 不存在；以前照样回 ok:true
                    WriteError(response, 404, "video not found");
                    return;
                }

                App.Logger?.Info($"评分已更新：DataID={dataId} Grade={grade}");
                WriteJson(response, new { ok = true, dataId, grade });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/rate 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// POST /api/watched/{dataId}
        /// <para>
        /// 记录一次观看：ViewCount +1，ViewDate 设为当前时间。
        /// 桌面端的「最近播放」按 ViewDate 过滤，因此这里必须写这个字段。
        /// </para>
        /// </summary>
        private void HandleWatched(HttpRequest request, HttpResponse response, string path)
        {
            try {
                long dataId = ParseLong(path.Substring("/api/watched/".Length), 0);
                if (dataId <= 0) {
                    WriteError(response, 400, "invalid dataId");
                    return;
                }

                var mapper = MapperManager.metaDataMapper;
                if (mapper == null) {
                    WriteError(response, 500, "mapper unavailable");
                    return;
                }

                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string sql = $"update metadata set ViewCount=ViewCount+1, ViewDate='{now}' where DataID={dataId}";
                int affected = mapper.ExecuteNonQuery(sql);
                if (affected <= 0) {
                    // 同上：没命中行就是 DataID 不存在，不能回 ok:true 骗前端
                    WriteError(response, 404, "video not found");
                    return;
                }

                WriteJson(response, new { ok = true, dataId, viewDate = now });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/watched 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// POST /api/labels/add/{dataId}?name= 或 POST /api/labels/remove/{dataId}?name=
        /// <para>
        /// 只改桌面自定义标签表 <c>metadata_to_label</c>，与标签戳
        /// <c>common_tagstamp</c>/<c>metadata_to_tagstamp</c> 无关，也不写 metadata.Label。
        /// 增删均幂等：已存在再加、或本就不存在再删，都返回 200 且 Changed=false。
        /// </para>
        /// </summary>
        private void HandleLabels(HttpRequest request, HttpResponse response, string path)
        {
            try {
                string rest = path.Substring("/api/labels/".Length);
                int slash = rest.IndexOf('/');
                if (slash <= 0) {
                    WriteError(response, 404, "Not Found");
                    return;
                }
                string action = rest.Substring(0, slash);
                string idPart = rest.Substring(slash + 1);
                bool isAdd = string.Equals(action, "add", StringComparison.OrdinalIgnoreCase);
                bool isRemove = string.Equals(action, "remove", StringComparison.OrdinalIgnoreCase);
                if ((!isAdd && !isRemove) || idPart.IndexOf('/') >= 0) {
                    WriteError(response, 404, "Not Found");
                    return;
                }

                long dataId = ParseLong(idPart, 0);
                if (dataId <= 0) {
                    WriteError(response, 400, "invalid dataId");
                    return;
                }

                // 名称是自由文本：trim 后校验空、长度与控制字符（含 U+0007 分隔符）。
                string rawName = GetQuery(request, "name");
                string name = rawName == null ? string.Empty : rawName.Trim();
                if (name.Length == 0) {
                    WriteError(response, 400, "label name is required");
                    return;
                }
                if (name.Length > 200) {
                    WriteError(response, 400, "label name too long");
                    return;
                }
                foreach (char ch in name) {
                    if (char.IsControl(ch)) {
                        WriteError(response, 400, "label name contains control characters");
                        return;
                    }
                }

                var mapper = MapperManager.videoMapper;
                if (mapper == null) {
                    WriteError(response, 500, "mapper unavailable");
                    return;
                }
                if (!VideoExists(mapper, dataId)) {
                    WriteError(response, 404, "video not found");
                    return;
                }

                string literal = SqlStringLiteral(name);
                int affected;
                if (isAdd) {
                    // unique(DataID,LabelName) + insert or ignore 保证并发/重复提交幂等
                    affected = mapper.ExecuteNonQuery(
                        $"insert or ignore into metadata_to_label(DataID, LabelName) values ({dataId}, {literal})");
                } else {
                    affected = mapper.ExecuteNonQuery(
                        $"delete from metadata_to_label where DataID={dataId} and LabelName={literal}");
                }
                bool changed = affected > 0;
                List<string> labels = ReadLabels(mapper, dataId);

                if (changed) {
                    App.Logger?.Info(isAdd
                        ? $"自定义标签已添加：DataID={dataId} Label={name}"
                        : $"自定义标签已移除：DataID={dataId} Label={name}");
                }
                WriteJson(response, new { ok = true, DataID = dataId, Labels = labels, Changed = changed });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/labels 失败: {ex}");
                try { WriteError(response, 500, "failed to update labels"); } catch { }
            }
        }

        /// <summary>目标必须是真实存在的视频（metadata.DataType=0）。</summary>
        private static bool VideoExists(ReelIsle.Mapper.VideoMapper mapper, long dataId)
        {
            var rows = mapper.Select(
                "select metadata.DataID from metadata_video " +
                "join metadata on metadata.DataID=metadata_video.DataID " +
                $"where metadata.DataID={dataId} and metadata.DataType=0 limit 1");
            return rows != null && rows.Count > 0;
        }

        /// <summary>
        /// 读取当前完整自定义标签。SQL 与 VideoMapper.SelectFields 的 Label 子查询同形，
        /// 经 SplitValues 后与列表/详情 DTO 的顺序和口径一致。
        /// </summary>
        private List<string> ReadLabels(ReelIsle.Mapper.VideoMapper mapper, long dataId)
        {
            string sep = ReelIsle.Common.ConstValues.Separator.ToString();
            var rows = mapper.Select(
                "select (select group_concat(LabelName,'" + sep + "') from metadata_to_label " +
                "where metadata_to_label.DataID=metadata.DataID) as Label " +
                $"from metadata where metadata.DataID={dataId}");
            if (rows == null || rows.Count == 0)
                return new List<string>();
            object value;
            rows[0].TryGetValue("Label", out value);
            return SplitValues(value == null ? null : Convert.ToString(value));
        }

        #endregion

        #region "鉴权"

        /// <summary>
        /// GET /api/health
        /// <para>
        /// 排障用：报告「现在实际发送的是哪一份网页」。
        /// <see cref="TryServeWebPage"/> 优先读磁盘 <c>Web\index.html</c>，读不到才用内嵌资源，
        /// 所以部署时只换了 exe、忘了同步拷页面，程序会一直发旧页面且无任何异常。
        /// 这里实时重算磁盘与内嵌两份的状态，不复用启动时的缓存结果，
        /// 避免「自检本身有 bug」时连诊断入口也一起失真。
        /// </para>
        /// </summary>
        private void HandleHealth(HttpResponse response)
        {
            bool hasDisk = false;
            bool hasEmbedded = false;
            long diskLength = -1;
            long embeddedLength = -1;
            bool identical = false;
            string error = null;

            try {
                string diskPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web", "index.html");
                byte[] disk = null;
                if (File.Exists(diskPath)) {
                    hasDisk = true;
                    disk = File.ReadAllBytes(diskPath);
                    diskLength = disk.Length;
                }

                var asm = typeof(LanServer).Assembly;
                using (var stream = asm.GetManifestResourceStream("ReelIsle.Resources.Web.index.html")) {
                    if (stream != null) {
                        hasEmbedded = true;
                        embeddedLength = stream.Length;

                        if (disk != null && disk.Length == stream.Length) {
                            var embedded = new byte[stream.Length];
                            int read = 0;
                            while (read < embedded.Length) {
                                int n = stream.Read(embedded, read, embedded.Length - read);
                                if (n <= 0) break;
                                read += n;
                            }
                            identical = read == embedded.Length;
                            if (identical) {
                                for (int i = 0; i < embedded.Length; i++) {
                                    if (embedded[i] != disk[i]) { identical = false; break; }
                                }
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                error = ex.Message;
            }

            // 实际生效的来源与 TryServeWebPage 的判断顺序一致
            string servedFrom = hasDisk ? "disk" : (hasEmbedded ? "embedded" : "none");

            WriteJson(response, new {
                ok = servedFrom != "none" && error == null,
                servedFrom,
                hasDisk,
                hasEmbedded,
                diskLength,
                embeddedLength,
                // 两份都在且内容一致时为 true；只有一份时为 null（无从比较）
                consistent = (hasDisk && hasEmbedded) ? (bool?)identical : null,
                // 核心告警：磁盘副本会把内嵌的新页面盖住
                stale = hasDisk && hasEmbedded && !identical,
                warning = WebPageWarning,
                error
            });
        }

        /// <summary>
        /// GET /api/auth/status
        /// <para>
        /// 前端启动时先问一次：需不需要口令、我这台设备是否已通过。
        /// 未启用到口令时 <c>required=false</c>，前端完全无感。
        /// </para>
        /// </summary>
        private void HandleAuthStatus(HttpRequest request, HttpResponse response)
        {
            bool required = _Auth.Enabled;
            string token = ExtractToken(request);
            bool authed = !required || _Auth.ValidateToken(token);

            WriteJson(response, new {
                required,
                authenticated = authed,
                // 口令未启用时告诉前端，方便在设置页展示状态
                message = required
                    ? (authed ? "已登录" : "需要口令")
                    : "未启用口令"
            });
        }

        /// <summary>
        /// POST /api/auth/login
        /// <para>Body: <c>{"password":"xxx"}</c> 或表单 <c>password=xxx</c></para>
        /// </summary>
        private void HandleAuthLogin(HttpRequest request, HttpResponse response)
        {
            try {
                if (!_Auth.Enabled) {
                    WriteJson(response, new {
                        ok = true,
                        required = false,
                        token = (string)null,
                        message = "未启用口令"
                    });
                    return;
                }

                string body = request.Body ?? string.Empty;
                string password = ExtractPassword(body);

                if (string.IsNullOrEmpty(password)) {
                    WriteError(response, 400, "请输入口令");
                    return;
                }

                string clientIp = GetClientIp(request);
                string error;
                if (!_Auth.CheckPassword(password, clientIp, out error)) {
                    App.Logger?.Warn($"LAN 登录失败 [{clientIp}]：{error}");
                    WriteError(response, 401, error);
                    return;
                }

                string token = _Auth.IssueToken();
                App.Logger?.Info($"LAN 登录成功 [{clientIp}]");
                WriteJson(response, new { ok = true, token });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/auth/login 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 统一鉴权入口。返回 false 表示已写出错误响应，调用方直接 return。
        /// </summary>
        private bool CheckAccess(HttpRequest request, HttpResponse response, string path)
        {
            if (!_Auth.Enabled)
                return true;

            // 媒体流允许用投屏临时令牌：投影仪拉流时无法带登录凭证
            if (path.StartsWith("/stream/")) {
                long dataId = ParseLong(path.Substring("/stream/".Length), 0);
                string castToken = GetQuery(request, "cast");
                if (_Auth.ValidateCastToken(castToken, dataId))
                    return true;

                // 正常登录过的设备直接拖进度条也需要能拉流
                if (_Auth.ValidateToken(ExtractToken(request)))
                    return true;

                WriteError(response, 401, "需要登录");
                return false;
            }

            if (_Auth.ValidateToken(ExtractToken(request)))
                return true;

            WriteError(response, 401, "需要登录");
            return false;
        }

        /// <summary>
        /// 从请求里取令牌。支持三种来源，优先级从高到低：
        /// <list type="number">
        /// <item><c>Authorization: Bearer xxx</c> —— 最标准</item>
        /// <item>查询串 <c>?token=xxx</c> —— 兼容 img/src、video/src 这类无法带头部的场景</item>
        /// <item>Cookie <c>reelisle_token=xxx</c>（新名）；兼容旧名 <c>jvedio_token=xxx</c>（同 HMAC 令牌）</item>
        /// </list>
        /// </summary>
        private static string ExtractToken(HttpRequest request)
        {
            string auth = null;
            if (request.Headers.TryGetValue("Authorization", out auth) && !string.IsNullOrEmpty(auth)) {
                if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    return auth.Substring(7).Trim();
            }

            string q = GetQuery(request, "token");
            if (!string.IsNullOrEmpty(q))
                return q;

            string cookie;
            if (request.Headers.TryGetValue("Cookie", out cookie) && !string.IsNullOrEmpty(cookie)) {
                // 同时接受新 Cookie 名 reelisle_token 与旧名 jvedio_token（令牌本身同为 HMAC，与名称无关）；
                // 两者同时出现时新名优先，旧名作为回退。
                string legacyToken = null;
                foreach (string part in cookie.Split(';')) {
                    string p = part.Trim();
                    int eq = p.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    string cookieName = p.Substring(0, eq);
                    if (string.Equals(cookieName, "reelisle_token", StringComparison.OrdinalIgnoreCase))
                        return p.Substring(eq + 1);
                    if (string.Equals(cookieName, "jvedio_token", StringComparison.OrdinalIgnoreCase) && legacyToken == null)
                        legacyToken = p.Substring(eq + 1);
                }
                if (legacyToken != null)
                    return legacyToken;
            }

            return null;
        }

        /// <summary>
        /// 从请求体里取口令。同时支持 JSON 和表单两种格式，
        /// 前端可以任选，不强制依赖 JSON。
        /// </summary>
        private static string ExtractPassword(string body)
        {
            if (string.IsNullOrEmpty(body))
                return null;

            string trimmed = body.Trim();

            if (trimmed.StartsWith("{")) {
                try {
                    var obj = JsonConvert.DeserializeObject<Dictionary<string, string>>(trimmed);
                    string pwd;
                    if (obj != null && obj.TryGetValue("password", out pwd))
                        return pwd;
                } catch {
                    // 落到表单解析
                }
            }

            foreach (string part in body.Split('&')) {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (part.Substring(0, eq) == "password")
                    return WebUtility.UrlDecode(part.Substring(eq + 1));
            }

            return null;
        }

        /// <summary>
        /// 取客户端 IP（规范化 IPv4/IPv6，不带端口），用于登录失败限速。
        /// <para>
        /// 公网经 HK Nginx 只回环连回本服务，所有 socket 地址都会是 127.0.0.1/::1；
        /// 仅此时信任 Nginx 已覆盖的 <c>X-Real-IP</c>（绝不读 X-Forwarded-For），并用
        /// IPAddress.TryParse 校验后返回规范化地址。非 loopback 的局域网直连一律用
        /// socket 源 IP，伪造 X-Real-IP 无效，避免绕过按真实来源独立计数。
        /// </para>
        /// </summary>
        private static string GetClientIp(HttpRequest request)
        {
            try {
                if (request == null)
                    return "?";
                string ep = request.RemoteEndPoint;
                if (string.IsNullOrEmpty(ep))
                    return "?";

                IPAddress socketIp = ParseSocketAddress(ep);
                if (socketIp != null && socketIp.IsIPv4MappedToIPv6)
                    socketIp = socketIp.MapToIPv4();

                if (socketIp != null && IPAddress.IsLoopback(socketIp)) {
                    string realIp;
                    if (request.Headers != null
                        && request.Headers.TryGetValue("X-Real-IP", out realIp)) {
                        string normalized;
                        if (TryNormalizeClientIp(realIp, out normalized))
                            return normalized;
                    }
                }
                if (socketIp != null)
                    return socketIp.ToString();

                // 非正常端点格式的兜底，保持旧行为（去掉末尾 :port）
                int idx = ep.LastIndexOf(':');
                return idx > 0 ? ep.Substring(0, idx) : ep;
            } catch {
                return "?";
            }
        }

        /// <summary>解析 HttpRequest.RemoteEndPoint 里的源 IP，支持 IPv4、[IPv6]:port 与裸 IPv6。</summary>
        private static IPAddress ParseSocketAddress(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
                return null;
            string ep = endpoint.Trim();
            IPAddress ip;
            if (IPAddress.TryParse(ep, out ip))
                return ip;
            if (ep[0] == '[') {
                int close = ep.IndexOf(']');
                if (close > 1 && IPAddress.TryParse(ep.Substring(1, close - 1), out ip))
                    return ip;
            }
            int idx = ep.LastIndexOf(':');
            if (idx > 0 && ep.IndexOf(':') == idx) {
                if (IPAddress.TryParse(ep.Substring(0, idx), out ip))
                    return ip;
            }
            return null;
        }

        /// <summary>校验并规范化 X-Real-IP；拒绝带 zone/scope 的地址与非法文本。</summary>
        private static bool TryNormalizeClientIp(string raw, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            IPAddress ip;
            if (!IPAddress.TryParse(raw.Trim(), out ip))
                return false;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6) {
                try {
                    if (ip.ScopeId != 0)
                        return false;
                } catch {
                    return false;
                }
                if (ip.IsIPv4MappedToIPv6)
                    ip = ip.MapToIPv4();
            }
            normalized = ip.ToString();
            return true;
        }

        #endregion

        #region "投屏（DLNA）"

        /// <summary>
        /// GET /api/cast/devices?refresh=1
        /// <para>
        /// 列出局域网内可投屏的设备。
        /// 默认走缓存（发现一次约 2 秒，不该每次点开面板都等），
        /// 传 refresh=1 强制重新搜索。
        /// </para>
        /// </summary>
        private void HandleCastDevices(HttpRequest request, HttpResponse response)
        {
            try {
                bool refresh = GetQuery(request, "refresh") == "1";

                List<DlnaDevice> devices;
                if (refresh || _castDevices == null) {
                    devices = _Caster.Discover();
                    _castDevices = devices;
                    _castDevicesAt = DateTime.UtcNow;
                } else {
                    devices = _castDevices;
                }

                WriteJson(response, new {
                    Items = devices.Select(d => new {
                        d.Name,
                        d.Ip,
                        d.Model,
                        d.ControlUrl
                    }).ToList(),
                    current = _Caster.Current?.Name,
                    scannedAt = _castDevicesAt.ToString("HH:mm:ss")
                });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/cast/devices 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>设备列表缓存：避免每次开面板都花 2 秒搜索</summary>
        private List<DlnaDevice> _castDevices;

        private DateTime _castDevicesAt;

        /// <summary>
        /// 投屏控制。
        /// <list type="bullet">
        /// <item>POST /api/cast/play/{dataId}?device=设备名</item>
        /// <item>POST /api/cast/pause</item>
        /// <item>POST /api/cast/resume</item>
        /// <item>POST /api/cast/stop</item>
        /// <item>POST /api/cast/seek?seconds=120</item>
        /// <item>GET  /api/cast/status</item>
        /// </list>
        /// </summary>
        private void HandleCastControl(HttpRequest request, HttpResponse response, string path)
        {
            try {
                string action = path.Substring("/api/cast/".Length);
                string query = action.IndexOf('?') >= 0 ? action.Substring(action.IndexOf('?')) : string.Empty;
                if (query.Length > 0)
                    action = action.Substring(0, action.IndexOf('?'));

                // ---- 状态查询 ----
                if (action == "status") {
                    var cur = _Caster.Current;
                    if (cur == null) {
                        WriteJson(response, new { casting = false, device = (string)null, state = "STOPPED", position = "00:00:00", duration = "00:00:00" });
                        return;
                    }

                    // 状态和进度是两个不同的 SOAP 动作，必须分别取：
                    // RelTime/TrackDuration 只在 GetPositionInfo 里。
                    string info = _Caster.GetTransportInfo();
                    string pos = _Caster.GetPositionInfo();

                    WriteJson(response, new {
                        casting = true,
                        device = cur.Name,
                        state = ExtractXmlTag(info, "CurrentTransportState") ?? "unknown",
                        position = ExtractXmlTag(pos, "RelTime") ?? "00:00:00",
                        duration = ExtractXmlTag(pos, "TrackDuration") ?? "00:00:00"
                    });
                    return;
                }

                // ---- 开始投屏 ----
                if (action.StartsWith("play/")) {
                    long dataId = ParseLong(action.Substring("play/".Length), 0);
                    if (dataId <= 0) {
                        WriteError(response, 400, "invalid dataId");
                        return;
                    }

                    var video = MapperManager.videoMapper?.SelectVideoByID(dataId);
                    if (video == null || string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path)) {
                        WriteError(response, 404, "file not found");
                        return;
                    }

                    // 找目标设备：优先按名字精确匹配，其次找当前设备
                    string wantDevice = GetQuery(request, "device");
                    DlnaDevice target = null;
                    if (!string.IsNullOrEmpty(wantDevice) && _castDevices != null) {
                        target = _castDevices.FirstOrDefault(d =>
                            string.Equals(d.Name, wantDevice, StringComparison.CurrentCulture));
                    }
                    if (target == null)
                        target = _Caster.Current;
                    if (target == null && _castDevices != null && _castDevices.Count > 0)
                        target = _castDevices[0];

                    if (target == null) {
                        WriteError(response, 404, "没有可用的投屏设备，请先搜索设备");
                        return;
                    }

                    // 投屏地址必须用「和设备同网段」的本机 IP：
                    // 投影仪访问不到 127.0.0.1，也不一定访问得到 VPN 网卡的地址。
                    string localIp = GetLocalIpFor(target.Ip);
                    string mediaUrl = $"http://{localIp}:{Port}/stream/{dataId}";

                    // 启用了口令时，投影仪无法带登录凭证，
                    // 所以在流地址上拼一个 10 分钟有效的投屏专用令牌。
                    if (_Auth.Enabled) {
                        string castToken = _Auth.IssueCastToken(dataId);
                        mediaUrl += "?cast=" + WebUtility.UrlEncode(castToken);
                    }
                    // 与列表接口口径一致：投屏标题也用归一化后的识别码
                    string title = !string.IsNullOrEmpty(video.VID) ? ReelIsle.Identity.Identify.NormalizeVID(video.VID)
                        : (!string.IsNullOrEmpty(video.Title) ? video.Title
                            : Path.GetFileNameWithoutExtension(video.Path));

                    if (!_Caster.Cast(target, mediaUrl, title)) {
                        WriteError(response, 502, "投屏指令被设备拒绝");
                        return;
                    }

                    // 与手机端直接播放一致：投屏也算「看过」
                    // 统计失败不影响投屏（旧实现是空 catch，现在改成显式 Try + 写日志）
                    MapperManager.metaDataMapper?.TryExecuteNonQuery(
                        $"update metadata set ViewCount=ViewCount+1, ViewDate='{DateTime.Now:yyyy-MM-dd HH:mm:ss}' where DataID={dataId}");

                    WriteJson(response, new { ok = true, device = target.Name, dataId, url = mediaUrl });
                    return;
                }

                // ---- 播放控制 ----
                // stop 要幂等：前端关闭页面时可能重复调用，
                // 当前没有投屏就直接返回成功，不要报 502。
                if (action == "stop" && _Caster.Current == null) {
                    WriteJson(response, new { ok = true, action, alreadyStopped = true });
                    return;
                }

                bool ok;
                switch (action) {
                    case "pause": ok = _Caster.Pause(); break;
                    case "resume": ok = _Caster.Resume(); break;
                    case "stop": ok = _Caster.Stop(); break;
                    case "seek":
                        ok = _Caster.Seek(ParseInt(GetQuery(request, "seconds"), 0));
                        break;
                    default:
                        WriteError(response, 404, "unknown action");
                        return;
                }

                if (!ok) {
                    WriteError(response, 502, "设备未响应");
                    return;
                }
                WriteJson(response, new { ok = true, action });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/cast 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 从 XML 文本里取第一个同名标签的内容。取不到返回 null。
        /// <para>用于解析 DLNA 设备返回的 SOAP 响应。</para>
        /// </summary>
        private static string ExtractXmlTag(string xml, string tag)
        {
            if (string.IsNullOrEmpty(xml))
                return null;
            var m = System.Text.RegularExpressions.Regex.Match(xml,
                "<" + tag + ">(.*?)</" + tag + ">",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        #endregion

        #region "随机推荐与相似推荐"

        /// <summary>
        /// 相似推荐的最低分。低于这个分数说明加权总分里没有有效相似信号，不该凑数展示。
        /// <para>
        /// 但它**不再是唯一门槛**：多演员合集只和候选共享 1 位女优时，加权总分天然偏低
        /// （0.42 × 1/13 ≈ 0.03），这却是实打实的强信号。所以下限之外还有
        /// <see cref="IsStrongSignal"/> 的分维度放行，见 <see cref="QualifiesAsSimilar"/>。
        /// </para>
        /// </summary>
        private const double SIMILAR_MIN_SCORE = 0.09;

        /// <summary>
        /// 排序分档宽度：档内随机打散、档间严格按分数。
        /// 反复打开同一部不会永远看到一模一样的列表，但低分内容顶不上来。
        /// </summary>
        private const double SIMILAR_SORT_BAND = 0.03;

        /// <summary>
        /// 一条推荐里「同厂商」最多占多少。厂商是有效信号，但不能垄断整块推荐：
        /// 改前实测连续两步同厂商 73.8%（全库随机跳基线 3.1%），等于厂商之外的内容进不来。
        /// 超上限的候选先挂起，其它维度凑不满时才回填——不为多样性留白。
        /// 同系列（Series 字段相同）不吃这个上限，见 HandleSimilar 第 7 步。
        /// </summary>
        private const double SIMILAR_MAX_STUDIO_SHARE = 1.0 / 3;

        /// <summary>演员交集饱和底数：1-(1-0.55)^k → 1 位 0.45、2 位 0.70、3 位 0.83。</summary>
        private const double ACTOR_SATURATE = 0.55;

        /// <summary>演员分里「重叠系数」占的比重，剩下的给交集饱和项。</summary>
        private const double ACTOR_OVERLAP_MIX = 0.6;

        /// <summary>类别分里「Jaccard」占的比重，剩下的给重叠系数。</summary>
        private const double GENRE_JACCARD_MIX = 0.5;

        /// <summary>类别交集至少这么多 token，才算「有分量的同类别」。</summary>
        private const int GENRE_STRONG_COUNT = 2;

        /// <summary>类别分至少这么高，才算「有内容信号」（挡住只沾一个通用标签的情况）。</summary>
        private const double GENRE_CONTENT_SCORE = 0.20;

        /// <summary>
        /// 番号字母前缀相同给的分。厂牌代码前缀相同 ≠ 同一系列，
        /// 只作弱信号参与排序，不能单独把一条边送过下限。
        /// </summary>
        private const double CODE_PREFIX_WEAK_SCORE = 0.30;

        /// <summary>按类别取候选时用源片的前几个 Genre token（限制 SQL 长度，不影响召回）。</summary>
        private const int GENRE_POOL_TOKENS = 4;

        /// <summary>按类别取候选的条数，与其它通道同级。</summary>
        private const int GENRE_POOL_LIMIT = 60;

        // 打分权重。rich = 源片有演员或导演；poor = 只有文件名（短片/无元数据）。
        // 两套权重各自合计为 1，norm 只是防御性归一。
        private const double W_ACTOR_RICH = 0.38, W_GENRE_RICH = 0.18, W_DIRECTOR_RICH = 0.10,
            W_SERIES_RICH = 0.12, W_PLOT_RICH = 0.06, W_STUDIO_RICH = 0.10, W_NAME_RICH = 0.06;
        private const double W_ACTOR_POOR = 0.02, W_GENRE_POOR = 0.26, W_DIRECTOR_POOR = 0.02,
            W_SERIES_POOR = 0.06, W_PLOT_POOR = 0.08, W_STUDIO_POOR = 0.06, W_NAME_POOR = 0.50;

        /// <summary>
        /// GET /api/random?count=20&amp;dbId=&amp;strategy=
        /// <para>
        /// 随机推荐。**刻意保持均匀随机**（每条记录等概率），不按播放/评分加权：
        /// 加权随机会把「看过的、评分高的」反复推回来，几轮之后首页就只剩那几百部，
        /// 冷门内容永远不出现——这正是信息茧房。均匀随机让用户在随机页真正遇到新东西。
        /// </para>
        /// <para>
        /// 上一轮实测（200 批 × 20 条）覆盖率 86.8%，卡方检验通过：分布没有偏斜，
        /// 不会出现「刷新两次看到大量重复」的问题，也就没有再引入权重的必要。
        /// </para>
        /// <para>
        /// 响应里的 <c>Strategy</c> 如实回显 <c>uniform</c>：之前固定回显 "weighted"，
        /// 和实际行为不符，调试时会误导。
        /// </para>
        /// </summary>
        private void HandleRandom(HttpRequest request, HttpResponse response)
        {
            try {
                int count = ParseInt(GetQuery(request, "count"), 20);
                if (count < 1) count = 20;
                if (count > 60) count = 60;

                long dbId = ParseLong(GetQuery(request, "dbId"), 0);
                string strategy = GetQuery(request, "strategy");

                var items = PickRandom(dbId, count, strategy);
                WriteJson(response, new { Items = items, Count = items.Count, Strategy = "uniform" });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/random 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 均匀随机取样（不是加权随机，理由见 <see cref="HandleRandom"/>）。
        /// <para>
        /// 实现上不查全表再排序（2362 条虽小但没必要），
        /// 而是「随机 offset 多次取样 + 去重」，实测 1.7ms。
        /// </para>
        /// <para>
        /// <paramref name="strategy"/> 只是回显用的入参，不影响取样方式。
        /// </para>
        /// </summary>
        private List<VideoSummaryDto> PickRandom(long dbId, int count, string strategy)
        {
            var result = new List<VideoSummaryDto>();
            var mapper = MapperManager.videoMapper;
            if (mapper == null)
                return result;

            string dbWhere = dbId > 0 ? $" and metadata.DBId={dbId}" : string.Empty;

            // 取总量用于随机 offset
            long total = 0;
            try {
                var rows = mapper.Select($"select count(*) as c from metadata where DataType=0{dbWhere}");
                if (rows != null && rows.Count > 0) {
                    object v;
                    rows[0].TryGetValue("c", out v);
                    if (v != null) total = Convert.ToInt64(v);
                }
            } catch {
                return result;
            }
            if (total <= 0)
                return result;

            // 均匀随机：随机 offset 取样，不做任何加权
            var seen = new HashSet<long>();
            var rnd = new Random();
            int attempts = 0;
            int maxAttempts = count * 6;   // 去重失败上限，避免死循环

            while (result.Count < count && attempts < maxAttempts) {
                attempts++;
                long offset = rnd.Next(0, (int)total);
                try {
                    var rows = mapper.Select(
                        "select " + string.Join(",", VideoMapper.SelectFields) +
                        " from metadata_video join metadata on metadata.DataID=metadata_video.DataID" +
                        $" where metadata.DataType=0{dbWhere} limit 1 offset {offset}");

                    if (rows == null || rows.Count == 0)
                        continue;

                    var list = mapper.ToEntity<Video>(rows, typeof(Video).GetProperties(), false);
                    if (list == null || list.Count == 0)
                        continue;

                    var v = list[0];
                    if (!seen.Add(v.DataID))
                        continue;

                    result.Add(ToSummary(v));
                } catch {
                    // 单条失败不影响整体
                }
            }

            return result;
        }

        /// <summary>
        /// GET /api/similar/{dataId}?count=12
        /// <para>
        /// 相似推荐 = 粗筛候选 + 内容信号加权打分。
        /// </para>
        /// <para>
        /// 为什么不再用「共同演员 → 同系列 → 同发行商」的固定优先级：
        /// 那样前 N 条会被同演员作品完全占满，系列/发行商/新鲜内容永远排不上；
        /// 而短片（没有演员/导演/剧情）只能落到随机兜底，等于没有推荐。
        /// </para>
        /// <para>
        /// 权重按内容形态自动切换（详见 <see cref="W_ACTOR_RICH"/> 等常量）：
        /// 有演员或导演 → 演员 38%、类别 18%、导演 10%、同系列 12%、厂商 10%、
        /// 剧情 6%、文件名 6%；
        /// 只有文件名（短片/无码片）→ 文件名 50%、类别 26% 为主，因为这类记录没有演员、
        /// 导演、剧情，文件名里的系列前缀是唯一可靠信号。
        /// </para>
        /// <para>
        /// 排序时再对「同档候选」做随机打散（0.03 一档），
        /// 反复打开同一部不会永远看到一模一样的列表，但不会把低分内容顶上来。
        /// </para>
        /// </summary>
        private void HandleSimilar(HttpRequest request, HttpResponse response, string path)
        {
            try {
                long dataId = ParseLong(path.Substring("/api/similar/".Length), 0);
                if (dataId <= 0) {
                    WriteError(response, 400, "invalid dataId");
                    return;
                }

                int count = ParseInt(GetQuery(request, "count"), 12);
                if (count < 1) count = 12;
                if (count > 30) count = 30;

                var mapper = MapperManager.videoMapper;
                if (mapper == null) {
                    WriteJson(response, new { Items = new List<VideoSummaryDto>() });
                    return;
                }

                Video source = mapper.SelectVideoByID(dataId);
                if (source == null) {
                    WriteJson(response, new { Items = new List<VideoSummaryDto>() });
                    return;
                }

                var seen = new HashSet<long> { dataId };
                var pool = new Dictionary<long, Video>();

                // 1) 同演员（最强的人物偏好信号）
                AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                    " and metadata.DataID in (select mta.DataID from metadata_to_actor mta " +
                    "where mta.ActorID in (select ActorID from metadata_to_actor where DataID=" + dataId + "))",
                    "metadata.Grade desc, metadata.DataID desc", 120));

                // 2) 同导演
                if (!string.IsNullOrEmpty(source.Director)) {
                    AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                        " and metadata_video.Director != '' and metadata_video.Director = " + SqlStringLiteral(source.Director),
                        "metadata.Grade desc, metadata.DataID desc", 60));
                }

                // 3) 同系列 / 同发行商
                if (!string.IsNullOrEmpty(source.Series)) {
                    AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                        " and metadata_video.Series != '' and metadata_video.Series = " + SqlStringLiteral(source.Series),
                        "metadata.Grade desc, metadata.DataID desc", 60));
                }
                if (!string.IsNullOrEmpty(source.Studio)) {
                    AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                        " and metadata_video.Studio != '' and metadata_video.Studio = " + SqlStringLiteral(source.Studio),
                        "metadata.Grade desc, metadata.DataID desc", 40));
                }

                // 4) 文件名 / 番号前缀相似（短片的主信号）。
                //    注意 Path 在 metadata 表（metadata_video 里没有），
                //    比对时先去掉空格：「萌宅卡 網聊…」与「萌宅卡 女仆…」的系列标记
                //    是「萌宅卡」，中间的空格会让 LIKE 漏掉兄弟文件。
                foreach (string seed in BuildSimilarSeeds(source)) {
                    AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                        " and replace(metadata.Path,' ','') like '%" + EscapeLikeValue(seed) + "%'",
                        "metadata.Grade desc, metadata.DataID desc", 40));
                    if (pool.Count >= 400)
                        break;
                }

                // 4.5) 同目录：短片系列基本都是一个文件夹一部/一套，
                //      没有演员、导演、番号时，同目录是最可靠的「同系列」信号。
                //      但只对「小文件夹」生效——番号片常被堆在一个大目录里，
                //      那里同目录毫无意义（等于随机），必须排除。
                string folder = LastFolderNameOf(source.Path);
                bool folderIsSeries = false;
                if (folder.Length >= 2) {
                    string folderWhere = " and metadata.Path like '%" + EscapeLikeValue(folder) + "%'";
                    int siblings = CountSimilarCandidates(mapper, folderWhere);
                    folderIsSeries = siblings > 1 && siblings <= 40;
                    if (folderIsSeries) {
                        AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                            folderWhere, "metadata.Grade desc, metadata.DataID desc", 40));
                    }
                }

                // 4.6) 同类别：Genre 是「无演员 / 无导演 / 无系列 / 厂商也不特别」那批片
                //      唯一可用的内容信号。只把 Genre 加进打分是不够的——候选池里没有
                //      同类别的片，打分再合理也救不回整块空白（改前 227 部空列表里，
                //      有 38 部其实带 Genre）。
                //      谓词复用 VideoMapper.TokenPredicate：'\\u0007' 分隔 + 整 token 匹配，
                //      与桌面端类别筛选、与打分里的 SplitValues 同一口径。
                AddGenreSimilarPool(mapper, pool, seen, source);

                // 5) 随机样本：让推荐池有新鲜内容，也让上面的随机扰动真正起作用
                AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                    string.Empty, "RANDOM()", 80));

                pool.Remove(dataId);

                // 6) 打分排序
                //    分数本身不带随机：随机只用于「同档候选之间」打散顺序，
                //    否则随机分会污染下面的相似度下限判断（垃圾内容会靠运气过线）。
                var rnd = new Random();
                var scored = new List<SimilarCandidate>(pool.Count);
                foreach (var kv in pool) {
                    var cand = new SimilarCandidate { Video = kv.Value, Sim = ComputeSimilarity(source, kv.Value, folderIsSeries) };
                    cand.TieBreak = rnd.NextDouble();   // 只用于档内打散，每部一次，比较器保持自洽
                    scored.Add(cand);
                }
                scored.Sort(delegate (SimilarCandidate x, SimilarCandidate y) {
                    // 0.03 一档：档间严格按分数
                    int bx = (int)Math.Round(x.Sim.Score / SIMILAR_SORT_BAND);
                    int by = (int)Math.Round(y.Sim.Score / SIMILAR_SORT_BAND);
                    if (bx != by)
                        return by.CompareTo(bx);
                    // 同档内先同库：跨库同番号/同片的重复项让位给本库那份
                    bool xSameDb = x.Video.DBId == source.DBId;
                    bool ySameDb = y.Video.DBId == source.DBId;
                    if (xSameDb != ySameDb)
                        return xSameDb ? -1 : 1;
                    // 再随机打散：同一档里每次顺序不同，但不跨档
                    return y.TieBreak.CompareTo(x.TieBreak);
                });

                // 7) 下限 + 去重 + 厂商上限
                //    - 下限分维度生效：单维度强命中直接放行（见 QualifiesAsSimilar）
                //    - 同一番号只留一条：排序里已把「同库」放前面，这里先到先得
                //      （实测跨库重复番号 2 对：BBS-2048={3142,4159}、NMSL-001={4316,4053}）
                //    - 厂商超上限的候选挂起，其它维度凑不满时回填，不留白
                var result = new List<VideoSummaryDto>();
                var usedVid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var studioDeferred = new List<SimilarCandidate>();
                int maxSameStudio = Math.Max(1, (int)Math.Round(count * SIMILAR_MAX_STUDIO_SHARE));
                int sameStudio = 0;

                foreach (var cand in scored) {
                    if (result.Count >= count)
                        break;

                    if (!QualifiesAsSimilar(cand.Sim))
                        continue;

                    string vidKey = NormalizeSimilarVidKey(cand.Video.VID);
                    if (vidKey.Length > 0 && !usedVid.Add(vidKey))
                        continue;

                    // 同系列是真内容信号（Series 字段相同），不吃厂商上限：
                    // 上限针对的是「只有同厂商」的填充，不是针对同系列。
                    bool sameSeries = cand.Sim.Series >= 1;
                    if (cand.Sim.Studio >= 1 && !sameSeries && sameStudio >= maxSameStudio) {
                        studioDeferred.Add(cand);
                        continue;
                    }
                    if (cand.Sim.Studio >= 1)
                        sameStudio++;

                    result.Add(ToSummary(cand.Video));
                }

                foreach (var cand in studioDeferred) {
                    if (result.Count >= count)
                        break;
                    result.Add(ToSummary(cand.Video));
                }

                WriteJson(response, new { Items = result, Count = result.Count });
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/similar 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 按类别取候选：把源片的 Genre token（最多 <see cref="GENRE_POOL_TOKENS"/> 个）
        /// 交给 <see cref="VideoMapper.TokenPredicate"/> 拼成 OR 谓词，命中任一类别的片进池。
        /// <para>
        /// 取 60 条、按评分降序——和别的通道保持同一个限额与排序，池子总量可控；
        /// 真正的取舍交给后面的 <see cref="ComputeSimilarity"/>（只沾一个通用标签的候选
        /// 类别分会低于 <see cref="GENRE_CONTENT_SCORE"/>，过不了内容闸门）。
        /// </para>
        /// </summary>
        private void AddGenreSimilarPool(ReelIsle.Mapper.VideoMapper mapper,
            Dictionary<long, Video> pool, HashSet<long> seen, Video source)
        {
            List<string> tokens = SplitValues(source.Genre)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.Ordinal)
                .Take(GENRE_POOL_TOKENS)
                .ToList();
            if (tokens.Count == 0)
                return;

            string predicate = ReelIsle.Mapper.VideoMapper.TokenPredicate("metadata.Genre", tokens);
            if (string.IsNullOrEmpty(predicate))
                return;

            AddSimilarPool(pool, seen, SelectSimilarCandidates(mapper,
                " and " + predicate,
                "metadata.Grade desc, metadata.DataID desc", GENRE_POOL_LIMIT));
        }

        /// <summary>同一番号的归一化键（去尾部语言后缀、去空格、统一大写）。</summary>
        private string NormalizeSimilarVidKey(string vid)
        {
            string normalized = ReelIsle.Identity.Identify.NormalizeVID(vid);
            return string.IsNullOrWhiteSpace(normalized) ? string.Empty : normalized.Trim().ToUpperInvariant();
        }

        /// <summary>
        /// 一条候选的打分明细（各维度 0~1 + 交集中的 token 数）。
        /// 用 struct 是因为每次请求要算几百个候选，别给 GC 添活。
        /// </summary>
        private struct SimilarScore
        {
            public double Score;
            public double Actor;
            public double Genre;
            public double Director;
            public double Series;
            public double Studio;
            public double Plot;
            public double Name;
            public int SharedActors;
            public int SharedGenres;
            /// <summary>文件名走的是「番号前缀相同」那条路（弱信号，不能单独成边）。</summary>
            public bool PrefixSame;
        }

        /// <summary>候选 + 打分 + 档内随机键，供排序与筛选共用。</summary>
        private sealed class SimilarCandidate
        {
            public Video Video;
            public SimilarScore Sim;
            public double TieBreak;
        }

        /// <summary>
        /// 相似度打分：返回各维度明细 + 加权总分（0~1），不含随机扰动。
        /// <para>
        /// 为什么返回明细而不是一个 double：下限判断必须能「分维度生效」。
        /// 只拿到一个标量时，「只共享 1 位演员的多演员合集」（总分天然被稀释到 0.03 上下）
        /// 和「各处都沾一点」的垃圾无法区分，前者就被下限一起砍掉了。
        /// </para>
        /// <para>
        /// 各维度都做了「缺信号自动降权」：源记录没有演员时，演员权重让给文件名与类别，
        /// 这样短片也能按文件名找到同系列，而不是被一堆无关内容顶上来。
        /// </para>
        /// </summary>
        private SimilarScore ComputeSimilarity(Video source, Video candidate, bool folderIsSeries)
        {
            var sim = new SimilarScore();

            List<string> srcActors = SplitValues(source.ActorNames);
            bool rich = srcActors.Count > 0 || !string.IsNullOrEmpty(source.Director);

            int sharedActors;
            sim.Actor = ActorOverlap(srcActors, SplitValues(candidate.ActorNames), out sharedActors);
            sim.SharedActors = sharedActors;

            int sharedGenres;
            sim.Genre = GenreOverlap(source.Genre, candidate.Genre, out sharedGenres);
            sim.SharedGenres = sharedGenres;

            sim.Director = !string.IsNullOrEmpty(source.Director) &&
                string.Equals((source.Director ?? string.Empty).Trim(), (candidate.Director ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            sim.Series = !string.IsNullOrEmpty(source.Series) &&
                string.Equals((source.Series ?? string.Empty).Trim(), (candidate.Series ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            sim.Studio = !string.IsNullOrEmpty(source.Studio) &&
                string.Equals((source.Studio ?? string.Empty).Trim(), (candidate.Studio ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            sim.Plot = DiceSimilarity(source.Plot, candidate.Plot);

            bool prefixSame;
            sim.Name = NameSimilarity(source.Path, candidate.Path, out prefixSame);
            sim.PrefixSame = prefixSame;

            // 同目录视为强「同系列」信号：短片集合通常一个文件夹一套。
            // 只有小文件夹才算——大目录是堆放区，同目录没有任何意义。
            if (folderIsSeries) {
                string srcFolder = LastFolderNameOf(source.Path);
                if (srcFolder.Length >= 2 &&
                    string.Equals(srcFolder, LastFolderNameOf(candidate.Path), StringComparison.OrdinalIgnoreCase))
                    sim.Name = Math.Max(sim.Name, 0.85);
            }

            // 有演员或导演 → 以「人」为主；只有文件名 → 以文件名、类别为主
            double wActor = rich ? W_ACTOR_RICH : W_ACTOR_POOR;
            double wGenre = rich ? W_GENRE_RICH : W_GENRE_POOR;
            double wDirector = rich ? W_DIRECTOR_RICH : W_DIRECTOR_POOR;
            double wSeries = rich ? W_SERIES_RICH : W_SERIES_POOR;
            double wPlot = rich ? W_PLOT_RICH : W_PLOT_POOR;
            double wStudio = rich ? W_STUDIO_RICH : W_STUDIO_POOR;
            double wName = rich ? W_NAME_RICH : W_NAME_POOR;
            double norm = wActor + wGenre + wDirector + wSeries + wPlot + wStudio + wName;

            sim.Score = (wActor * sim.Actor + wGenre * sim.Genre + wDirector * sim.Director +
                wSeries * sim.Series + wPlot * sim.Plot + wStudio * sim.Studio + wName * sim.Name) / norm;

            // 随机扰动放在排序阶段做（见 HandleSimilar 的第 6 步）：
            // 这里必须返回「干净」的分数，相似度下限才不会误判。
            return sim;
        }

        /// <summary>
        /// 有没有「内容维度」命中。厂商、番号前缀都只是壳：
        /// 同厂牌/同番号既不代表同一部片，也不代表同一个系列
        /// （改前实测 20315 条推荐边里 34.7% 由前缀规则带进来，其中
        /// ABW-018（蜜美杏/多P·巨乳）→ ABW-204（八掛うみ/着衣·脚コキ）
        /// 这种演员不同、Genre 零重叠的照样进榜）。壳可以有，但不能单独撑起一条推荐。
        /// </summary>
        private bool HasContentMatch(SimilarScore sim)
        {
            if (sim.SharedActors > 0 || sim.Series >= 1 || sim.Director >= 1)
                return true;
            if (sim.SharedGenres > 0 && sim.Genre >= GENRE_CONTENT_SCORE)
                return true;
            if (sim.Plot >= 0.45)
                return true;
            // 中文系列名相同（短片的主要信号）；番号前缀那条路不算——见 NameSimilarity
            if (sim.Name >= 0.6 && !sim.PrefixSame)
                return true;
            return false;
        }

        /// <summary>
        /// 单维度强命中：即使加权总分没过 <see cref="SIMILAR_MIN_SCORE"/> 也该展示。
        /// <para>
        /// 典型场景：13 位演员的合集只和候选共享 1 位女优——加权总分不到 0.05，
        /// 但「同一位女优主演」本身就是强信号，不该被总分吞掉。
        /// </para>
        /// </summary>
        private bool IsStrongSignal(SimilarScore sim)
        {
            if (sim.SharedActors > 0 || sim.Series >= 1 || sim.Director >= 1)
                return true;
            if (sim.SharedGenres >= GENRE_STRONG_COUNT && sim.Genre >= 0.25)
                return true;
            // 同厂商 + 至少一个真实类别交集：厂商单独不行，加上类别才算「同一路内容」
            if (sim.Studio >= 1 && sim.SharedGenres > 0)
                return true;
            if (sim.Plot >= 0.45)
                return true;
            if (sim.Name >= 0.6 && !sim.PrefixSame)
                return true;
            return false;
        }

        /// <summary>
        /// 下限判断，分维度生效：
        /// <list type="number">
        /// <item>至少有一个内容维度命中，否则只有「壳」——不成边；</item>
        /// <item>单维度强命中直接放行，不看加权总分；</item>
        /// <item>否则加权总分要过 <see cref="SIMILAR_MIN_SCORE"/>。</item>
        /// </list>
        /// </summary>
        private bool QualifiesAsSimilar(SimilarScore sim)
        {
            // 只有「同番号前缀」这一条（连厂商/类别/演员都没有）：不成边。
            // 单列出来是为了让这条否决显式可见——哪怕剧情简介撞上几个字也不算数。
            if (sim.PrefixSame && sim.SharedActors == 0 && sim.SharedGenres == 0 &&
                sim.Series < 1 && sim.Director < 1 && sim.Studio < 1)
                return false;

            if (!HasContentMatch(sim))
                return false;
            if (IsStrongSignal(sim))
                return true;
            return sim.Score >= SIMILAR_MIN_SCORE;
        }

        /// <summary>
        /// 演员重合度。**刻意不用 Jaccard**：
        /// <para>
        /// Jaccard 的分母是并集，演员越多分母越大。多演员合集只和候选共享 1 位女优时
        /// Jaccard = 1/N，N=13 时只剩 0.077，演员分 0.42×0.077 ≈ 0.032 直接被下限砍掉——
        /// 结果就是「演员越多的片越推不出同演员作品」。
        /// 实测受害片：DataID 2033(HUNTA-544,5人)/2491(SDDE-383,6人)/2692(SQTE-394,6人)/
        /// 3017(OFJE-258,13人)，各有 10~52 部同演员兄弟，改前推荐列表全空。
        /// </para>
        /// <para>
        /// 改成「重叠系数 |交集|/min(|A|,|B|)」：衡量少的一方有多少落在多的一方里，
        /// 与演员总数无关；再混入交集饱和项 1-(1-p)^k，让共演 2 位稳定胜过共演 1 位。
        /// </para>
        /// </summary>
        private double ActorOverlap(List<string> a, List<string> b, out int shared)
        {
            shared = 0;
            var sa = ToTokenSet(a);
            var sb = ToTokenSet(b);
            if (sa.Count == 0 || sb.Count == 0)
                return 0;

            foreach (string name in sb)
                if (sa.Contains(name)) shared++;
            if (shared <= 0)
                return 0;

            double overlap = (double)shared / Math.Min(sa.Count, sb.Count);
            double saturate = 1 - Math.Pow(1 - ACTOR_SATURATE, shared);
            return ACTOR_OVERLAP_MIX * overlap + (1 - ACTOR_OVERLAP_MIX) * saturate;
        }

        /// <summary>
        /// 类别重合度（token 精确匹配）。
        /// <para>
        /// Genre 在库里是 <c>'\u0007'</c> 拼接的 token 串。必须切分后整 token 比较：
        /// 子串匹配会让「巨乳」命中「巨乳好き」这种不同类别。切分口径与
        /// <see cref="SplitValues"/>、<see cref="ReelIsle.Mapper.VideoMapper.TokenPredicate"/>
        /// 完全一致（后者是 SQL 侧的同一口径），两端不会算出不同的类别集合。
        /// </para>
        /// <para>
        /// 分值 = Jaccard 与重叠系数各半：前者奖整体重合，后者避免「类别多的片永远吃亏」。
        /// </para>
        /// </summary>
        private double GenreOverlap(string a, string b, out int shared)
        {
            shared = 0;
            var ga = ToTokenSet(SplitValues(a));
            var gb = ToTokenSet(SplitValues(b));
            if (ga.Count == 0 || gb.Count == 0)
                return 0;

            foreach (string token in gb)
                if (ga.Contains(token)) shared++;
            if (shared <= 0)
                return 0;

            int union = ga.Count + gb.Count - shared;
            double jaccard = union <= 0 ? 0 : (double)shared / union;
            double overlap = (double)shared / Math.Min(ga.Count, gb.Count);
            return GENRE_JACCARD_MIX * jaccard + (1 - GENRE_JACCARD_MIX) * overlap;
        }

        /// <summary>把 token 列表折成大小写不敏感的集合（去空白项）。</summary>
        private HashSet<string> ToTokenSet(List<string> values)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (values == null)
                return set;
            foreach (string value in values) {
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                set.Add(value.Trim());
            }
            return set;
        }

        /// <summary>
        /// 文本相似度（字符二元组 Dice 系数）。
        /// <para>
        /// 用二元组而不是分词：中日文剧情简介没有空格分词，
        /// 二元组对「同一系列/同一题材的相似措辞」更稳，也不依赖任何分词库。
        /// </para>
        /// </summary>
        private double DiceSimilarity(string a, string b)
        {
            string x = NormalizeCompareText(a);
            string y = NormalizeCompareText(b);
            if (x.Length < 2 || y.Length < 2)
                return 0;

            var bx = new HashSet<string>();
            for (int i = 0; i < x.Length - 1; i++) bx.Add(x.Substring(i, 2));
            var by = new HashSet<string>();
            for (int i = 0; i < y.Length - 1; i++) by.Add(y.Substring(i, 2));
            if (bx.Count == 0 || by.Count == 0)
                return 0;

            int inter = 0;
            foreach (string g in bx)
                if (by.Contains(g)) inter++;

            return 2.0 * inter / (bx.Count + by.Count);
        }

        /// <summary>只保留字母/数字/汉字并转小写，用于文本相似度比较。</summary>
        private string NormalizeCompareText(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (char c in raw) {
                if (char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary>
        /// 文件名归一化：去掉扩展名、站点前缀（kcf9.com@ / 2048.cc- 之类）、
        /// 方括号里的标签，再做字符归一。
        /// </summary>
        private string NormalizeNameForCompare(string path)
        {
            string name = FileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            name = System.Text.RegularExpressions.Regex.Replace(name,
                @"^[a-z0-9\-]*\.(com|cc|net|org|xyz|top|vip)[@\-_]?", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            name = System.Text.RegularExpressions.Regex.Replace(name, @"[\[\(（【].*?[\]\)）】]", string.Empty);

            return NormalizeCompareText(name);
        }

        private string FileNameWithoutExtension(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            try {
                return System.IO.Path.GetFileNameWithoutExtension(path);
            } catch {
                return string.Empty;
            }
        }

        /// <summary>
        /// 文件名相似度。
        /// <para>
        /// 番号类（MIKR-028 / MIDV-988 这种「字母+数字」编码）不能直接跑二元组：
        /// 「mikr068」和「mida306」共享 mi / 06 之类碎片，会算出虚高的相似度，
        /// 把毫无关系的厂牌混进推荐。所以编码类先比「字母前缀」，
        /// 前缀不同只给很低的分。
        /// </para>
        /// <para>
        /// <b>前缀相同只给弱信号（≈0.21~0.30），不再是 0.6~1.0。</b>
        /// 厂牌代码前缀相同 ≠ 同一系列：MIDV / MIDE / MIAA / ABW 这些是<b>厂牌</b>代码，
        /// 同前缀只是同一家出的片。改前这条规则给了 0.6+0.4×编号接近度，
        /// 实测 20315 条推荐边里 34.7% 由它驱动，反例：
        /// ABW-018（蜜美杏 / 多P·巨乳）→ ABW-204（八掛うみ / 着衣·脚コキ），Genre 零重叠。
        /// 真正的「同系列」交给 <c>metadata_video.Series</c> 字段说话（打分里的 series 维度）。
        /// </para>
        /// <para>
        /// 带汉字的文件名（短片）继续走二元组 Dice，对中文系列名最稳——
        /// 开头的汉字就是真系列标记（「萌宅卡 …」「棉花糖糖-…」），保留高分。
        /// </para>
        /// </summary>
        /// <param name="prefixSame">是否走了「番号字母前缀相同」那条弱信号路线。</param>
        private double NameSimilarity(string a, string b, out bool prefixSame)
        {
            prefixSame = false;
            string x = NormalizeNameForCompare(a);
            string y = NormalizeNameForCompare(b);
            if (x.Length == 0 || y.Length == 0)
                return 0;

            if (IsCodeLikeName(x) && IsCodeLikeName(y)) {
                string px = CodePrefixOf(x);
                string py = CodePrefixOf(y);
                if (px.Length >= 2 && string.Equals(px, py, StringComparison.OrdinalIgnoreCase)) {
                    prefixSame = true;
                    return CODE_PREFIX_WEAK_SCORE * (0.7 + 0.3 * NumberProximity(x, y));
                }

                // 厂牌前缀不同：只保留很低的相似度，避免靠碎片蒙混过关
                return DiceSimilarity(px, py) * 0.35;
            }

            // 中文短片：开头几个字就是系列标记（「萌宅卡 …」「棉花糖糖-…」）。
            // 标题剩下的部分每部都不同，整串跑 Dice 会被稀释到 0.1 上下，
            // 同系列反而过不了下限。所以系列标记相同就给高分，剩下的再按 Dice 细分。
            string sx = CjkSeriesKey(x);
            string sy = CjkSeriesKey(y);
            if (sx.Length >= 2 && string.Equals(sx, sy, StringComparison.Ordinal))
                return 0.7 + 0.3 * DiceSimilarity(x, y);

            return DiceSimilarity(x, y);
        }

        /// <summary>取文件名开头的连续汉字（最多 3 个）作为系列标记，不足 2 个返回空串。</summary>
        private string CjkSeriesKey(string normalized)
        {
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            int end = 0;
            while (end < normalized.Length && end < 3) {
                char c = normalized[end];
                if (c < 0x4E00 || c > 0x9FFF)
                    break;
                end++;
            }
            return end >= 2 ? normalized.Substring(0, end) : string.Empty;
        }

        /// <summary>像番号编码：没有汉字、含数字、长度不太长。</summary>
        private bool IsCodeLikeName(string normalized)
        {
            if (string.IsNullOrEmpty(normalized) || normalized.Length > 16)
                return false;

            bool hasDigit = false;
            foreach (char c in normalized) {
                if (c >= 0x4E00 && c <= 0x9FFF)
                    return false;
                if (c >= '0' && c <= '9')
                    hasDigit = true;
            }
            return hasDigit;
        }

        /// <summary>编码类名字的字母前缀（第一个数字之前的部分）。</summary>
        private string CodePrefixOf(string normalized)
        {
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            var sb = new System.Text.StringBuilder();
            foreach (char c in normalized) {
                if (c >= '0' && c <= '9')
                    break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>两个编码里第一段数字的接近程度（0~1）。</summary>
        private double NumberProximity(string x, string y)
        {
            long nx = FirstNumberIn(x);
            long ny = FirstNumberIn(y);
            if (nx < 0 || ny < 0)
                return 0.5;

            long max = Math.Max(Math.Abs(nx), Math.Abs(ny));
            if (max == 0)
                return 1;

            double diff = Math.Abs(nx - ny);
            double ratio = diff / (double)max;
            return ratio >= 1 ? 0 : 1 - ratio;
        }

        /// <summary>取第一段连续数字，没有返回 -1。</summary>
        private long FirstNumberIn(string normalized)
        {
            if (string.IsNullOrEmpty(normalized))
                return -1;

            int start = -1;
            for (int i = 0; i < normalized.Length; i++) {
                if (normalized[i] >= '0' && normalized[i] <= '9') {
                    start = i;
                    break;
                }
            }
            if (start < 0)
                return -1;

            int end = start;
            while (end < normalized.Length && normalized[end] >= '0' && normalized[end] <= '9')
                end++;

            long value;
            return long.TryParse(normalized.Substring(start, end - start), out value) ? value : -1;
        }

        /// <summary>取文件所在目录的最后一级名字（短片系列常以文件夹组织）。</summary>
        private string LastFolderNameOf(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;
            try {
                string dir = System.IO.Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir))
                    return string.Empty;
                string name = System.IO.Path.GetFileName(dir);
                return name ?? string.Empty;
            } catch {
                return string.Empty;
            }
        }

        /// <summary>
        /// 为「文件名相似」构造 LIKE 种子：番号前缀、文件名开头的连续汉字、
        /// 归一化后的前 6 个字符。最多 3 个，避免查询过多。
        /// </summary>
        private List<string> BuildSimilarSeeds(Video v)
        {
            var seeds = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string vid = ReelIsle.Identity.Identify.NormalizeVID(v.VID);
            if (!string.IsNullOrEmpty(vid)) {
                int cut = vid.IndexOf('-');
                string prefix = cut > 0 ? vid.Substring(0, cut) : vid;
                if (prefix.Length >= 2 && used.Add(prefix))
                    seeds.Add(prefix);
            }

            string name = FileNameWithoutExtension(v.Path);
            if (!string.IsNullOrEmpty(name)) {
                name = System.Text.RegularExpressions.Regex.Replace(name,
                    @"^[a-z0-9\-]*\.(com|cc|net|org|xyz|top|vip)[@\-_]?", string.Empty,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                // 开头的连续汉字：短片系列名通常在最前面（「棉花糖糖-…」）。
                // 只取前 3 个字当种子——整段名字太长，兄弟文件名不会逐字相同；
                // 而系列标记基本就是开头那几个字（「萌宅卡」「棉花糖糖」）。
                var cjk = new System.Text.StringBuilder();
                foreach (char c in name) {
                    if (c >= 0x4E00 && c <= 0x9FFF) cjk.Append(c);
                    else if (cjk.Length > 0) break;
                }
                if (cjk.Length >= 2) {
                    string series = cjk.Length > 3 ? cjk.ToString().Substring(0, 3) : cjk.ToString();
                    if (used.Add(series))
                        seeds.Add(series);
                }

                string cleaned = NormalizeCompareText(name);
                if (cleaned.Length >= 6) {
                    string head = cleaned.Substring(0, 6);
                    if (used.Add(head))
                        seeds.Add(head);
                }
            }

            return seeds;
        }

        /// <summary>SQL 字符串字面量（单引号转义）。</summary>
        private string SqlStringLiteral(string raw)
        {
            return "'" + (raw ?? string.Empty).Replace("'", "''") + "'";
        }

        /// <summary>LIKE 值里不能带通配符和引号，否则会变成宽匹配或语法错误。</summary>
        private string EscapeLikeValue(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;
            return raw.Replace("'", "''").Replace("%", string.Empty).Replace("_", string.Empty);
        }

        /// <summary>把候选批量并入推荐池（自动跳过自身与重复项）。</summary>
        private void AddSimilarPool(Dictionary<long, Video> pool, HashSet<long> seen, List<Video> candidates)
        {
            if (candidates == null)
                return;
            foreach (var v in candidates) {
                if (v == null || seen.Contains(v.DataID))
                    continue;
                if (!pool.ContainsKey(v.DataID))
                    pool[v.DataID] = v;
            }
        }

        /// <summary>数一数某条件命中的记录数（用于判断「同目录」是不是系列目录）。</summary>
        private int CountSimilarCandidates(ReelIsle.Mapper.VideoMapper mapper, string extraWhere)
        {
            try {
                var rows = mapper.Select(
                    "select count(*) as c from metadata_video join metadata on metadata.DataID=metadata_video.DataID" +
                    " where metadata.DataType=0" + (extraWhere ?? string.Empty));

                if (rows == null || rows.Count == 0)
                    return 0;

                object value;
                rows[0].TryGetValue("c", out value);
                return value == null ? 0 : Convert.ToInt32(value);
            } catch (Exception ex) {
                App.Logger?.Warn($"相似推荐统计失败: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// 按附加条件取候选（返回完整 Video 实体，供打分用）。
        /// </summary>
        private List<Video> SelectSimilarCandidates(ReelIsle.Mapper.VideoMapper mapper,
            string extraWhere, string orderBy, int limit)
        {
            var list = new List<Video>();
            if (limit <= 0)
                return list;

            try {
                string sql =
                    "select " + string.Join(",", VideoMapper.SelectFields) +
                    " from metadata_video join metadata on metadata.DataID=metadata_video.DataID" +
                    " where metadata.DataType=0" + (extraWhere ?? string.Empty) +
                    " order by " + orderBy + " limit " + limit;

                var rows = mapper.Select(sql);
                if (rows == null || rows.Count == 0)
                    return list;

                var entities = mapper.ToEntity<Video>(rows, typeof(Video).GetProperties(), false);
                if (entities != null) {
                    // 走的是裸 SQL，ActorInfos 不会被填充，ActorNames 因此是空的。
                    // 而演员重合度是打分里权重最高的维度，这里必须补一次关联查询，
                    // 否则所有候选的演员分都是 0，推荐会退化成文件名/随机排序。
                    LoadSimilarActorNames(mapper, entities);
                    list.AddRange(entities);
                }
            } catch (Exception ex) {
                App.Logger?.Warn($"相似推荐候选查询失败: {ex.Message}");
            }
            return list;
        }

        /// <summary>
        /// 批量补齐候选的演员名（一次 IN 查询，避免逐条 N+1）。
        /// </summary>
        private void LoadSimilarActorNames(ReelIsle.Mapper.VideoMapper mapper, List<Video> videos)
        {
            if (videos == null || videos.Count == 0)
                return;

            try {
                string ids = string.Join(",", videos.Select(v => v.DataID.ToString()));
                string sql = "select metadata_to_actor.DataID as DataID, actor_info.ActorName as ActorName " +
                    "from metadata_to_actor join actor_info on actor_info.ActorID=metadata_to_actor.ActorID " +
                    "where metadata_to_actor.DataID in (" + ids + ")";

                var rows = mapper.Select(sql);
                if (rows == null || rows.Count == 0)
                    return;

                var map = new Dictionary<long, List<string>>();
                foreach (var row in rows) {
                    object idObj, nameObj;
                    row.TryGetValue("DataID", out idObj);
                    row.TryGetValue("ActorName", out nameObj);
                    if (idObj == null || nameObj == null)
                        continue;

                    long id = Convert.ToInt64(idObj);
                    List<string> names;
                    if (!map.TryGetValue(id, out names)) {
                        names = new List<string>();
                        map[id] = names;
                    }
                    names.Add(Convert.ToString(nameObj));
                }

                foreach (var v in videos) {
                    List<string> names;
                    if (map.TryGetValue(v.DataID, out names) && names.Count > 0)
                        v.ActorNames = string.Join(ReelIsle.Common.ConstValues.SeparatorString, names);
                }
            } catch (Exception ex) {
                App.Logger?.Warn($"相似推荐加载演员失败: {ex.Message}");
            }
        }

        /// <summary>
        /// GET /api/filters?dbId=
        /// <para>
        /// 返回可用于筛选的维度与取值，供前端渲染筛选面板。
        /// 只返回「实际有内容」的项，避免面板里一堆空选项。
        /// </para>
        /// <para>
        /// <b>必须按 dbId 过滤</b>：不带库过滤时手机筛选面板会混进其它库的类别/演员，
        /// 点进去是另一部片子，与列表口径对不上（与 /api/videos?dbId= 保持一致）。
        /// </para>
        /// </summary>
        private void HandleFilters(HttpRequest request, HttpResponse response)
        {
            try {
                var mapper = MapperManager.videoMapper;
                var data = new Dictionary<string, object>();

                long dbId = ParseLong(GetQuery(request, "dbId"), 0);
                // 未指定库时保持原有行为（全库统计），由前端决定是否传 dbId
                string dbWhere = dbId > 0 ? $" and metadata.DBId={dbId}" : string.Empty;
                // metadata_video / metadata_to_actor 都不带 DBId，只能 join metadata 取
                string joinMetadata = " join metadata on metadata.DataID=";

                // 我的文件夹（磁盘目录）：用户真正的分类方式，放在题材之前。
                // 与 genres 的差别是**不截断到 30/40**：这个组的价值就在于「能看全」，
                // 被截掉的那几个恰恰可能是他要找的。上限 200 只作性能护栏
                // （实测全库 52 个非空文件夹、单库最多 40 个，200 远超实际）。
                data["folders"] = TopValues(mapper,
                    "select " + FolderSqlExpr("metadata.Path") + " as Folder from metadata" +
                    $" where metadata.DataType=0 and metadata.Path is not null and metadata.Path != ''{dbWhere}",
                    200);

                // 桌面自定义标签（metadata_to_label）：按库、只统计关联到 videos(DataType=0) 的标签；
                // 全量返回不截断（标签数远小于 TopValues 的常规上限，不设 30/40 截断）。
                data["labels"] = LabelFilterValues(mapper, dbId);

                // 分类：Genre 是无分隔符拼接文本，只能整体统计
                data["genres"] = TopValues(mapper,
                    "select metadata.Genre from metadata" +
                    $" where metadata.DataType=0 and metadata.Genre != ''{dbWhere}", 40);

                // 发行商
                data["studios"] = TopValues(mapper,
                    "select metadata_video.Studio from metadata_video" + joinMetadata + "metadata_video.DataID" +
                    $" where metadata_video.Studio != ''{dbWhere}", 40);

                // 系列
                data["series"] = TopValues(mapper,
                    "select metadata_video.Series from metadata_video" + joinMetadata + "metadata_video.DataID" +
                    $" where metadata_video.Series != ''{dbWhere}", 40);

                // 导演
                data["directors"] = TopValues(mapper,
                    "select metadata_video.Director from metadata_video" + joinMetadata + "metadata_video.DataID" +
                    $" where metadata_video.Director != ''{dbWhere}", 40);

                // 演员：只保留真的关联到影片的（没关联的选不出任何片子）
                data["actors"] = TopValues(mapper,
                    "select actor_info.ActorName from actor_info" +
                    " join metadata_to_actor on metadata_to_actor.ActorID=actor_info.ActorID" +
                    joinMetadata + "metadata_to_actor.DataID" +
                    $" where metadata.DataType=0 and actor_info.ActorName != ''{dbWhere}", 60);

                WriteJson(response, data);
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/filters 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 统计某个字段的高频取值（用于筛选面板）。
        /// </summary>
        private List<object> TopValues(ReelIsle.Mapper.VideoMapper mapper, string sql, int limit)
        {
            var list = new List<object>();
            try {
                var rows = mapper.Select(sql);
                if (rows == null)
                    return list;

                var counter = new Dictionary<string, int>();
                foreach (var row in rows) {
                    foreach (var pair in row) {
                        string val = pair.Value?.ToString();
                        if (string.IsNullOrWhiteSpace(val))
                            continue;
                        // Genre 等字段是拼接文本，按已知分隔符切分
                        foreach (string part in SplitMulti(val)) {
                            if (string.IsNullOrWhiteSpace(part))
                                continue;
                            if (!counter.ContainsKey(part))
                                counter[part] = 0;
                            counter[part]++;
                        }
                    }
                }

                foreach (var pair in counter.OrderByDescending(p => p.Value).Take(limit)) {
                    list.Add(new { Name = pair.Key, Count = pair.Value });
                }
            } catch (Exception ex) {
                App.Logger?.Error($"TopValues 失败: {ex.Message}");
            }
            return list;
        }

        /// <summary>
        /// 自定义标签筛选值：按库统计、只算实际关联到 videos（DataType=0）的标签；
        /// 全量返回（不截断），计数按影片去重，别名与 Video.Label 的 trim 口径一致。
        /// </summary>
        private List<object> LabelFilterValues(ReelIsle.Mapper.VideoMapper mapper, long dbId)
        {
            var list = new List<object>();
            try {
                string dbWhere = dbId > 0 ? $" and metadata.DBId={dbId}" : string.Empty;
                string sql =
                    "select trim(mtl.LabelName) as LabelName, count(distinct mtl.DataID) as C " +
                    "from metadata_to_label mtl " +
                    "join metadata on metadata.DataID=mtl.DataID " +
                    "where metadata.DataType=0 and mtl.LabelName is not null and trim(mtl.LabelName) != ''" +
                    dbWhere + " group by trim(mtl.LabelName) order by C desc, LabelName asc";
                var rows = mapper.Select(sql);
                if (rows == null)
                    return list;

                foreach (var row in rows) {
                    object nameVal, countVal;
                    row.TryGetValue("LabelName", out nameVal);
                    row.TryGetValue("C", out countVal);
                    string name = nameVal == null ? null : Convert.ToString(nameVal);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    list.Add(new { Name = name, Count = countVal == null ? 0 : Convert.ToInt32(countVal) });
                }
            } catch (Exception ex) {
                App.Logger?.Error($"自定义标签筛选统计失败: {ex.Message}");
            }
            return list;
        }

        /// <summary>
        /// 切分拼接型字段（Genre 用固定分隔符拼接，无空格）。
        /// </summary>
        private IEnumerable<string> SplitMulti(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                yield break;

            string sep = ReelIsle.Common.ConstValues.Separator.ToString();
            if (!string.IsNullOrEmpty(sep) && raw.Contains(sep)) {
                foreach (string s in raw.Split(new[] { sep }, StringSplitOptions.RemoveEmptyEntries))
                    yield return s.Trim();
                yield break;
            }

            yield return raw.Trim();
        }

        #endregion

        /// <summary>
        /// 托管移动端 Web 页面。
        /// <para>
        /// 查找顺序：
        /// 1. 程序目录下的 Web 文件夹（可现场改，方便调试）
        /// 2. 程序集内嵌资源（打包后无需额外文件）
        /// </para>
        /// <para>
        /// 安全约束：只允许读取 Web 目录内的文件，
        /// 并拒绝包含 .. 的路径，避免目录穿越。
        /// </para>
        /// </summary>
        private bool TryServeWebPage(HttpResponse response, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return false;

            // 拒绝目录穿越
            if (relativePath.Contains("..") || relativePath.Contains("\\.."))
                return false;

            // 只允许这些扩展名，避免把任意文件当静态资源吐出
            string ext = Path.GetExtension(relativePath).ToLowerInvariant();
            if (ext != ".html" && ext != ".css" && ext != ".js" &&
                ext != ".png" && ext != ".svg" && ext != ".ico" && ext != ".webmanifest")
                return false;

            string contentType = GetContentType(relativePath);
            if (ext == ".html") contentType = "text/html; charset=utf-8";
            else if (ext == ".css") contentType = "text/css; charset=utf-8";
            else if (ext == ".js") contentType = "application/javascript; charset=utf-8";
            else if (ext == ".webmanifest") contentType = "application/manifest+json; charset=utf-8";

            // 缓存策略：
            // - HTML 每次都要回源（no-store），否则改版后手机看不到更新
            // - 其它静态资源允许短期缓存，减少重复传输
            string cacheControl = ext == ".html"
                ? "no-store, must-revalidate"
                : "public, max-age=300, must-revalidate";

            // 1) 程序目录下的 Web 文件夹
            try {
                string webRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web");
                string full = Path.GetFullPath(Path.Combine(webRoot, relativePath));

                // 二次确认：解析后的路径必须仍在 webRoot 内
                if (full.StartsWith(Path.GetFullPath(webRoot), StringComparison.OrdinalIgnoreCase)
                    && File.Exists(full)) {
                    byte[] bytes = File.ReadAllBytes(full);
                    response.WriteBinary(200, contentType, bytes, cacheControl);
                    return true;
                }
            } catch {
                // 落到内嵌资源
            }

            // 2) 内嵌资源
            try {
                var asm = typeof(LanServer).Assembly;
                string resourceName = "ReelIsle.Resources.Web." + relativePath.Replace('/', '.');
                using (var stream = asm.GetManifestResourceStream(resourceName)) {
                    if (stream != null) {
                        var buffer = new byte[stream.Length];
                        stream.Read(buffer, 0, buffer.Length);
                        response.WriteBinary(200, contentType, buffer, cacheControl);
                        return true;
                    }
                }
            } catch {
                // 无内嵌资源
            }

            return false;
        }

        #region "接口实现"

        private List<LibraryDto> HandleLibraries()
        {
            var list = new List<LibraryDto>();
            try {
                var dbs = MapperManager.appDatabaseMapper?.SelectList();
                if (dbs == null)
                    return list;

                // 各库实际影片数：以前这里硬编码 Count = 0，移动端库列表永远显示 0 部，
                // 用户没法判断哪个库是空的/是不是还没扫完。
                var counts = new Dictionary<long, long>();
                try {
                    var mapper = MapperManager.videoMapper;
                    var rows = mapper?.Select(
                        "select DBId, count(*) as C from metadata where DataType=0 group by DBId");
                    if (rows != null) {
                        foreach (var row in rows) {
                            object dbIdVal, countVal;
                            row.TryGetValue("DBId", out dbIdVal);
                            row.TryGetValue("C", out countVal);
                            if (dbIdVal == null || countVal == null)
                                continue;
                            counts[Convert.ToInt64(dbIdVal)] = Convert.ToInt64(countVal);
                        }
                    }
                } catch (Exception ex) {
                    // 统计失败只让数字退化，不影响库列表本身可用
                    App.Logger?.Warn($"LAN /api/libraries 统计影片数失败: {ex.Message}");
                }

                foreach (var db in dbs) {
                    long count;
                    counts.TryGetValue(db.DBId, out count);
                    list.Add(new LibraryDto {
                        DBId = db.DBId,
                        Name = db.Name,
                        Count = count,
                        ImageUrl = $"/image/library/{db.DBId}"
                    });
                }
            } catch {
                // 库表读取失败时返回空列表，不影响其余接口
            }
            return list;
        }

        /// <summary>
        /// GET /api/videos?page=1&amp;pageSize=20&amp;dbId=&amp;keyword=&amp;sort=
        /// </summary>
        private void HandleVideoList(HttpRequest request, HttpResponse response)
        {
            try {
                HandleVideoListCore(request, response);
            } catch (Exception ex) {
                // 兜住整个处理器，避免异常冒到 Route 之外导致「空响应」
                App.Logger?.Error($"LAN /api/videos 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        private void HandleVideoListCore(HttpRequest request, HttpResponse response)
        {
            int page = ParseInt(GetQuery(request, "page"), 1);
            int pageSize = ParseInt(GetQuery(request, "pageSize"), 20);
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 20;
            if (pageSize > 200) pageSize = 200;

            // page 上限：page*pageSize 只用于算 offset，再大也没有对应的行。
            // 以前 page=143165577&pageSize=30 会让 (page-1)*pageSize 在 int32 里溢出成负数，
            // SQLite 把负 OFFSET 当 0 → 返回第 1 页内容却报 "Page":143165577。
            if (page > MaxPageIndex) {
                WriteJson(response, new PagedResult<VideoSummaryDto> {
                    Page = page,
                    PageSize = pageSize,
                    TotalCount = 0,
                    TotalPages = 0,
                    Items = new List<VideoSummaryDto>()
                });
                return;
            }

            long dbId = ParseLong(GetQuery(request, "dbId"), 0);
            string keyword = GetQuery(request, "keyword");
            string sort = GetQuery(request, "sort");
            string view = GetQuery(request, "view");

            // 筛选参数：字段名直接作为 query key，多值用逗号分隔
            var filters = new Dictionary<string, string[]>();
            foreach (string field in new[] { "folders", "genres", "studios", "series", "directors", "actors" }) {
                string raw = GetQuery(request, field);
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var vals = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToArray();
                if (vals.Length > 0)
                    filters[field] = vals;
            }
            // 自定义标签是自由文本（可含逗号/单引号）：前端每个选中值发一个 labels 参数，
            // 并用 labelsExact=1 标记不做逗号切分；直接调用 API 仍兼容逗号分隔。
            string[] labelVals = GetLabelFilterValues(request);
            if (labelVals.Length > 0)
                filters["labels"] = labelVals;

            List<Video> videos;
            long total;
            try {
                videos = QueryVideos(dbId, keyword, sort, page, pageSize, filters, view, out total);
            } catch (Exception ex) {
                WriteError(response, 500, ex.Message);
                return;
            }

            var items = new List<VideoSummaryDto>(videos.Count);
            foreach (var v in videos)
                items.Add(ToSummary(v));

            var result = new PagedResult<VideoSummaryDto> {
                Page = page,
                PageSize = pageSize,
                TotalCount = total,
                TotalPages = pageSize > 0 ? (int)Math.Ceiling(total / (double)pageSize) : 0,
                Items = items
            };
            WriteJson(response, result);
        }

        /// <summary>
        /// GET /api/video/{dataId}
        /// </summary>
        private void HandleVideoDetail(HttpRequest request, HttpResponse response, string path)
        {
            try {
                HandleVideoDetailCore(response, path);
            } catch (Exception ex) {
                App.Logger?.Error($"LAN /api/video 失败: {ex}");
                try { WriteError(response, 500, ex.Message); } catch { }
            }
        }

        private void HandleVideoDetailCore(HttpResponse response, string path)
        {
            long dataId = ParseLong(path.Substring("/api/video/".Length), 0);
            if (dataId <= 0) {
                WriteError(response, 400, "invalid dataId");
                return;
            }

            Video video;
            try {
                video = MapperManager.videoMapper.SelectVideoByID(dataId);
            } catch (Exception ex) {
                WriteError(response, 500, ex.Message);
                return;
            }

            if (video == null) {
                WriteError(response, 404, "video not found");
                return;
            }

            VideoDetailDto detail = ToDetail(video);
            // 播放档位只是附加信息：探测失败或 ffprobe 缺失时 Playback=null，原画 StreamUrl 不受影响。
            // DTO 文件不在本轮写域：先用原 DTO 序列化为 JObject，再把 Playback 替换为带
            // Codec/Tier/FallbackKey 的匿名 DTO（H264 原字段/Key/Label/尺寸/码率保持完全不变）。
            JToken playbackJson = null;
            try {
                if (!string.IsNullOrEmpty(video.Path) && File.Exists(video.Path)) {
                    HlsProbeResult probe = GetHlsProbe(dataId, video.Path);
                    playbackJson = BuildHlsPlaybackDto(dataId, probe);
                }
            } catch (Exception ex) {
                playbackJson = null;
                App.Logger?.Warn($"LAN 播放档位探测失败 DataID={dataId}: {ex.Message}");
            }
            // faststart 缓存 ready 且 manifest 与源匹配：详情给独立路由，同一播放 URL 不在字节流中切换容器；
            // 未 ready 仍给原 /stream（首次只登记候选，后台等原始流空闲后低优先级生成）。
            try {
                if (!string.IsNullOrEmpty(video.Path) && File.Exists(video.Path)) {
                    string fastRoute;
                    if (TryGetFaststartRoute(dataId, video.Path, out fastRoute))
                        detail.StreamUrl = fastRoute;
                    else
                        RegisterFaststartCandidate(dataId, video.Path);
                }
            } catch { }
            JObject detailJson = JObject.FromObject(detail);
            detailJson["Playback"] = playbackJson != null ? playbackJson : JValue.CreateNull();
            WriteJson(response, detailJson);
        }

        /// <summary>
        /// GET /image/{small|big|preview}/{dataId}   或   /image/actor/{actorId}
        /// </summary>
        #region "缺封面时自动抽帧"

        /// <summary>抽帧结果缓存目录（程序目录下，随程序走）</summary>
        private static readonly string CoverCacheDir =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "cover");

        /// <summary>
        /// 详情页截图目录：<c>Cache/preview/{DataID}/1.jpg</c> …
        /// <para>
        /// 截图任务（桌面端 FFmpeg 配置）产出的图放这里，
        /// 详情页优先读本地，比拉外网 URL 快且不受网络影响。
        /// </para>
        /// </summary>
        private static readonly string PreviewCacheDir =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Cache", "preview");

        /// <summary>
        /// 记录正在抽帧的任务，避免同一视频被并发重复抽帧。
        /// </summary>
        private static readonly ConcurrentDictionary<string, object> ExtractingLocks =
            new ConcurrentDictionary<string, object>();

        /// <summary>
        /// 从视频前半段随机抽一帧作为封面。
        /// <para>
        /// 适用场景：短片（文件名不含识别码）通常没有配套封面图，
        /// 直接返回 404 会让界面出现大片空白。
        /// </para>
        /// <para>
        /// 抽帧位置规则（与桌面端 FFmpeg 配置一致）：
        /// - 跳过开头 <see cref="CoverSkipStartSeconds"/> 秒：避开片头广告/水印
        /// - 只在前 50% 时长内取：后半段常是片尾/无关画面
        /// - 在该区间内随机取点：同一视频多次打开不会永远同一帧
        /// </para>
        /// <para>
        /// 结果落盘缓存，同一视频只抽一次，后续直接读缓存。
        /// </para>
        /// </summary>
        private string TryExtractCoverFrame(string key, string kind)
        {
            // 只对 small / big 兜底；preview 语义就是截图目录，不重复抽
            if (kind != "small" && kind != "big")
                return null;

            long dataId = ParseLong(key, 0);
            if (dataId <= 0)
                return null;

            string cached = Path.Combine(CoverCacheDir, dataId + ".jpg");
            if (File.Exists(cached))
                return cached;

            var video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            if (video == null || string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path))
                return null;

            // 同一条视频只允许一个线程抽帧，其余等它出结果
            var gate = ExtractingLocks.GetOrAdd(key, _ => new object());
            lock (gate) {
                if (File.Exists(cached))
                    return cached;

                try {
                    if (!Directory.Exists(CoverCacheDir))
                        Directory.CreateDirectory(CoverCacheDir);

                    string ffmpeg = ResolveFFmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg))
                        return null;

                    double duration = GetVideoDurationSeconds(ffmpeg, video.Path);
                    double seek = PickSeekTime(duration);

                    string args =
                        "-ss " + seek.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                        " -i \"" + video.Path + "\"" +
                        " -frames:v 1 -q:v 4 -vf scale=480:-2 -y \"" + cached + "\"";

                    // 抽帧超时 15s；并行读流 + 真超时（见 RunProcessWithTimeout）
                    string ffStdout, ffStderr;
                    if (!RunProcessWithTimeout(ffmpeg, args, 15000, out ffStdout, out ffStderr))
                        return null;

                    if (File.Exists(cached) && new FileInfo(cached).Length > 0) {
                        App.Logger?.Info($"已为 DataID={dataId} 抽帧生成封面（{seek:0.0}s）");
                        return cached;
                    }
                } catch (Exception ex) {
                    App.Logger?.Error($"抽帧失败 DataID={dataId}: {ex.Message}");
                } finally {
                    ExtractingLocks.TryRemove(key, out _);
                }
            }

            return null;
        }

        /// <summary>
        /// 取第 <paramref name="index"/> 张远程截图（1 起），下载后缓存到本地。
        /// <para>
        /// 缓存路径与视频抽帧共用 <c>Cache/preview/{dataId}/{index}.jpg</c>，
        /// 所以「下载来的截图」和「抽帧的截图」对前端是同一套 URL，逻辑更简单。
        /// 已缓存则直接返回，不重复下载。
        /// </para>
        /// <para>
        /// 下载带 Referer 和 UA：部分图站有防盗链，裸请求会被 403。
        /// 超时设 12 秒，避免慢站点把整个详情页拖死。
        /// </para>
        /// </summary>
        private string TryGetRemoteShot(long dataId, int index)
        {
            if (dataId <= 0 || index < 1 || index > MaxPreviewCount)
                return null;

            string dir = Path.Combine(PreviewCacheDir, dataId.ToString());
            string cached = Path.Combine(dir, index + ".jpg");
            if (File.Exists(cached) && new FileInfo(cached).Length > 0)
                return cached;

            var video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            if (video == null)
                return null;

            List<string> remote;
            try {
                remote = ExtractExtraImageUrls(video.ImageUrls);
            } catch {
                return null;
            }
            if (index > remote.Count)
                return null;

            string url = remote[index - 1];

            // 同一张图只允许一个线程下载，其余等结果
            string gateKey = "shot:" + dataId + ":" + index;
            var gate = ExtractingLocks.GetOrAdd(gateKey, _ => new object());
            lock (gate) {
                if (File.Exists(cached) && new FileInfo(cached).Length > 0)
                    return cached;

                try {
                    if (!Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    using (var wc = new WebClient()) {
                        // 防盗链：带上常见浏览器 UA 与来源页
                        wc.Headers.Add("User-Agent",
                            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                            "(KHTML, like Gecko) Chrome/120.0 Safari/537.36");
                        try {
                            var uri = new Uri(url);
                            wc.Headers.Add("Referer", uri.GetLeftPart(UriPartial.Authority) + "/");
                        } catch {
                            // URL 非法则不加 Referer
                        }

                        // 先下到临时文件再改名，避免半截文件被当成有效缓存
                        string tmp = cached + ".tmp";
                        wc.DownloadFile(url, tmp);

                        if (File.Exists(tmp) && new FileInfo(tmp).Length > 0) {
                            if (File.Exists(cached))
                                File.Delete(cached);
                            File.Move(tmp, cached);
                            return cached;
                        }
                        if (File.Exists(tmp))
                            File.Delete(tmp);
                    }
                } catch (Exception ex) {
                    App.Logger?.Error($"截图下载失败 DataID={dataId} #{index}: {ex.Message}");
                }
            }

            return null;
        }

        /// <summary>
        /// 从视频抽第 <paramref name="index"/> 张详情截图（1 起）。
        /// <para>
        /// 与封面抽帧的区别：封面只取一帧，这里要一组不同时间点的帧
        /// 来展示「内容多个截图」。时间点均匀分布在正片区间内，
        /// 跳过片头广告，避免多张都是同一画面。
        /// </para>
        /// <para>
        /// 结果按 <c>Cache/preview/{dataId}/{index}.jpg</c> 缓存，同一张只抽一次。
        /// </para>
        /// </summary>
        private string TryExtractPreviewFrame(long dataId, int index)
        {
            if (dataId <= 0 || index < 1 || index > MaxPreviewCount)
                return null;

            string dir = Path.Combine(PreviewCacheDir, dataId.ToString());
            string cached = Path.Combine(dir, index + ".jpg");
            if (File.Exists(cached))
                return cached;

            var video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            if (video == null || string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path))
                return null;

            // 同一视频的抽帧串行化，避免并发重复调用 ffmpeg
            string gateKey = "preview:" + dataId;
            var gate = ExtractingLocks.GetOrAdd(gateKey, _ => new object());
            lock (gate) {
                if (File.Exists(cached))
                    return cached;

                try {
                    if (!Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    string ffmpeg = ResolveFFmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg))
                        return null;

                    double duration = GetVideoDurationSeconds(ffmpeg, video.Path);
                    double seek = PickPreviewTime(duration, index);

                    string args =
                        "-ss " + seek.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                        " -i \"" + video.Path + "\"" +
                        " -frames:v 1 -q:v 4 -vf scale=640:-2 -y \"" + cached + "\"";

                    // 多图抽帧超时 20s；并行读流 + 真超时（见 RunProcessWithTimeout）
                    string ffStdout, ffStderr;
                    if (!RunProcessWithTimeout(ffmpeg, args, 20000, out ffStdout, out ffStderr))
                        return null;

                    if (File.Exists(cached) && new FileInfo(cached).Length > 0)
                        return cached;
                } catch (Exception ex) {
                    App.Logger?.Error($"详情截图抽帧失败 DataID={dataId} #{index}: {ex.Message}");
                }
            }

            return null;
        }

        /// <summary>
        /// 为第 <paramref name="index"/> 张截图选时间点。
        /// <para>
        /// 把「跳过片头后 ~ 90% 时长」等分成若干段，每段取中点，
        /// 这样多张截图分布均匀、互不重复，且不会抽到片尾黑屏。
        /// </para>
        /// </summary>
        private static double PickPreviewTime(double duration, int index)
        {
            if (duration <= 0)
                return CoverSkipStartSeconds + index * 60;

            double start = Math.Min(CoverSkipStartSeconds, duration * 0.12);
            double end = duration * 0.9;
            if (end <= start + 1)
                return Math.Max(0.5, duration * 0.5);

            // 按 4 段循环（前 4 张覆盖全片，之后重复但时间点略偏移）
            int slots = 4;
            int slot = (index - 1) % slots;
            double seg = (end - start) / slots;
            return start + seg * (slot + 0.5);
        }

        /// <summary>
        /// 跳过片头广告的秒数。
        /// <para>
        /// 实测这批素材的开场广告多在 10-20 秒，
        /// 取 30 秒可稳定避开，同时不会吃掉太多正片内容。
        /// </para>
        /// </summary>
        private const double CoverSkipStartSeconds = 30;

        /// <summary>
        /// 在前半段内随机选一个抽帧时间点。
        /// </summary>
        private static double PickSeekTime(double duration)
        {
            // 拿不到时长：退到「跳过片头后 1 分钟」这个常见位置
            if (duration <= 0)
                return CoverSkipStartSeconds + 30;

            double start = Math.Min(CoverSkipStartSeconds, duration * 0.15);
            double end = duration * 0.5;

            // 视频太短（不足 40 秒），直接取中点，避免 start > end
            if (end <= start + 1)
                return Math.Max(0.5, duration * 0.4);

            var rnd = new Random(unchecked((int)(DateTime.Now.Ticks & 0x7FFFFFFF)));
            return start + rnd.NextDouble() * (end - start);
        }

        /// <summary>
        /// 用 ffprobe 或 ffmpeg 读视频时长（秒）。失败返回 0。
        /// </summary>
        private double GetVideoDurationSeconds(string ffmpeg, string videoPath)
        {
            try {
                string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty, "ffprobe.exe");
                string exe = File.Exists(ffprobe) ? ffprobe : ffmpeg;
                string args = File.Exists(ffprobe)
                    ? "-v error -show_entries format=duration -of default=nw=1:nk=1 \"" + videoPath + "\""
                    : "-i \"" + videoPath + "\"";

                // 读时长超时 10s；并行读流 + 真超时（见 RunProcessWithTimeout）
                string stdout;
                string stderr;
                if (!RunProcessWithTimeout(exe, args, 10000, out stdout, out stderr))
                    return 0;

                // ffprobe 直接给数字
                double d;
                if (double.TryParse(stdout.Trim(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out d) && d > 0)
                    return d;

                // ffmpeg -i 走 stderr，形如 "Duration: 00:12:34.56"
                var m = System.Text.RegularExpressions.Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):(\d+)\.(\d+)");
                if (m.Success) {
                    int hh = int.Parse(m.Groups[1].Value);
                    int mm = int.Parse(m.Groups[2].Value);
                    int ss = int.Parse(m.Groups[3].Value);
                    double frac = double.Parse("0." + m.Groups[4].Value,
                        System.Globalization.CultureInfo.InvariantCulture);
                    return hh * 3600 + mm * 60 + ss + frac;
                }
            } catch {
                // 读不到时长按未知处理
            }
            return 0;
        }

        /// <summary>
        /// 找 ffmpeg：先用配置里的路径，再退回 PATH。
        /// </summary>
        private static string ResolveFFmpegPath()
        {
            try {
                string configured = ConfigManager.FFmpegConfig?.Path;
                if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
                    return configured;
            } catch {
                // 配置读取失败退回 PATH
            }

            string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathVar.Split(Path.PathSeparator)) {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try {
                    string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    if (File.Exists(candidate))
                        return candidate;
                } catch {
                    // 非法路径段忽略
                }
            }
            return null;
        }

        /// <summary>
        /// 跑一个 ffmpeg/ffprobe 子进程，带超时，并安全地取回两条输出流。
        /// <para>
        /// 为什么必须统一成一个方法：以前三处都是 <c>ReadToEnd()</c> 写在
        /// <c>WaitForExit(timeout)</c> 之前，等于「等子进程自己退出」，后面的超时判断
        /// 永远不成立（超时是死代码）；而 stdout/stderr 都 Redirect 却串行读，
        /// 两条管道还会互相等（经典死锁窗口）。后果是损坏片源会永久占住一个请求线程，
        /// 而服务端每连接一个 <c>Task.Run</c>、没有并发上限，几个就能把整个服务拖垮。
        /// </para>
        /// <para>
        /// 现在两条流各起一个线程并行读走，只在 <paramref name="timeoutMs"/> 内等退出；
        /// 超时直接 Kill 并记日志，调用方按「失败」处理。
        /// </para>
        /// </summary>
        /// <returns>进程在超时前正常退出返回 true；超时/启动失败返回 false</returns>
        private static bool RunProcessWithTimeout(string exe, string args, int timeoutMs,
            out string stdout, out string stderr)
        {
            stdout = string.Empty;
            stderr = string.Empty;

            var psi = new ProcessStartInfo {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };

            using (var proc = Process.Start(psi)) {
                if (proc == null)
                    return false;

                // 并行读：只 Redirect 不读会写满管道把子进程憋死，串行读又可能互相等
                Task<string> outTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
                Task<string> errTask = Task.Run(() => proc.StandardError.ReadToEnd());

                if (!proc.WaitForExit(timeoutMs)) {
                    try { proc.Kill(); } catch { }
                    App.Logger?.Warn($"子进程超时 {timeoutMs}ms，已终止：{exe} {args}");
                    // 不返回半截输出：进程被杀时读到的内容可能不完整，调用方拿去解析会误判
                    try { Task.WaitAll(new[] { outTask, errTask }, 2000); } catch { }
                    return false;
                }

                // 进程已退出、管道写完并关闭，这里拿到的就是完整输出
                try { stdout = outTask.Result; } catch { }
                try { stderr = errTask.Result; } catch { }
                return true;
            }
        }

        #endregion

        private void HandleImage(HttpRequest request, HttpResponse response, string path)
        {
            string[] parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) {
                WriteError(response, 400, "invalid image path");
                return;
            }

            string kind = parts[1];
            string key = parts[2];
            string filePath = null;

            // /image/preview/{dataId}/{fileName}：详情页截图，直接读本地文件
            if (kind == "preview" && parts.Length >= 4) {
                filePath = ResolvePreviewFile(key, parts[3]);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                    WriteError(response, 404, "preview not found");
                    return;
                }
                response.WriteFileRange(filePath,
                    request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                    GetContentType(filePath));
                return;
            }

            // /image/frame/{dataId}/{n}：本地没截图时，从视频按序抽第 n 帧
            if (kind == "frame") {
                long fid = ParseLong(key, 0);
                int index = parts.Length >= 4 ? ParseInt(parts[3], 1) : 1;
                filePath = TryExtractPreviewFrame(fid, index);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                    WriteError(response, 404, "frame not found");
                    return;
                }
                response.WriteFileRange(filePath,
                    request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                    GetContentType(filePath));
                return;
            }

            // /image/shot/{dataId}/{n}：远程截图代理（下载并缓存到本地）
            if (kind == "shot") {
                long sid = ParseLong(key, 0);
                int index = parts.Length >= 4 ? ParseInt(parts[3], 1) : 1;
                filePath = TryGetRemoteShot(sid, index);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                    // 远程拿不到时退回视频抽帧，保证页面不空
                    filePath = TryExtractPreviewFrame(sid, index);
                }
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                    WriteError(response, 404, "shot not found");
                    return;
                }
                response.WriteFileRange(filePath,
                    request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                    GetContentType(filePath));
                return;
            }

            try {
                if (kind == "actor") {
                    long actorId = ParseLong(key, 0);
                    var wrapper = new ReelIsle.Core.ORM.Wrapper.SelectWrapper<ActorInfo>();
                    wrapper.Eq("ActorID", actorId);
                    var actor = MapperManager.actorMapper?.SelectOne(wrapper);
                    if (actor != null)
                        filePath = actor.GetImagePath();
                } else {
                    long dataId = ParseLong(key, 0);
                    var video = MapperManager.videoMapper?.SelectVideoByID(dataId);
                    if (video != null) {
                        // small / big 只复用已刮削的官方图（Small、Big 是不同构图角色，缺一种时取另一种）；
                        // 两种都不存在才落到下方视频抽帧兜底，其它未知 kind 维持原有行为。
                        if (kind == "big")
                            filePath = video.GetCoverImage(ImageType.Big);
                        else if (kind == "small")
                            filePath = video.GetCoverImage(ImageType.Small);
                        else if (kind == "preview")
                            filePath = video.GetScreenShot();
                        else
                            filePath = video.GetSmallImage();
                    }
                }
            } catch {
                // 查询失败按未找到处理
            }

            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                // 缺封面兜底：从视频前半段抽一帧当封面
                filePath = TryExtractCoverFrame(key, kind);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) {
                    WriteError(response, 404, "image not found");
                    return;
                }
            }

            response.WriteFileRange(filePath, request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                GetContentType(filePath));
        }

        /// <summary>
        /// 解析详情页截图文件路径，并确保它确实在截图目录内（防目录穿越）。
        /// </summary>
        private static string ResolvePreviewFile(string dataIdKey, string fileName)
        {
            long dataId = ParseLong(dataIdKey, 0);
            if (dataId <= 0 || string.IsNullOrWhiteSpace(fileName))
                return null;

            // 文件名必须是纯文件名，不允许带路径分隔符或 ..
            if (fileName.Contains("..") || fileName.IndexOf('/') >= 0 || fileName.IndexOf('\\') >= 0)
                return null;
            if (!IsImageFile(fileName))
                return null;

            try {
                string dir = Path.GetFullPath(Path.Combine(PreviewCacheDir, dataId.ToString()));
                string full = Path.GetFullPath(Path.Combine(dir, fileName));
                return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) ? full : null;
            } catch {
                return null;
            }
        }

        /// <summary>
        /// /stream 传输遥测的日志出口（Info 级）。
        /// <para>
        /// 单独成方法而不是内联 lambda：日志格式里的 <c>[调用者/行号]</c> 会显示这个方法名，
        /// 便于按方法名定位埋点。
        /// </para>
        /// </summary>
        private static void LogStreamTelemetry(string line)
        {
            App.Logger?.Info(line);
        }

        /// <summary>
        /// 组装 /stream 的传输遥测上下文：DataID、UA 摘要、是否同源、处理器入口时间戳。
        /// <para>
        /// 同源判定复用 <see cref="HttpOrigin.IsSameOrigin"/>（与 CORS 下发、写接口 CSRF 校验
        /// 同一口径）：优先 Origin，退化到 Referer。两者都没有时记 <c>origin=none</c>——
        /// curl / 投屏设备 / 播放器直连本来就不发 Origin，这不等于跨站。
        /// </para>
        /// </summary>
        private static StreamRequestInfo BuildStreamTelemetry(HttpRequest request, long dataId)
        {
            string userAgent;
            request.Headers.TryGetValue("User-Agent", out userAgent);

            string origin;
            bool hasOrigin = request.Headers.TryGetValue("Origin", out origin) && !string.IsNullOrEmpty(origin);
            if (!hasOrigin)
                hasOrigin = request.Headers.TryGetValue("Referer", out origin) && !string.IsNullOrEmpty(origin);

            string host;
            request.Headers.TryGetValue("Host", out host);

            return new StreamRequestInfo {
                DataId = dataId,
                UserAgent = userAgent,
                HasOrigin = hasOrigin,
                SameOrigin = hasOrigin && HttpOrigin.IsSameOrigin(origin, host),
                // 入口时间戳：ttfb 从「处理器入口」量到第一块 body 写出
                StartedTimestamp = Stopwatch.GetTimestamp()
            };
        }

        /// <summary>
        /// GET /stream/{dataId}
        /// <para>支持 Range 请求，平板播放器可拖动进度。</para>
        /// </summary>
        private void HandleStream(HttpRequest request, HttpResponse response, string path)
        {
            long dataId = ParseLong(path.Substring("/stream/".Length), 0);
            // 传输遥测上下文（只影响日志，不改变传输）：其它路由不设置，因此不产生日志
            response.StreamInfo = BuildStreamTelemetry(request, dataId);
            if (dataId <= 0) {
                WriteError(response, 400, "invalid dataId");
                return;
            }

            Video video;
            try {
                video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            } catch (Exception ex) {
                WriteError(response, 500, ex.Message);
                return;
            }

            if (video == null || string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path)) {
                WriteError(response, 404, "file not found");
                return;
            }

            // 只登记候选，不在原始流请求里做复制/转码；活跃原始流结束后空闲阈值满足才由后台 worker 处理。
            RegisterFaststartCandidate(dataId, video.Path);
            EnterFaststartRawStream();
            try {
                response.WriteFileRange(video.Path,
                    request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                    GetContentType(video.Path));
            } finally {
                LeaveFaststartRawStream();
            }
        }

        #endregion

        #region "数据查询"

        private List<Video> QueryVideos(long dbId, string keyword, string sort, int page, int pageSize,
            Dictionary<string, string[]> filters, string view, out long total)
        {
            total = 0;
            var mapper = MapperManager.videoMapper;
            if (mapper == null)
                return new List<Video>();

            var where = new List<string> { "metadata.DataType=0" };

            if (dbId > 0)
                where.Add($"metadata.DBId={dbId}");

            if (!string.IsNullOrWhiteSpace(keyword)) {
                // 复用相似推荐同一个 EscapeLikeValue，保证两处口径一致：
                // 它转义单引号，并把 % / _ 直接**剥掉**（而不是转义成 \%）。
                // 取舍：搜不到文件名里真的含 % 或 _ 的记录，但避免了
                // 「keyword=% 等价于不过滤」——通配符被当搜索词时应该没结果，而不是命中全部。
                string kw = EscapeLikeValue(keyword);
                if (kw.Length == 0) {
                    // 关键词只剩通配符：没有可搜的字面量，直接空结果（也不去扫全表）
                    total = 0;
                    return new List<Video>();
                }
                // 必须连 Path 一起搜：
                // 短片没有识别码、Title 也是空的（实测 872 条全是这种情况），
                // 文件名是唯一能标识它的信息。只搜 Title/VID 的话，
                // 短片库输入任何关键词都搜不到东西。
                // 自定义标签同属可搜文本（metadata_to_label），与桌面标签语义一致。
                where.Add($"(metadata.Title like '%{kw}%'" +
                          $" or metadata_video.VID like '%{kw}%'" +
                          $" or metadata.Path like '%{kw}%'" +
                          " or exists (select 1 from metadata_to_label kwlabel" +
                          " where kwlabel.DataID=metadata.DataID" +
                          $" and kwlabel.LabelName like '%{kw}%'))");
            }

            // 特殊视图：收藏 / 最近播放（与桌面端语义一致）
            if (string.Equals(view, "favorite", StringComparison.OrdinalIgnoreCase)) {
                // 桌面端「我的收藏」= Grade > 0
                where.Add("metadata.Grade > 0");
            } else if (string.Equals(view, "recent", StringComparison.OrdinalIgnoreCase)) {
                // 与桌面端「最近播放」完全同口径：同一个天数常量、同一种时间格式、同样带上界。
                // 以前手机端只有下界（ViewDate >= 3 天前），桌面端是 Between(3 天前, 现在)，
                // 于是手机端会把「明天」这种未来时间也当最近播放。
                string since = ReelIsle.Common.DateHelper.ToLocalDate(
                    DateTime.Now.AddDays(-ReelIsle.ViewModel.VieModel_Main.RECENT_DAY));
                string until = ReelIsle.Common.DateHelper.ToLocalDate(DateTime.Now);
                where.Add($"metadata.ViewDate between '{since}' and '{until}'");
            }

            // 筛选条件
            if (filters != null) {
                foreach (var pair in filters) {
                    string clause = BuildFilterClause(pair.Key, pair.Value);
                    if (!string.IsNullOrEmpty(clause))
                        where.Add(clause);
                }
            }

            string whereSql = " where " + string.Join(" and ", where);

            try {
                var countRows = mapper.Select($"select count(*) as c from metadata_video join metadata on metadata.DataID=metadata_video.DataID{whereSql}");
                if (countRows != null && countRows.Count > 0) {
                    object val;
                    countRows[0].TryGetValue("c", out val);
                    if (val != null)
                        total = Convert.ToInt64(val);
                }
            } catch (Exception ex) {
                // 不能像以前那样吞掉写 total=0：items 照常返回，而手机端用
                // page >= TotalPages 判断「到底了」，total=0 会让第 1 页之后就翻不动。
                // 用本页条数兜底同样不行：满页 20 条 → TotalPages=1 → 依旧判定到底，
                // 只是把一个假数字换成另一个假数字。count 失败已说明库这一侧异常，
                // 这里按 /api/videos 其它失败路径的既有契约（500 + 错误信息）处理，
                // 由前端提示并可重试，不给出「只有一页」的错误结论。
                App.Logger?.Error($"LAN 总数统计失败: {ex}");
                throw;
            }

            string orderSql = BuildOrder(sort);
            // 用 long 算 offset：int32 会在 page 很大时溢出成负数（SQLite 把负 OFFSET 当 0）
            long offset = (long)(page - 1) * pageSize;

            string sql =
                "select " + string.Join(",", VideoMapper.SelectFields) +
                " from metadata_video join metadata on metadata.DataID=metadata_video.DataID" +
                whereSql + orderSql +
                $" limit {pageSize} offset {offset}";

            var rows = mapper.Select(sql);
            if (rows == null)
                return new List<Video>();

            List<Video> list;
            try {
                list = mapper.ToEntity<Video>(rows, typeof(Video).GetProperties(), false);
            } catch (Exception ex) {
                // ToEntity 走反射映射，失败时信息往往被上层吞掉，
                // 这里显式记录，否则表现为「接口返回空响应」
                App.Logger?.Error($"LAN ToEntity 失败（rows={rows.Count}）: {ex}");
                throw;
            }

            return list ?? new List<Video>();
        }

        /// <summary>
        /// 「分类文件夹」的 SQL 表达式：取路径里<b>相对库根</b>的第一级目录名
        /// （也就是盘符之后的第 3 级目录）。
        /// <para>
        /// <b>为什么按相对库根而不是全路径：</b>同一个文件夹名分布在多个根目录下——
        /// 实测 <c>G:\爱的\有码\jk</c>、<c>H:\文档\有码\jk</c>、<c>I:\文件\有码\jk</c>
        /// 都叫 <c>jk</c>。若按全路径分组，用户会看到三份互不相干的 <c>jk</c>，
        /// 而他心里只有一个「jk 文件夹」。库根固定是「盘符之后的两级」
        /// （<c>G:\爱的\有码</c> / <c>H:\文档\短片</c> / <c>I:\文件\短片</c>），
        /// 所以跳过盘符 + 两级根目录，剩下的第一段就是分类文件夹名。
        /// </para>
        /// <para>
        /// 实现：逐级 substr 掉「盘符 + 两级库根」，再截到下一个分隔符之前。
        /// 分隔符先统一成 <c>\</c>，同时兼容库里可能存在的 <c>/</c> 路径。
        /// 路径不足 3 级（文件直接放在库根下）时结果为空串，不参与统计。
        /// </para>
        /// <para>
        /// 与 C# 侧 <see cref="FolderOf"/> 同一口径：两处必须一致，
        /// 否则「面板里点数」和「列表里筛出来的条数」会对不上。
        /// </para>
        /// </summary>
        private static string FolderSqlExpr(string pathColumn)
        {
            string norm = $"replace({pathColumn}, '/', '\\')";
            string afterDrive = $"substr({norm}, instr({norm}, '\\') + 1)";
            string afterRoot1 = $"substr({afterDrive}, instr({afterDrive}, '\\') + 1)";
            string afterRoot2 = $"substr({afterRoot1}, instr({afterRoot1}, '\\') + 1)";
            // instr 返回 0（没有下一个分隔符，即这条路径没有再深的目录）时长度是 -1；
            // SQLite 的 substr 第三个参数为负会返回空串，正好等价于「取不到」。
            return $"substr({afterRoot2}, 1, instr({afterRoot2}, '\\') - 1)";
        }

        /// <summary>
        /// 从完整文件路径取「分类文件夹名」，口径与 <see cref="FolderSqlExpr"/> 完全一致：
        /// 跳过盘符与库根的两级目录，取第 3 级目录名；取不到返回空串。
        /// <para>
        /// 按相对库根而不是全路径取，原因见 <see cref="FolderSqlExpr"/>：
        /// 同名文件夹分布在三个根目录下，用全路径会把同一批片拆成三种分类。
        /// </para>
        /// </summary>
        private static string FolderOf(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            // 统一分隔符：库里可能混有 / 形式的路径
            string[] segs = path.Replace('/', '\\')
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0)
                return string.Empty;

            // 最后一段是文件名，不参与目录层级
            int dirCount = segs.Length - 1;
            // 盘符（G:）占一级；UNC 路径（\\NAS\share\...）经 RemoveEmptyEntries 后
            // 与 SQL 表达式同样从 NAS 开始算，两侧结果一致
            int start = (segs[0].Length == 2 && segs[0][1] == ':') ? 1 : 0;
            // 库根固定占两级，第 3 级才是分类文件夹
            int index = start + 2;
            if (index >= dirCount)
                return string.Empty;
            return segs[index];
        }

        /// <summary>
        /// 构造单个筛选维度的 SQL 条件。
        /// <para>
        /// 安全要点：字段名走白名单，值只做单引号转义（'' 表示一个字面单引号）。
        /// 多个值之间是 OR 关系（选了 A 和 B = A 或 B）。
        /// </para>
        /// </summary>
        private string BuildFilterClause(string field, string[] values)
        {
            if (values == null || values.Length == 0)
                return null;

            // 单值转义
            var escaped = values
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => "'" + v.Replace("'", "''") + "'")
                .ToArray();
            if (escaped.Length == 0)
                return null;

            string inList = string.Join(",", escaped);

            switch (field) {
                case "folders":
                    // 「分类文件夹」= 磁盘上的目录名，是用户真正的分类方式。
                    // 必须按目录段**精确相等**匹配：用 like '%jk%' 会把 jk皮鞋、jk丝
                    // 一起命中（实测 jk 文件夹 237 条，关键词搜 jk 却是 395 条
                    // 全库 / 366 条有码库），与他数的对不上。
                    return FolderSqlExpr("metadata.Path") + $" in ({inList})";

                case "genres":
                    // Genre 是多值字段（\u0007 分隔，首尾无分隔符），必须按 token 精确匹配：
                    // 用 like '%值%' 做子串匹配会把「超巨乳」也当成「巨乳」命中。
                    // 与桌面端点侧边栏类别共用 VideoMapper.ApplyTokenFilter，两端结果才会一致。
                    return VideoMapper.TokenPredicate("metadata.Genre", values);

                case "studios":
                    return $"metadata_video.Studio in ({inList})";

                case "series":
                    return $"metadata_video.Series in ({inList})";

                case "directors":
                    return $"metadata_video.Director in ({inList})";

                case "actors":
                    return "metadata.DataID in (select mta.DataID from metadata_to_actor mta " +
                           "join actor_info ai on ai.ActorID=mta.ActorID " +
                           $"where ai.ActorName in ({inList}))";

                case "labels":
                    // 桌面自定义标签（metadata_to_label）；与标签戳无关。
                    // 多值 OR 由 in 表达，与其它维度之间由外层 AND 表达。
                    return "metadata.DataID in (select mtl.DataID from metadata_to_label mtl " +
                           $"where trim(mtl.LabelName) in ({inList}))";

                default:
                    // 未知字段一律忽略，不拼进 SQL
                    return null;
            }
        }

        /// <summary>
        /// 解析 labels 查询参数。标签名是自由文本（允许逗号/单引号）：
        /// 前端每个选中值发一个重复的 labels 参数并带 labelsExact=1，逐值精确匹配；
        /// 直接调用 API 时单个值仍按既有约定用逗号分隔多值。
        /// </summary>
        private static string[] GetLabelFilterValues(HttpRequest request)
        {
            var values = new List<string>();
            string rawQuery = request.RawQuery ?? string.Empty;
            foreach (string pair in rawQuery.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries)) {
                int eq = pair.IndexOf('=');
                string key = Uri.UnescapeDataString(eq < 0 ? pair : pair.Substring(0, eq));
                if (!string.Equals(key, "labels", StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair.Substring(eq + 1));
                if (!string.IsNullOrWhiteSpace(value))
                    values.Add(value.Trim());
            }
            if (values.Count == 0)
                return new string[0];

            bool exact = string.Equals(GetQuery(request, "labelsExact"), "1", StringComparison.Ordinal);
            if (exact || values.Count > 1)
                return values.Distinct().ToArray();

            return values[0].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => v.Trim()).Where(v => v.Length > 0).ToArray();
        }

        /// <summary>
        /// 发行日期的排序表达式，与桌面列表<b>逐字相同</b>
        /// （<c>VieModel_VideoList.ReleaseDateSortField</c>）。
        /// <para>
        /// 库里 <c>ReleaseDate</c> 大量为空，桌面显示时兜底成导入日期，手机端
        /// <see cref="ToSummary"/> 也做同样兜底；排序若仍按裸 <c>ReleaseDate</c>，
        /// 空值会整列挤在一起，和用户看到的日期顺序对不上。
        /// </para>
        /// </summary>
        private const string DateOrderField =
            "coalesce(nullif(trim(metadata.ReleaseDate),''), substr(metadata.LastScanDate,1,10))";

        private string BuildOrder(string sort)
        {
            // 白名单排序字段，避免 SQL 注入；每个分支都补 DataID 作第二排序键，
            // 否则主键大量同值时（标题全空、发行日期全空）翻页会出现重复/漏条。
            // 这里的片段直接拼进 order by，全部是常量字符串，不接受任何用户输入片段。
            switch ((sort ?? string.Empty).ToLowerInvariant()) {
                case "date":
                    return " order by " + DateOrderField + " desc, metadata.DataID desc";
                case "date_asc":
                    return " order by " + DateOrderField + " asc, metadata.DataID asc";
                case "grade":
                    return " order by metadata.Grade desc, metadata.DataID desc";
                // 桌面「评分」菜单排的就是 Grade（界面显示的是星），导演/演员等元数据评分
                // metadata.Rating 全库为 0，按它排等于没排；留这个别名与桌面同键。
                case "rating":
                    return " order by metadata.Grade desc, metadata.DataID desc";
                case "viewcount":
                    return " order by metadata.ViewCount desc, metadata.DataID desc";
                case "size":
                    return " order by metadata.Size desc, metadata.DataID desc";
                case "size_asc":
                    return " order by metadata.Size asc, metadata.DataID asc";
                case "title":
                    // 入库时 Title 已回填文件名（ScanHelper.ParseVideo / ScanTask.InsertData），
                    // 这里按 Title 排即可与显示一致
                    return " order by metadata.Title asc, metadata.DataID asc";
                case "viewdate":
                    return " order by metadata.ViewDate desc, metadata.DataID desc";
                default:
                    return " order by metadata.DataID desc";
            }
        }

        #endregion

        #region "DTO 转换"

        /// <summary>
        /// 从完整路径取用于显示的文件名（去掉目录和扩展名）。
        /// <para>
        /// 短片没有识别码，前端需要它作为显示名。
        /// 过长的名字截断，避免撑破卡片布局。
        /// </para>
        /// </summary>
        private static string GetDisplayFileName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            try {
                string name = Path.GetFileNameWithoutExtension(path);
                if (string.IsNullOrWhiteSpace(name))
                    return null;

                // 去掉常见的网站后缀，让名字更干净
                name = name.Replace(" - Pornhub.com", string.Empty).Trim();

                if (name.Length > 60)
                    name = name.Substring(0, 60) + "…";
                return name;
            } catch {
                return null;
            }
        }

        private VideoSummaryDto ToSummary(Video v)
        {
            // URL 版本与实际端点解析到的官方封面一致：例如仅有 Big 时，small 端点回退到 Big，
            // 两个 URL 都取该 Big 文件的版本。官方图新增或变更后 URL 改变，替换浏览器里旧的视频帧缓存。
            string smallCoverVersion;
            string bigCoverVersion;
            v.GetCoverImage(ImageType.Small, out smallCoverVersion);
            v.GetCoverImage(ImageType.Big, out bigCoverVersion);

            var dto = new VideoSummaryDto {
                DataID = v.DataID,
                DBId = v.DBId,
                // 库中存量记录可能带尾部字母（修复前扫描入库），此处统一归一化后再输出
                VID = ReelIsle.Identity.Identify.NormalizeVID(v.VID),
                Title = v.Title,
                // 与桌面 Video.SetTitleAndDate 同一口径：发行日期为空时显示导入日期
                // （DateHelper.ToLocalDate 输出 yyyy-MM-dd，即 LastScanDate 前 10 位）。
                // 桌面有这道兜底、手机端原来没有，同一条记录两端会一个显示日期一个空白。
                ReleaseDate = string.IsNullOrEmpty(v.ReleaseDate)
                    ? ReelIsle.Common.DateHelper.ToLocalDate(v.LastScanDate)
                    : v.ReleaseDate,
                ReleaseYear = v.ReleaseYear,
                Size = v.Size,
                Duration = v.Duration,
                Grade = v.Grade,
                Rating = v.Rating,
                ViewCount = v.ViewCount,
                FavoriteCount = v.FavoriteCount,
                HasSubSection = !string.IsNullOrEmpty(v.SubSection),
                Playable = !string.IsNullOrEmpty(v.Path) && File.Exists(v.Path),
                // 文件名：短片（无识别码）时前端用它作为显示名，
                // 否则这些记录在界面上只能显示"未知编号"
                FileName = GetDisplayFileName(v.Path),
                // 分类文件夹（磁盘目录名）：用户的真实分类，库里没有字段，从路径现取
                Folder = FolderOf(v.Path),
                SmallImageUrl = $"/image/small/{v.DataID}?v={smallCoverVersion}",
                BigImageUrl = $"/image/big/{v.DataID}?v={bigCoverVersion}"
            };

            dto.Genres = SplitValues(v.Genre);
            dto.Actors = SplitValues(v.ActorNames);
            // 桌面自定义标签（metadata_to_label），与下方标签戳 Tags 来源不同，不能合并。
            dto.Labels = SplitValues(v.Label);

            if (!string.IsNullOrEmpty(v.TagIDs)) {
                foreach (string tagId in v.TagIDs.Split(',')) {
                    var tag = ReelIsle.Entity.CommonSQL.TagStamp.TagStamps?.FirstOrDefault(t => t.TagID.ToString() == tagId);
                    if (tag != null && !string.IsNullOrEmpty(tag.TagName))
                        dto.Tags.Add(tag.TagName);
                }
            }

            return dto;
        }

        private VideoDetailDto ToDetail(Video v)
        {
            var s = ToSummary(v);
            var dto = new VideoDetailDto {
                DataID = s.DataID,
                DBId = s.DBId,
                VID = s.VID,
                Title = s.Title,
                // FileName 必须一起传：短片没有识别码，
                // 详情页/播放页标题需要它作为兜底显示名，
                // 否则这类记录只能显示 "#4521"。
                FileName = s.FileName,
                // 详情页也要带分类文件夹（从 VideoSummaryDto 继承来的字段，必须显式赋值，
                // 否则这里是新对象、详情页拿不到列表里显示的那个分类）
                Folder = s.Folder,
                ReleaseDate = s.ReleaseDate,
                ReleaseYear = s.ReleaseYear,
                Size = s.Size,
                Duration = s.Duration,
                Grade = s.Grade,
                Rating = s.Rating,
                ViewCount = s.ViewCount,
                FavoriteCount = s.FavoriteCount,
                HasSubSection = s.HasSubSection,
                Playable = s.Playable,
                SmallImageUrl = s.SmallImageUrl,
                BigImageUrl = s.BigImageUrl,
                Tags = s.Tags,
                Labels = s.Labels,
                Genres = s.Genres,
                Actors = s.Actors,

                Plot = v.Plot,
                Outline = v.Outline,
                Director = v.Director,
                Studio = v.Studio,
                Publisher = v.Publisher,
                Series = v.Series,
                Country = v.Country,
                // 不再下发本机绝对路径：FilePath 属于桌面调试字段，
                // 前端全文 grep 零引用（0 命中），泄露的只是本机目录结构。
                StreamUrl = $"/stream/{v.DataID}"
            };

            // 截图列表：给详情页做「内容多图预览」。
            // 本地截图优先（打开快、不依赖外网），没有则退回库里的远程 URL。
            dto.PreviewImageUrls = BuildPreviewUrls(v);

            if (v.ActorInfos != null) {
                foreach (var a in v.ActorInfos) {
                    dto.ActorList.Add(new ActorDto {
                        ActorID = a.ActorID,
                        ActorName = a.ActorName,
                        ImageUrl = $"/image/actor/{a.ActorID}",
                        Age = a.Age,
                        Country = a.Country,
                        Birthday = a.Birthday,
                        Height = a.Height,
                        Weight = a.Weight,
                        Cup = a.Cup.ToString()
                    });
                }
            }

            return dto;
        }

        /// <summary>
        /// 构造详情页的截图列表。
        /// <para>
        /// 为什么全部走本地代理（<c>/image/shot/{id}/{n}</c>）而不是直接给远程 URL：
        /// </para>
        /// <list type="bullet">
        /// <item>实测 DMM 图片单张要 0.8–4.6 秒，直连会让详情页出现一排空白灰块</item>
        /// <item>部分站点有防盗链，浏览器带 Referer 才给图，手机端直接请求会被拒</item>
        /// <item>手机可能没外网（只连了局域网），直连 URL 必然失败</item>
        /// </list>
        /// <para>
        /// 代理后：服务端下载一次并落盘缓存，之后手机从局域网秒开；
        /// 下载失败就自动退回视频抽帧，详情页永远有内容可看。
        /// </para>
        /// </summary>
        private List<string> BuildPreviewUrls(Video v)
        {
            var urls = new List<string>();
            if (v == null)
                return urls;

            // 本地截图目录里已有文件：直接给出真实文件名
            try {
                string dir = Path.Combine(PreviewCacheDir, v.DataID.ToString());
                if (Directory.Exists(dir)) {
                    var files = Directory.GetFiles(dir)
                        .Where(f => IsImageFile(f))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .Take(MaxPreviewCount)
                        .ToList();
                    if (files.Count > 0) {
                        foreach (string f in files)
                            urls.Add($"/image/preview/{v.DataID}/{Path.GetFileName(f)}");
                        return urls;
                    }
                }
            } catch {
                // 目录不可读，继续走代理
            }

            // 库里存了远程截图：走本地代理（服务端负责下载+缓存）
            int remoteCount = 0;
            try {
                remoteCount = Math.Min(ExtractExtraImageUrls(v.ImageUrls).Count, MaxPreviewCount);
            } catch {
                remoteCount = 0;
            }
            if (remoteCount > 0) {
                for (int i = 1; i <= remoteCount; i++)
                    urls.Add($"/image/shot/{v.DataID}/{i}");
                return urls;
            }

            // 兜底：从视频抽帧
            if (!string.IsNullOrEmpty(v.Path) && File.Exists(v.Path)) {
                for (int i = 1; i <= 4; i++)
                    urls.Add($"/image/frame/{v.DataID}/{i}");
            }

            return urls;
        }

        /// <summary>详情页最多展示多少张截图（太多会让页面很长）</summary>
        private const int MaxPreviewCount = 12;

        /// <summary>
        /// 分页上限：超过直接返回空页（见 HandleVideoListCore）。
        /// 取值只要让 (page-1)*pageSize 留在 long 内且不触发无意义的大 OFFSET 即可。
        /// </summary>
        private const int MaxPageIndex = 1000000;

        private static bool IsImageFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".jpg" || ext == ".jpeg" || ext == ".png" || ext == ".webp" || ext == ".gif";
        }

        /// <summary>
        /// 从 <c>ImageUrls</c> JSON 里取 <c>ExtraImageUrl</c> 数组。
        /// <para>
        /// 该字段是爬虫抓来的截图地址列表，形如
        /// <c>{"SmallImageUrl":"…","ExtraImageUrl":["…","…"]}</c>。
        /// 解析失败一律返回空列表，不抛异常。
        /// </para>
        /// </summary>
        private static List<string> ExtractExtraImageUrls(string imageUrlsJson)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(imageUrlsJson))
                return list;

            try {
                var dict = JsonConvert.DeserializeObject<Dictionary<string, object>>(imageUrlsJson);
                object raw;
                if (dict == null || !dict.TryGetValue("ExtraImageUrl", out raw) || raw == null)
                    return list;

                // 可能是数组，也可能是 JSON 字符串形式的数组
                var arr = raw as Newtonsoft.Json.Linq.JArray;
                if (arr == null && raw is string) {
                    string s = (string)raw;
                    if (s.TrimStart().StartsWith("["))
                        arr = Newtonsoft.Json.Linq.JArray.Parse(s);
                }

                if (arr != null) {
                    foreach (var token in arr) {
                        string u = token?.ToString();
                        if (!string.IsNullOrWhiteSpace(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                            list.Add(u);
                    }
                }
            } catch {
                // 脏数据不阻断详情接口
            }
            return list;
        }

        private List<string> SplitValues(string raw)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(raw))
                return list;

            string separator = ReelIsle.Common.ConstValues.Separator.ToString();
            foreach (string s in raw.Split(new[] { separator }, StringSplitOptions.RemoveEmptyEntries)) {
                string t = s.Trim();
                if (t.Length > 0)
                    list.Add(t);
            }
            return list;
        }

        #endregion

        #region 原画之外：按需 HLS 转码

        // 原画 /stream/{dataId} 始终直读源文件。本区域只服务可选的降码率/兼容 H.264 档位：
        // 播放列表按源时长生成固定 4 秒段；每段被请求时单独从源时间点转码到内存，不落盘。
        private const double HlsSegmentSeconds = 4.0;
        private const double HlsTimestampLeadSeconds = 0.5;
        private const int HlsMaxSegments = 21600;          // 24 小时，防止异常时长拖垮清单/句柄
        private const int HlsMaxOutputBytes = 32 * 1024 * 1024;
        // 机械硬盘冷唤醒/随机寻道慢：探测与单段总编码预算放宽；排队预算独立且不叠加进总墙钟的编码 deadline。
        private const int HlsSegmentTimeoutMs = 60000;
        private const int HlsQueueTimeoutMs = 20000;
        private const int HlsProbeTimeoutMs = 45000;
        private const int HlsMaxCachedSegments = 48;
        private const long HlsMaxCachedBytes = 128L * 1024 * 1024;
        private const int HlsMaxCompatBitrateKbps = 12000;
        private static readonly TimeSpan HlsCacheTtl = TimeSpan.FromMinutes(15);

        // 转码并发全局上限为 2；同一段并发请求还会在 _HlsSegmentInflight 合并成一次编码。
        private static readonly SemaphoreSlim HlsTranscodeGate = new SemaphoreSlim(2, 2);
        private static readonly object HlsEncoderLock = new object();
        private static int _HlsEncoderChoice; // 0 未探测；1 h264_nvenc；2 libx264
        // NVENC 故障（首次探测失败或段编码瞬时失败）只进入有界冷却，不永久禁用：
        // 冷却到期后下一次调度的单次探测成功即可恢复 NVENC；默认 120 秒。
        private const int DefaultHlsNvencCooldownSeconds = 120;
        private static DateTime _HlsNvencCooldownUntilUtc = DateTime.MinValue;
        private static readonly int HlsNvencCooldownSeconds = ReadHlsNvencCooldownSeconds();

        // AV1 仅允许真实 av1_nvenc；能力探测全局单飞并缓存，运行失败进入有界冷却，绝无 CPU 回退。
        private const int DefaultHlsAv1CooldownSeconds = 120;
        private static readonly object HlsAv1Lock = new object();
        private static DateTime _HlsAv1CooldownUntilUtc = DateTime.MinValue;
        private static bool _HlsAv1CapabilityProbed;
        private static bool _HlsAv1CapabilityAvailable;
        private static Task<bool> _HlsAv1ProbeTask;
        private static readonly int HlsAv1CooldownSeconds = ReadHlsAv1CooldownSeconds();

        /// <summary>
        /// 读取可改名环境变量：新名 ReelIsle_* 优先；未设置或为空时回退到旧名 Jvedio_*（升级兼容）。
        /// 只回显/记录布尔或数值结果，绝不把原始值写进日志。
        /// </summary>
        private static string GetEnvCompat(string newName)
        {
            string raw = Environment.GetEnvironmentVariable(newName);
            if (!string.IsNullOrEmpty(raw))
                return raw;
            if (!string.IsNullOrEmpty(newName) && newName.StartsWith("ReelIsle_", StringComparison.Ordinal)) {
                string legacyName = "Jvedio_" + newName.Substring("ReelIsle_".Length);
                raw = Environment.GetEnvironmentVariable(legacyName);
                if (!string.IsNullOrEmpty(raw))
                    return raw;
            }
            return null;
        }

        private static int ReadHlsAv1CooldownSeconds()
        {
            try {
                // ReelIsle_HLS_AV1_COOLDOWN_SECONDS 优先，旧 Jvedio_HLS_AV1_COOLDOWN_SECONDS 回退
                string raw = GetEnvCompat("ReelIsle_HLS_AV1_COOLDOWN_SECONDS");
                int seconds;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
                    return Math.Max(1, Math.Min(3600, seconds));
            } catch { }
            return DefaultHlsAv1CooldownSeconds;
        }

        private static int ReadHlsNvencCooldownSeconds()
        {
            try {
                // ReelIsle_HLS_NVENC_COOLDOWN_SECONDS 优先，旧 Jvedio_HLS_NVENC_COOLDOWN_SECONDS 回退
                string raw = GetEnvCompat("ReelIsle_HLS_NVENC_COOLDOWN_SECONDS");
                int seconds;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
                    return Math.Max(1, Math.Min(3600, seconds));
            } catch { }
            return DefaultHlsNvencCooldownSeconds;
        }

        // 参数依次：Key、Label、目标短边、目标视频码率、最低源码率。
        // 归档只看源显示短边和源码率；横屏输出“高=短边”、竖屏输出“宽=短边”，
        // 另一边按显示 DAR 等比计算：16:9 仍是 1280×720/854×480，4:3 则是 960×720/640×480。
        private static readonly HlsProfile[] HlsProfiles = new[] {
            new HlsProfile("1080p", "1080P", 1080, 8000, 10000),
            new HlsProfile("720p", "720P", 720, 3500, 5000),
            new HlsProfile("480p", "480P", 480, 1500, 2500)
        };

        private readonly object _HlsProbeLock = new object();
        private readonly Dictionary<long, HlsProbeCacheEntry> _HlsProbeCache =
            new Dictionary<long, HlsProbeCacheEntry>();
        private readonly Dictionary<string, HlsProbeInflight> _HlsProbeInflight =
            new Dictionary<string, HlsProbeInflight>(StringComparer.Ordinal);
        private readonly object _HlsInflightLock = new object();
        private readonly object _HlsAv1InitLock = new object();
        private readonly ConcurrentDictionary<string, HlsInflightSegment> _HlsSegmentInflight =
            new ConcurrentDictionary<string, HlsInflightSegment>(StringComparer.Ordinal);
        private readonly object _HlsSegmentCacheLock = new object();
        private readonly Dictionary<string, HlsCachedSegment> _HlsSegmentCache =
            new Dictionary<string, HlsCachedSegment>(StringComparer.Ordinal);
        private readonly LinkedList<string> _HlsSegmentLru = new LinkedList<string>();
        private long _HlsCacheBytes;

        // 第二级：有界磁盘 LRU。仅完整成功段会落盘；内存命中不重复写盘；磁盘任何错误都忽略。
        private const long HlsDiskCacheDefaultBytes = 2L * 1024 * 1024 * 1024;
        private static readonly string HlsDiskCacheDir =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PlaybackCache", "hls");
        private readonly long _HlsDiskCacheLimitBytes = ReadHlsDiskCacheLimitBytes();
        private readonly object _HlsDiskLock = new object();
        private bool _HlsDiskInitialized;

        // 无敏感遥测：仅计数/时长，不含 token/源路径；供 /api/hls/stats 汇总。
        private long _HlsStatSegmentRequests, _HlsStatMemHits, _HlsStatDiskHits, _HlsStatMisses;
        private long _HlsStatInitRequests;
        private long _HlsStatTranscodesStarted, _HlsStatWaiterCanceled, _HlsStatCanceled;
        private long _HlsStatFailed, _HlsStatQueueTimeouts, _HlsStatTotalTimeouts;
        private long _HlsStatAv1NvencOk, _HlsStatAv1Failures, _HlsStatAv1Requests, _HlsStatAv1MemHits, _HlsStatAv1DiskHits, _HlsStatAv1Misses;
        private long _HlsStatAv1TranscodesStarted, _HlsStatAv1WaiterCanceled, _HlsStatAv1Canceled;
        private long _HlsStatAv1Failed, _HlsStatAv1TotalTimeouts, _HlsStatAv1InitRequests;
        private long _HlsStatQueueWaitMsTotal, _HlsStatQueueWaitMsMax, _HlsStatQueueWaitCount;
        private long _HlsStatEncodeMsTotal, _HlsStatEncodeMsMax, _HlsStatEncodeCount;
        private long _HlsStatEncNvenc, _HlsStatEncX264, _HlsStatFallbacks, _HlsStatOutputBytes;
        private long _HlsStatDiskWrites, _HlsStatDiskEvictions, _HlsStatDiskErrors;
        private int _HlsStatQueueWaiters, _HlsStatActiveEncodes;

        private static long ReadHlsDiskCacheLimitBytes()
        {
            const long fallback = HlsDiskCacheDefaultBytes;
            try {
                // ReelIsle_HLS_DISK_CACHE_BYTES 优先，旧 Jvedio_HLS_DISK_CACHE_BYTES 回退
                string raw = GetEnvCompat("ReelIsle_HLS_DISK_CACHE_BYTES");
                long value;
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                    return Math.Max(1L * 1024 * 1024, Math.Min(1024L * 1024 * 1024 * 1024, value));
            } catch { }
            return fallback;
        }

        private static string HlsSha256Hex(string text)
        {
            using (var sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static void HlsUpdateMax(ref long target, long value)
        {
            while (true) {
                long current = Interlocked.Read(ref target);
                if (value <= current)
                    return;
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                    return;
            }
        }

        private static bool IsValidHlsTsBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 188 || bytes.Length % 188 != 0)
                return false;
            if (bytes[0] != 0x47)
                return false;
            return bytes.Length < 189 || bytes[188] == 0x47;
        }

        private void EnsureHlsDiskCacheInitializedLocked()
        {
            if (_HlsDiskInitialized)
                return;
            _HlsDiskInitialized = true;
            try {
                Directory.CreateDirectory(HlsDiskCacheDir);
                foreach (string pattern in new[] { "*.tmp", "*.part" }) {
                    foreach (string temp in Directory.GetFiles(HlsDiskCacheDir, pattern)) {
                        try { File.Delete(temp); } catch { }
                    }
                }
                EnforceHlsDiskQuotaLocked();
            } catch {
                // 磁盘二级缓存纯优化：目录不可用/权限不足完全忽略，不影响内存与转码。
            }
        }

        private void EnforceHlsDiskQuotaLocked()
        {
            try {
                var files = new List<FileInfo>();
                long total = 0;
                var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var quotaFiles = new List<string>();
                foreach (string pattern in new[] { "*.ts", "*.m4s", "*.mp4" })
                    foreach (string file in Directory.GetFiles(HlsDiskCacheDir, pattern))
                        if (seenFiles.Add(file)) quotaFiles.Add(file);
                foreach (string file in quotaFiles) {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                        continue;
                    if (info.Length <= 0) {
                        try { info.Delete(); } catch { }
                        continue;
                    }
                    total += info.Length;
                    files.Add(info);
                }
                if (total <= _HlsDiskCacheLimitBytes)
                    return;
                files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (FileInfo info in files) {
                    if (total <= _HlsDiskCacheLimitBytes)
                        break;
                    long length = info.Length;
                    try {
                        info.Delete();
                        total -= length;
                        Interlocked.Increment(ref _HlsStatDiskEvictions);
                    } catch { }
                }
            } catch { }
        }

        private bool TryGetHlsDiskSegment(string key, out byte[] bytes)
        {
            return TryGetHlsDiskEntry(key, ".ts", 0, out bytes);
        }

        /// <summary>kind: 0=H264 MPEG-TS, 1=AV1 fMP4 init, 2=AV1 fMP4 moof+mdat。</summary>
        private bool TryGetHlsDiskEntry(string key, string extension, int kind, out byte[] bytes)
        {
            bytes = null;
            string file = null;
            try {
                lock (_HlsDiskLock) {
                    EnsureHlsDiskCacheInitializedLocked();
                    file = Path.Combine(HlsDiskCacheDir, HlsSha256Hex(key) + extension);
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length <= 0 || info.Length > HlsMaxOutputBytes)
                        return false;
                    bytes = File.ReadAllBytes(file);
                    bool valid;
                    if (kind == 0) {
                        valid = IsValidHlsTsBytes(bytes);
                    } else {
                        string verifyError;
                        valid = kind == 1 ? IsValidAv1InitBytes(bytes, out verifyError)
                            : IsValidAv1MediaBytes(bytes, out verifyError);
                    }
                    if (!valid) {
                        try { info.Delete(); } catch { }
                        bytes = null;
                        return false;
                    }
                    try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch { }
                    return true;
                }
            } catch {
                Interlocked.Increment(ref _HlsStatDiskErrors);
                bytes = null;
                return false;
            }
        }

        private void PutHlsDiskSegment(string key, byte[] bytes)
        {
            PutHlsDiskEntry(key, bytes, ".ts");
        }

        private void PutHlsDiskEntry(string key, byte[] bytes, string extension)
        {
            if (bytes == null || bytes.Length <= 0 || bytes.Length > HlsMaxOutputBytes)
                return;
            string temp = null;
            try {
                lock (_HlsDiskLock) {
                    EnsureHlsDiskCacheInitializedLocked();
                    string file = Path.Combine(HlsDiskCacheDir, HlsSha256Hex(key) + extension);
                    temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(temp, bytes);
                    try { File.SetLastWriteTimeUtc(temp, DateTime.UtcNow); } catch { }
                    if (File.Exists(file))
                        File.Delete(file);
                    File.Move(temp, file);
                    temp = null;
                    Interlocked.Increment(ref _HlsStatDiskWrites);
                    EnforceHlsDiskQuotaLocked();
                }
            } catch {
                Interlocked.Increment(ref _HlsStatDiskErrors);
                if (temp != null) {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
        }

        private sealed class HlsProfile
        {
            public readonly string Key;
            public readonly string Label;
            public readonly int Height;           // 目标短边（档位按短边归档，横竖屏通用）
            public readonly int BitrateKbps;
            public readonly int MinSourceKbps;

            public HlsProfile(string key, string label, int shortSide,
                int bitrateKbps, int minSourceKbps)
            {
                Key = key;
                Label = label;
                Height = shortSide;
                BitrateKbps = bitrateKbps;
                MinSourceKbps = minSourceKbps;
            }
        }

        private sealed class HlsRenditionSpec
        {
            public string Key;
            public string Label;
            public int Width;
            public int Height;
            public int BitrateKbps;
            public bool IsCompat;
            public string Codec = "h264";
            public string Tier;
            public string FallbackKey;
            public bool IsAv1 { get { return Codec == "av1"; } }
        }

        private sealed class HlsProbeResult
        {
            public bool Success;
            public string Identity;
            public int Width;            // 旋转后的编码宽高（内部探测口径）
            public int Height;
            public double DisplayAspect;
            public int DisplayWidth;     // 对外统一口径：按 SAR/旋转折算的方形像素显示宽高（偶数）
            public int DisplayHeight;
            public double DurationSeconds;
            public int BitrateKbps;
            public double RFrameRate;
            public double AvgFrameRate;
            public bool Irregular;
            public int FpsNum = 30000;
            public int FpsDen = 1001;
            public bool HasAudio;
            // 供 faststart 无损缓存做全轨资格判定（不解码、不重编码）：
            public int VideoCount, AudioCount, SubtitleCount, DataCount, AttachmentCount, ChapterCount;
            public string TrackSignature = string.Empty; // 按源流顺序拼接的 codec_type 列表
            public DateTime FailedAtUtc;

            public static HlsProbeResult Fail(string identity)
            {
                return new HlsProbeResult {
                    Success = false,
                    Identity = identity,
                    FailedAtUtc = DateTime.UtcNow
                };
            }
        }

        private sealed class HlsProbeCacheEntry
        {
            public string Identity;
            public HlsProbeResult Result;
        }

        private sealed class HlsProbeInflight
        {
            public string Key;
            public Task<HlsProbeResult> Task;
        }

        private sealed class HlsCachedSegment
        {
            public byte[] Bytes;
            public LinkedListNode<string> Node;
            public DateTime CachedUtc;
        }

        /// <summary>
        /// 同一段的共享转码任务：每个请求只是等待者；共享 Cts 不绑定某个请求，
        /// 只有最后一个等待者取消/离开或服务停机才取消它。
        /// </summary>
        private sealed class HlsInflightSegment
        {
            public string Key;
            public Task<byte[]> Task;
            public CancellationTokenSource Cts;
            public int Waiters;
            public bool Finished;
        }

        private sealed class HlsStdoutCapture
        {
            public byte[] Data;
            public bool Overflow;
        }

        private sealed class HlsProcessOutcome
        {
            public bool Success;
            public byte[] Output;
            public string ErrorText;
            public bool Canceled;
            public bool TimedOut;
            public bool Overflow;
        }

        private sealed class HlsSegmentTimeoutException : TimeoutException
        {
            public HlsSegmentTimeoutException() : base("segment total deadline exceeded") { }
        }

        /// <summary>
        /// 读取源文件大小/修改时间作为探测与段缓存的身份；源被替换后自动重新探测/转码。
        /// </summary>
        private static string GetHlsSourceIdentity(string path)
        {
            try {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return null;
                return path.ToLowerInvariant() + "|"
                    + info.Length.ToString(CultureInfo.InvariantCulture) + "|"
                    + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            } catch {
                return null;
            }
        }

        private HlsProbeResult GetHlsProbe(long dataId, string sourcePath)
        {
            string identity = GetHlsSourceIdentity(sourcePath);
            if (identity == null)
                return null;

            HlsProbeInflight flight = null;
            string flightKey = dataId.ToString(CultureInfo.InvariantCulture) + "|" + identity;

            // 锁只包字典查找/登记：ffprobe 最长 45s（机械盘冷唤醒预算）的 IO 绝不在全局锁内运行。
            lock (_HlsProbeLock) {
                HlsProbeCacheEntry cached;
                if (_HlsProbeCache.TryGetValue(dataId, out cached) && cached.Identity == identity) {
                    if (cached.Result.Success)
                        return cached.Result;
                    // 探测失败短时负缓存，避免列表/详情高频请求反复拉起 ffprobe；到期后重试。
                    if ((DateTime.UtcNow - cached.Result.FailedAtUtc).TotalSeconds < 10)
                        return cached.Result;
                }

                if (!_HlsProbeInflight.TryGetValue(flightKey, out flight)) {
                    flight = new HlsProbeInflight { Key = flightKey };
                    _HlsProbeInflight[flightKey] = flight;
                    // 同 dataId/源身份只跑一个 ffprobe；不同 dataId/源各有 flight，互不阻塞。
                    flight.Task = Task.Run(() => RunHlsProbeFlight(dataId, sourcePath, identity, flight));
                }
            }
            return flight.Task.GetAwaiter().GetResult();
        }

        private HlsProbeResult RunHlsProbeFlight(long dataId, string sourcePath, string identity,
            HlsProbeInflight flight)
        {
            HlsProbeResult result;
            try {
                result = ProbeHlsSource(sourcePath, identity);
            } catch (Exception ex) {
                App.Logger?.Warn($"LAN 播放探测异常 DataID={dataId}: {ex.Message}");
                result = null;
            }
            if (result == null)
                result = HlsProbeResult.Fail(identity);

            lock (_HlsProbeLock) {
                if (_HlsProbeCache.Count >= 512) {
                    var stale = new List<long>();
                    foreach (var pair in _HlsProbeCache) {
                        if (!pair.Value.Result.Success
                            || (DateTime.UtcNow - pair.Value.Result.FailedAtUtc).TotalMinutes > 2)
                            stale.Add(pair.Key);
                    }
                    if (stale.Count == 0)
                        _HlsProbeCache.Clear();
                    else
                        foreach (long key in stale)
                            _HlsProbeCache.Remove(key);
                }

                _HlsProbeCache[dataId] = new HlsProbeCacheEntry {
                    Identity = identity,
                    Result = result
                };
                HlsProbeInflight current;
                if (_HlsProbeInflight.TryGetValue(flight.Key, out current)
                    && object.ReferenceEquals(current, flight)) {
                    _HlsProbeInflight.Remove(flight.Key);
                }
            }
            return result;
        }

        private sealed class HlsFfmpegCapability
        {
            public bool Valid;
            public string Reason;
        }

        private static readonly object HlsFfmpegResolverLock = new object();
        private static readonly Dictionary<string, HlsFfmpegCapability> HlsFfmpegCapabilityCache =
            new Dictionary<string, HlsFfmpegCapability>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> HlsFfmpegLoggedCandidates =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static string _HlsLastSelectionLog;

        private static string HlsEnvOrFolder(string envName, Environment.SpecialFolder fallback)
        {
            try {
                string env = Environment.GetEnvironmentVariable(envName);
                if (!string.IsNullOrWhiteSpace(env))
                    return env.Trim();
            } catch { }
            try {
                return Environment.GetFolderPath(fallback);
            } catch {
                return null;
            }
        }

        /// <summary>
        /// HLS 专用 ffmpeg 解析：环境变量 ReelIsle_HLS_FFMPEG（旧名 Jvedio_HLS_FFMPEG 兼容回退）/ 旧配置 / PATH / 常见现代安装目录，
        /// 每个候选都实际跑一次轻量编码，验证 -fps_mode、fps/scale 滤镜、libx264 与关键帧参数。
        /// 绝不因旧配置存在就盲信它；不改动截图/下载使用的 ResolveFFmpegPath。
        /// </summary>
        private static string ResolveHlsFFmpegPath()
        {
            List<string> candidates = BuildHlsFfmpegCandidates();
            string selected = null;
            string selectionLog = null;
            foreach (string candidate in candidates) {
                if (!File.Exists(candidate))
                    continue;
                HlsFfmpegCapability capability = GetHlsFfmpegCapability(candidate);
                if (capability.Valid) {
                    selected = candidate;
                    break;
                }
            }

            lock (HlsFfmpegResolverLock) {
                string message = selected != null
                    ? "LAN HLS ffmpeg: " + selected
                    : "LAN HLS ffmpeg: 无可用现代 ffmpeg（Playback 将为空，原画直出不受影响）";
                if (!string.Equals(_HlsLastSelectionLog, message, StringComparison.Ordinal)) {
                    _HlsLastSelectionLog = message;
                    selectionLog = message;
                }
            }
            if (selectionLog != null)
                App.Logger?.Info(selectionLog);
            return selected;
        }

        private static List<string> BuildHlsFfmpegCandidates()
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            AddHlsCandidate(candidates, seen, GetEnvCompat("ReelIsle_HLS_FFMPEG"));
            try {
                AddHlsCandidate(candidates, seen, ConfigManager.FFmpegConfig?.Path);
            } catch { }

            AddHlsPathCandidates(candidates, seen, "ffmpeg.exe");
            AddHlsKnownCandidates(candidates, seen, "ffmpeg.exe");
            return candidates;
        }

        private static void AddHlsPathCandidates(List<string> candidates, HashSet<string> seen, string exeName)
        {
            string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathVar.Split(Path.PathSeparator)) {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try {
                    AddHlsCandidate(candidates, seen, Path.Combine(dir.Trim(), exeName));
                } catch {
                    // 忽略非法 PATH 段
                }
            }
        }

        private static void AddHlsKnownCandidates(List<string> candidates, HashSet<string> seen, string exeName)
        {
            try {
                AddHlsCandidate(candidates, seen,
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exeName));
            } catch { }

            string local = HlsEnvOrFolder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) {
                try { AddHlsCandidate(candidates, seen, Path.Combine(local, "Microsoft", "WinGet", "Links", exeName)); } catch { }
                try {
                    string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                    if (Directory.Exists(packages)) {
                        string[] packageDirs = Directory.GetDirectories(packages);
                        Array.Sort(packageDirs, StringComparer.OrdinalIgnoreCase);
                        Array.Reverse(packageDirs); // 名称较大的新版优先，能力探测仍会逐个校验
                        foreach (string packageDir in packageDirs) {
                            string packageName = Path.GetFileName(packageDir) ?? string.Empty;
                            if (packageName.IndexOf("ffmpeg", StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                            AddHlsCandidate(candidates, seen, Path.Combine(packageDir, "bin", exeName));
                            string[] versionDirs;
                            try { versionDirs = Directory.GetDirectories(packageDir); } catch { continue; }
                            Array.Sort(versionDirs, StringComparer.OrdinalIgnoreCase);
                            Array.Reverse(versionDirs);
                            foreach (string versionDir in versionDirs)
                                AddHlsCandidate(candidates, seen, Path.Combine(versionDir, "bin", exeName));
                        }
                    }
                } catch { }
            }

            string userProfile = HlsEnvOrFolder("USERPROFILE", Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile)) {
                try { AddHlsCandidate(candidates, seen, Path.Combine(userProfile, "scoop", "shims", exeName)); } catch { }
            }

            string programData = HlsEnvOrFolder("ProgramData", Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData)) {
                try { AddHlsCandidate(candidates, seen, Path.Combine(programData, "chocolatey", "bin", exeName)); } catch { }
            }
        }

        private static void AddHlsCandidate(List<string> candidates, HashSet<string> seen, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            string full;
            try {
                string expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                if (string.IsNullOrWhiteSpace(expanded))
                    return;
                full = Path.GetFullPath(expanded);
            } catch {
                return;
            }
            if (!seen.Add(full))
                return;
            candidates.Add(full);
        }

        private static HlsFfmpegCapability GetHlsFfmpegCapability(string path)
        {
            string key;
            try {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return new HlsFfmpegCapability { Valid = false, Reason = "not found" };
                key = path.ToLowerInvariant() + "|"
                    + info.Length.ToString(CultureInfo.InvariantCulture) + "|"
                    + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            } catch (Exception ex) {
                return new HlsFfmpegCapability { Valid = false, Reason = ex.Message };
            }

            lock (HlsFfmpegResolverLock) {
                HlsFfmpegCapability cached;
                if (HlsFfmpegCapabilityCache.TryGetValue(key, out cached))
                    return cached;

                // 实际编码 0.25s 小样，覆盖 HLS 用到的现代选项（-fps_mode 为 5.1 才引入）。
                string args = "-hide_banner -loglevel error -nostdin -f lavfi "
                    + "-i color=c=black:s=128x72:r=24 -t 0.25 -an "
                    + "-vf setpts=PTS-STARTPTS,fps=30000/1001:round=near,scale=128:72:flags=bicubic,setsar=1 "
                    + "-fps_mode cfr -c:v libx264 -preset veryfast -profile:v high -pix_fmt yuv420p "
                    + "-g 4 -keyint_min 4 -sc_threshold 0 -flags +cgop "
                    + "-force_key_frames expr:eq(t,0) -f null NUL";
                bool ran = false;
                string stdout = string.Empty, stderr = string.Empty;
                try {
                    ran = RunProcessWithTimeout(path, args, 5000, out stdout, out stderr);
                } catch (Exception ex) {
                    stderr = ex.Message;
                }
                var capability = new HlsFfmpegCapability {
                    Valid = ran && string.IsNullOrWhiteSpace(stderr),
                    Reason = ran ? SanitizeHlsLog(stderr) : "capability probe timeout/start failure"
                };

                if (HlsFfmpegCapabilityCache.Count >= 128)
                    HlsFfmpegCapabilityCache.Clear();
                HlsFfmpegCapabilityCache[key] = capability;

                if (HlsFfmpegLoggedCandidates.Add(key)) {
                    if (capability.Valid)
                        App.Logger?.Info("LAN HLS ffmpeg candidate ok: " + path);
                    else
                        App.Logger?.Warn("LAN HLS 跳过不兼容 ffmpeg：" + path + "（" + capability.Reason + "）");
                }
                return capability;
            }
        }

        /// <summary>
        /// HLS 使用的 ffprobe：优先取已选现代 ffmpeg 同目录的 ffprobe.exe，再查 PATH 与常见现代安装目录。
        /// </summary>
        private static string ResolveHlsFFprobePath(string hlsFfmpeg)
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(hlsFfmpeg)) {
                try {
                    string dir = Path.GetDirectoryName(hlsFfmpeg);
                    if (!string.IsNullOrEmpty(dir))
                        AddHlsCandidate(candidates, seen, Path.Combine(dir, "ffprobe.exe"));
                } catch { }
            }
            AddHlsPathCandidates(candidates, seen, "ffprobe.exe");
            AddHlsKnownCandidates(candidates, seen, "ffprobe.exe");
            foreach (string candidate in candidates) {
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private HlsProbeResult ProbeHlsSource(string sourcePath, string identity)
        {
            // HLS 必须使用通过轻量实编码能力探测的现代 ffmpeg；旧配置仅作为候选之一，不是权威。
            string hlsFfmpeg = ResolveHlsFFmpegPath();
            if (string.IsNullOrEmpty(hlsFfmpeg))
                return null;
            string ffprobe = ResolveHlsFFprobePath(hlsFfmpeg);
            if (string.IsNullOrEmpty(ffprobe))
                return null;

            string args = "-v error -print_format json -show_entries "
                + "format=duration,size,bit_rate:stream=index,codec_type,width,height,bit_rate,r_frame_rate,avg_frame_rate,sample_aspect_ratio:stream_side_data=rotation:chapter=start_time "
                + "-i " + QuoteProcessArgument(sourcePath);
            string stdout, stderr;
            if (!RunProcessWithTimeout(ffprobe, args, HlsProbeTimeoutMs, out stdout, out stderr)
                || string.IsNullOrWhiteSpace(stdout))
                return null;

            JObject root;
            try {
                root = JObject.Parse(stdout);
            } catch {
                return null;
            }

            JObject format = root["format"] as JObject;
            JArray streams = root["streams"] as JArray;
            if (format == null || streams == null)
                return null;

            double duration = ParseHlsDouble(format["duration"]);
            if (double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0 || duration > 86400)
                return null;

            JObject video = null;
            bool hasAudio = false;
            int videoCount = 0, audioCount = 0, subtitleCount = 0, dataCount = 0, attachmentCount = 0;
            var trackTypes = new List<string>();
            foreach (JToken token in streams) {
                var stream = token as JObject;
                if (stream == null)
                    continue;
                string type = (Convert.ToString(stream["codec_type"], CultureInfo.InvariantCulture) ?? string.Empty)
                    .Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(type))
                    trackTypes.Add(type);
                if (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase)) {
                    videoCount++;
                    if (video == null)
                        video = stream;
                } else if (string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase)) {
                    audioCount++;
                    hasAudio = true;
                } else if (string.Equals(type, "subtitle", StringComparison.OrdinalIgnoreCase)) {
                    subtitleCount++;
                } else if (string.Equals(type, "data", StringComparison.OrdinalIgnoreCase)) {
                    dataCount++;
                } else if (string.Equals(type, "attachment", StringComparison.OrdinalIgnoreCase)) {
                    attachmentCount++;
                }
            }
            if (video == null)
                return null;
            var chapters = root["chapters"] as JArray;
            int chapterCount = chapters != null ? chapters.Count : 0;

            int width = ParseHlsInt(video["width"]);
            int height = ParseHlsInt(video["height"]);
            if (width <= 0 || height <= 0)
                return null;

            long probeSize = 0;
            long.TryParse(Convert.ToString(format["size"], CultureInfo.InvariantCulture),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out probeSize);
            if (probeSize <= 0) {
                try { probeSize = new FileInfo(sourcePath).Length; } catch { probeSize = 0; }
            }

            double bitrate = ParseHlsDouble(format["bit_rate"]);
            if ((double.IsNaN(bitrate) || bitrate <= 0) && probeSize > 0)
                bitrate = probeSize * 8.0 / duration;
            if (double.IsNaN(bitrate) || double.IsInfinity(bitrate) || bitrate <= 0)
                return null;

            double sarNum = 1, sarDen = 1;
            string sarText = Convert.ToString(video["sample_aspect_ratio"], CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(sarText)) {
                string[] sarParts = sarText.Split(':');
                double parsedNum, parsedDen;
                if (sarParts.Length == 2
                    && double.TryParse(sarParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedNum)
                    && double.TryParse(sarParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDen)
                    && parsedNum > 0 && parsedDen > 0) {
                    sarNum = parsedNum;
                    sarDen = parsedDen;
                }
            }

            int rotation = 0;
            JArray sideData = video["side_data_list"] as JArray;
            if (sideData != null) {
                foreach (JToken token in sideData) {
                    var side = token as JObject;
                    if (side == null)
                        continue;
                    JToken rotToken = side["rotation"];
                    if (rotToken != null) {
                        int parsedRotation;
                        if (int.TryParse(Convert.ToString(rotToken, CultureInfo.InvariantCulture),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedRotation)) {
                            rotation = parsedRotation;
                            break;
                        }
                    }
                }
            }
            if (rotation == 0) {
                JObject tags = video["tags"] as JObject;
                if (tags != null) {
                    JToken rotateTag = tags["rotate"];
                    int parsedRotation;
                    if (rotateTag != null
                        && int.TryParse(Convert.ToString(rotateTag, CultureInfo.InvariantCulture),
                            NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedRotation))
                        rotation = parsedRotation;
                }
            }
            rotation = ((rotation % 360) + 360) % 360;

            double aspect = (double)width * sarNum / (sarDen * height);
            if (rotation == 90 || rotation == 270) {
                int swapped = width;
                width = height;
                height = swapped;
                aspect = 1.0 / aspect;
            }
            if (double.IsNaN(aspect) || double.IsInfinity(aspect) || aspect <= 0)
                aspect = (double)width / height;

            // SAR 非 1:1 或带旋转时，对外尺寸统一为方形像素显示口径：
            // 高度向下取偶（不放大），宽度按显示 DAR 计算并取偶；转码 scale 也用同一组宽高。
            int displayHeight = EvenFloor(height);
            int displayWidth = HlsWidthForAspect(aspect, displayHeight);

            long avgNum, avgDen, rNum, rDen;
            ParseHlsRational(Convert.ToString(video["avg_frame_rate"], CultureInfo.InvariantCulture), out avgNum, out avgDen);
            ParseHlsRational(Convert.ToString(video["r_frame_rate"], CultureInfo.InvariantCulture), out rNum, out rDen);
            double avgRate = avgDen > 0 ? (double)avgNum / avgDen : 0;
            double rRate = rDen > 0 ? (double)rNum / rDen : 0;
            bool irregular = rRate > 0 && avgRate > 0 && Math.Abs(avgRate - rRate) / rRate > 0.02;

            int fpsNum, fpsDen;
            ChooseHlsFps(avgRate, rRate, avgNum, avgDen, rNum, rDen, out fpsNum, out fpsDen);

            int kbps = (int)Math.Round(bitrate / 1000.0, MidpointRounding.AwayFromZero);
            if (kbps <= 0)
                kbps = 1;

            return new HlsProbeResult {
                Success = true,
                Identity = identity,
                Width = width,
                Height = height,
                DisplayAspect = aspect,
                DisplayWidth = displayWidth,
                DisplayHeight = displayHeight,
                DurationSeconds = duration,
                BitrateKbps = kbps,
                AvgFrameRate = avgRate,
                RFrameRate = rRate,
                Irregular = irregular,
                FpsNum = fpsNum,
                FpsDen = fpsDen,
                HasAudio = hasAudio,
                VideoCount = videoCount,
                AudioCount = audioCount,
                SubtitleCount = subtitleCount,
                DataCount = dataCount,
                AttachmentCount = attachmentCount,
                ChapterCount = chapterCount,
                TrackSignature = string.Join(",", trackTypes.ToArray())
            };
        }

        /// <summary>
        /// faststart 无损缓存只接受“恰好 1 视频 + 0/1 音频（且顺序 video[,audio]）、
        /// 无字幕/数据/附件/章节”的简单容器；其它源继续 /stream 原画直出全部轨道，绝不缓存。
        /// </summary>
        private static bool IsFaststartTrackLayoutEligible(HlsProbeResult probe)
        {
            if (probe == null || !probe.Success)
                return false;
            if (probe.VideoCount != 1 || probe.AudioCount > 1
                || probe.SubtitleCount != 0 || probe.DataCount != 0
                || probe.AttachmentCount != 0 || probe.ChapterCount != 0)
                return false;
            return probe.TrackSignature == "video" || probe.TrackSignature == "video,audio";
        }

        private static double ParseHlsDouble(JToken token)
        {
            if (token == null)
                return 0;
            string raw = Convert.ToString(token, CultureInfo.InvariantCulture);
            double value;
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return 0;
            return value;
        }

        private static int ParseHlsInt(JToken token)
        {
            if (token == null)
                return 0;
            int value;
            if (!int.TryParse(Convert.ToString(token, CultureInfo.InvariantCulture),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return 0;
            return value;
        }

        private static void ParseHlsRational(string raw, out long numerator, out long denominator)
        {
            numerator = 0;
            denominator = 0;
            if (string.IsNullOrWhiteSpace(raw))
                return;
            string[] parts = raw.Trim().Split('/');
            long n, d = 1;
            if (parts.Length < 1 || parts.Length > 2)
                return;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                return;
            if (parts.Length == 2
                && !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out d))
                return;
            if (n <= 0 || d <= 0)
                return;
            numerator = n;
            denominator = d;
        }

        /// <summary>
        /// 所有转码输出都走恒定帧率：优先吸附到常见广播帧率，避免保留源片的 VFR 间隔。
        /// </summary>
        private static void ChooseHlsFps(double avgRate, double rRate,
            long avgNum, long avgDen, long rNum, long rDen, out int fpsNum, out int fpsDen)
        {
            double prefer = (avgRate >= 1 && avgRate <= 120) ? avgRate
                : ((rRate >= 1 && rRate <= 120) ? rRate : 0);
            if (prefer > 0) {
                int[,] standard = new int[,] {
                    { 24000, 1001 }, { 24, 1 }, { 25, 1 }, { 30000, 1001 }, { 30, 1 },
                    { 48000, 1001 }, { 48, 1 }, { 50, 1 }, { 60000, 1001 }, { 60, 1 }, { 120, 1 }
                };
                double bestDiff = double.MaxValue;
                int bestNum = 0, bestDen = 0;
                for (int i = 0; i < standard.GetLength(0); i++) {
                    double candidate = (double)standard[i, 0] / standard[i, 1];
                    double diff = Math.Abs(prefer - candidate) / candidate;
                    if (diff < bestDiff) {
                        bestDiff = diff;
                        bestNum = standard[i, 0];
                        bestDen = standard[i, 1];
                    }
                }
                if (bestNum > 0 && bestDiff <= 0.06) {
                    fpsNum = bestNum;
                    fpsDen = bestDen;
                    return;
                }
            }

            // 非标准帧率：沿用探测到的精确有理数，保持时长/音画同步。
            if (avgRate >= 1 && avgRate <= 120
                && avgNum > 0 && avgDen > 0 && avgNum <= int.MaxValue && avgDen <= int.MaxValue) {
                fpsNum = (int)avgNum;
                fpsDen = (int)avgDen;
                return;
            }
            if (rRate >= 1 && rRate <= 120
                && rNum > 0 && rDen > 0 && rNum <= int.MaxValue && rDen <= int.MaxValue) {
                fpsNum = (int)rNum;
                fpsDen = (int)rDen;
                return;
            }
            fpsNum = 30000;
            fpsDen = 1001;
        }

        private static int EvenFloor(int value)
        {
            if (value <= 2)
                return 2;
            return value - (value & 1);
        }

        private static int HlsWidthForAspect(double aspect, int height)
        {
            int width = (int)Math.Round(aspect * height / 2.0, MidpointRounding.AwayFromZero) * 2;
            return Math.Max(2, width);
        }

        /// <summary>
        /// 按显示方向/短边归一化普通档位：竖屏短边是宽（720→720×1280、480→480×854），
        /// 横屏短边是高（720→1280×720），等比例且不放大；方形按横屏分支处理。
        /// </summary>
        private static void GetHlsTargetDimensions(HlsProbeResult probe, int targetShortSide,
            out int width, out int height)
        {
            if (probe.DisplayWidth < probe.DisplayHeight) {
                width = EvenFloor(targetShortSide);
                height = Math.Max(width, HlsWidthForAspect(
                    (double)probe.DisplayHeight / probe.DisplayWidth, width));
            } else {
                height = EvenFloor(targetShortSide);
                width = HlsWidthForAspect(probe.DisplayAspect, height);
            }
        }

        /// <summary>
        /// 按画质从高到低生成白名单档位。普通档位仅要求源显示短边达到档位、源码率足够，
        /// 按显示 DAR 等比输出（4:3/3:2/方形不会被长边门槛误删）；irregular 且源显示
        /// 长边≤1920、短边≤1080（横竖屏等价）时，首位追加 compat。
        /// </summary>
        private List<HlsRenditionSpec> BuildHlsRenditions(HlsProbeResult probe)
        {
            var list = new List<HlsRenditionSpec>();
            if (probe == null || !probe.Success)
                return list;

            int longSide = Math.Max(probe.DisplayWidth, probe.DisplayHeight);
            int shortSide = Math.Min(probe.DisplayWidth, probe.DisplayHeight);

            // 全部档位规则统一按显示口径的短边/长边判断；compat 与 Playback 的源显示宽高完全一致。
            bool addCompat = probe.Irregular && longSide <= 1920 && shortSide <= 1080;
            if (addCompat) {
                int bitrate = Math.Min(HlsMaxCompatBitrateKbps,
                    Math.Max(8000, (int)Math.Round(probe.BitrateKbps * 1.25, MidpointRounding.AwayFromZero)));
                list.Add(new HlsRenditionSpec {
                    Key = "compat",
                    Label = "兼容",
                    Width = probe.DisplayWidth,
                    Height = probe.DisplayHeight,
                    BitrateKbps = bitrate,
                    IsCompat = true,
                    Codec = "h264",
                    Tier = "compat"
                });
            }

            foreach (HlsProfile profile in HlsProfiles) {
                if (shortSide < profile.Height || probe.BitrateKbps < profile.MinSourceKbps)
                    continue;
                int width, height;
                GetHlsTargetDimensions(probe, profile.Height, out width, out height);
                list.Add(new HlsRenditionSpec {
                    Key = profile.Key,
                    Label = profile.Label,
                    Width = width,
                    Height = height,
                    BitrateKbps = profile.BitrateKbps,
                    IsCompat = false,
                    Codec = "h264",
                    Tier = profile.Key
                });
            }
            int h264Count = list.Count;
            // AV1 fMP4 的 tfdt 仅带固定段槽（无视频帧间隙依据）：只对非不规则 CFR 源追加；
            // 任何 Irregular/VFR 源（含现有 H264 compat 档）一律只保留 H264/TS，绝不广告或生成 AV1。
            if (h264Count > 0 && !probe.Irregular && IsAv1HlsAvailable()) {
                for (int i = 0; i < h264Count; i++) {
                    HlsRenditionSpec baseSpec = list[i];
                    int av1Bitrate;
                    if (baseSpec.Tier == "1080p")
                        av1Bitrate = 6500;
                    else if (baseSpec.Tier == "720p")
                        av1Bitrate = 2400;
                    else if (baseSpec.Tier == "480p")
                        av1Bitrate = 1000;
                    else
                        av1Bitrate = Math.Max(6000, Math.Min(10000, probe.BitrateKbps));
                    list.Add(new HlsRenditionSpec {
                        Key = baseSpec.Key + "-av1",
                        Label = baseSpec.Label + " · AV1",
                        Width = baseSpec.Width,
                        Height = baseSpec.Height,
                        BitrateKbps = av1Bitrate,
                        IsCompat = baseSpec.IsCompat,
                        Codec = "av1",
                        Tier = baseSpec.Tier,
                        FallbackKey = baseSpec.Key
                    });
                }
            }
            return list;
        }

        /// <summary>
        /// 详情页 Playback 字段。探测失败返回 null；任何异常都不能影响 /stream 原画。
        /// </summary>
        private JObject BuildHlsPlaybackDto(long dataId, HlsProbeResult probe)
        {
            if (probe == null || !probe.Success)
                return null;

            List<HlsRenditionSpec> specs = BuildHlsRenditions(probe);
            bool hasCompat = specs.Count > 0 && specs[0].IsCompat;
            string warning = string.Empty;
            if (probe.Irregular) {
                warning = hasCompat
                    ? "源片帧间隔不规则，原画若卡顿可切换兼容档"
                    : "源片帧间隔不规则，原画若卡顿可切换较低画质档";
            }
            var renditions = new List<object>(specs.Count);
            foreach (HlsRenditionSpec spec in specs) {
                renditions.Add(new {
                    Key = spec.Key,
                    Label = spec.Label,
                    Width = spec.Width,
                    Height = spec.Height,
                    BitrateKbps = spec.BitrateKbps,
                    PlaylistUrl = $"/hls/{dataId.ToString(CultureInfo.InvariantCulture)}/{spec.Key}/playlist.m3u8",
                    Codec = spec.Codec,
                    Tier = spec.Tier,
                    FallbackKey = spec.FallbackKey
                });
            }
            return new JObject {
                ["Width"] = probe.DisplayWidth,
                ["Height"] = probe.DisplayHeight,
                ["BitrateKbps"] = probe.BitrateKbps,
                ["Warning"] = warning,
                ["Renditions"] = JArray.FromObject(renditions)
            };
        }

        private static string QuoteProcessArgument(string value)
        {
            if (value == null)
                value = string.Empty;
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in value) {
                if (c == '\\') {
                    backslashes++;
                } else if (c == '"') {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                } else {
                    if (backslashes > 0) {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string SanitizeHlsLog(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            string oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (oneLine.Length > 320)
                oneLine = oneLine.Substring(0, 320);
            return oneLine;
        }

        private static int EnsureHlsEncoder(string ffmpeg)
        {
            DateTime now = DateTime.UtcNow;
            lock (HlsEncoderLock) {
                if (_HlsEncoderChoice == 1) {
                    // 已确认 NVENC 可用；后续失败会通过冷却切到 libx264，而不是在这里等待。
                    return 1;
                }
                if (_HlsNvencCooldownUntilUtc > now) {
                    // 冷却期内直接使用 libx264；到期后的首个调用在锁内单飞重新探测。
                    _HlsEncoderChoice = 2;
                    return 2;
                }

                // 必须实际编码一次，不能只看 -encoders 列表。每次冷却到期允许单飞重探。
                string args = "-hide_banner -loglevel error -nostdin -f lavfi -i color=c=black:s=256x144:r=24 "
                    + "-t 0.25 -an -c:v h264_nvenc -preset p4 -rc vbr -b:v 300k -maxrate 300k -f null NUL";
                bool ok = false;
                string stdout = string.Empty, stderr = string.Empty;
                try {
                    bool ran = RunProcessWithTimeout(ffmpeg, args, 5000, out stdout, out stderr);
                    ok = ran && string.IsNullOrWhiteSpace(stderr);
                } catch (Exception ex) {
                    stderr = ex.Message;
                }
                if (ok) {
                    _HlsEncoderChoice = 1;
                    _HlsNvencCooldownUntilUtc = DateTime.MinValue;
                    App.Logger?.Info("LAN HLS encoder: h264_nvenc (probe encode ok)");
                } else {
                    _HlsEncoderChoice = 2;
                    _HlsNvencCooldownUntilUtc = now.AddSeconds(HlsNvencCooldownSeconds);
                    App.Logger?.Warn("LAN HLS encoder: libx264 (h264_nvenc probe failed, cooldown="
                        + HlsNvencCooldownSeconds.ToString(CultureInfo.InvariantCulture)
                        + "s: " + SanitizeHlsLog(stderr) + ")");
                }
                return _HlsEncoderChoice;
            }
        }

        /// <summary>
        /// 仅编码器瞬时失败（非取消/非超时/非输出超限）调用：切 libx264 并进入有界冷却；
        /// 冷却到期后下一次 EnsureHlsEncoder 单飞重探，成功即可恢复 NVENC。
        /// </summary>
        private static void CooldownHlsNvenc(string reason)
        {
            lock (HlsEncoderLock) {
                _HlsEncoderChoice = 2;
                _HlsNvencCooldownUntilUtc = DateTime.UtcNow.AddSeconds(HlsNvencCooldownSeconds);
                App.Logger?.Warn("LAN HLS NVENC 暂时降级 libx264，cool-down="
                    + HlsNvencCooldownSeconds.ToString(CultureInfo.InvariantCulture)
                    + "s reason=" + SanitizeHlsLog(reason));
            }
        }

        private static bool ProbeAv1NvencCapability(string ffmpeg)
        {
            try {
                string args = "-hide_banner -loglevel error -nostdin -f lavfi -i color=c=black:s=256x144:r=24 "
                    + "-t 0.25 -an -c:v av1_nvenc -preset p4 -rc vbr -b:v 300k -maxrate 300k -f null NUL";
                string stdout = string.Empty, stderr = string.Empty;
                bool ran = RunProcessWithTimeout(ffmpeg, args, HlsProbeTimeoutMs, out stdout, out stderr);
                return ran && string.IsNullOrWhiteSpace(stderr);
            } catch {
                return false;
            }
        }

        /// <summary>全局单飞实编码探测 av1_nvenc；失败永远不广告 AV1，不接触任何源文件。</summary>
        private static bool IsAv1HlsAvailable()
        {
            Task<bool> task = null;
            lock (HlsAv1Lock) {
                if (DateTime.UtcNow < _HlsAv1CooldownUntilUtc)
                    return false;
                if (_HlsAv1CapabilityProbed)
                    return _HlsAv1CapabilityAvailable;
                if (_HlsAv1ProbeTask == null) {
                    string ffmpeg = ResolveHlsFFmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg)) {
                        _HlsAv1CapabilityProbed = true;
                        _HlsAv1CapabilityAvailable = false;
                        return false;
                    }
                    _HlsAv1ProbeTask = Task.Run(() => ProbeAv1NvencCapability(ffmpeg));
                }
                task = _HlsAv1ProbeTask;
            }
            bool ok = false;
            try { ok = task.GetAwaiter().GetResult(); } catch { ok = false; }
            lock (HlsAv1Lock) {
                if (object.ReferenceEquals(_HlsAv1ProbeTask, task)) {
                    _HlsAv1ProbeTask = null;
                    _HlsAv1CapabilityProbed = true;
                    _HlsAv1CapabilityAvailable = ok;
                    if (ok) {
                        _HlsAv1CooldownUntilUtc = DateTime.MinValue;
                        App.Logger?.Info("LAN HLS AV1: av1_nvenc available (probe encode ok)");
                    } else {
                        App.Logger?.Warn("LAN HLS AV1: unavailable (av1_nvenc probe failed)");
                    }
                }
                if (DateTime.UtcNow < _HlsAv1CooldownUntilUtc)
                    return false;
                return _HlsAv1CapabilityAvailable;
            }
        }

        private void MarkAv1RuntimeFailure(string reason)
        {
            lock (HlsAv1Lock) {
                _HlsAv1CooldownUntilUtc = DateTime.UtcNow.AddSeconds(HlsAv1CooldownSeconds);
                _HlsAv1CapabilityProbed = false;
                _HlsAv1CapabilityAvailable = false;
                Interlocked.Increment(ref _HlsStatAv1Failures);
                App.Logger?.Warn("LAN HLS AV1 暂时不可用，cool-down="
                    + HlsAv1CooldownSeconds.ToString(CultureInfo.InvariantCulture)
                    + "s reason=" + SanitizeHlsLog(reason));
            }
        }

        private static void GetAv1Status(out bool available, out bool known, out long cooldownRemaining)
        {
            lock (HlsAv1Lock) {
                cooldownRemaining = Math.Max(0,
                    (long)Math.Ceiling((_HlsAv1CooldownUntilUtc - DateTime.UtcNow).TotalSeconds));
                known = _HlsAv1CapabilityProbed;
                available = _HlsAv1CapabilityAvailable && cooldownRemaining <= 0;
            }
        }

        private static string BuildHlsFfmpegArgs(string sourcePath, HlsProbeResult probe,
            HlsRenditionSpec spec, double start, double encodeDuration, int encoder)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            double fps = (double)probe.FpsNum / probe.FpsDen;
            int gop = Math.Max(1, (int)Math.Round(fps * HlsSegmentSeconds, MidpointRounding.AwayFromZero));
            string gopText = gop.ToString(inv);
            string bitrate = spec.BitrateKbps.ToString(inv) + "k";
            string maxrate = bitrate;
            string bufsize = (spec.BitrateKbps * 2).ToString(inv) + "k";
            // 不重置视频/音频时间轴：输入 -ss 后 ffmpeg 留下的真实相对 PTS 必须保留
            // （跨段帧间隙的首帧晚到、源音轨晚起/跨轨偏移都靠它）。显式 fps 滤镜负责 CFR，
            // 后面用 -fps_mode passthrough 防止 CLI 再次按 0 起点做 CFR 重定时把首帧提前。
            string filter = "fps=" + probe.FpsNum.ToString(inv) + "/" + probe.FpsDen.ToString(inv)
                + ":round=near,scale=" + spec.Width.ToString(inv) + ":" + spec.Height.ToString(inv)
                + ":flags=bicubic,setsar=1";

            var args = new StringBuilder(640);
            args.Append("-hide_banner -loglevel error -nostdin -ss ")
                .Append(start.ToString("0.000000", inv))
                .Append(" -i ").Append(QuoteProcessArgument(sourcePath))
                .Append(" -t ").Append(encodeDuration.ToString("0.000000", inv))
                .Append(" -map 0:v:0");
            if (probe.HasAudio)
                args.Append(" -map 0:a:0?");
            args.Append(" -sn -dn -vf ").Append(filter)
                .Append(" -fps_mode passthrough ");

            if (encoder == 1) {
                args.Append("-c:v h264_nvenc -preset p4 -tune hq -rc vbr ")
                    .Append("-b:v ").Append(bitrate)
                    .Append(" -maxrate ").Append(maxrate)
                    .Append(" -bufsize ").Append(bufsize)
                    .Append(" -profile:v high -pix_fmt yuv420p -g ").Append(gopText)
                    .Append(" -bf 2 -force_key_frames expr:eq(t,0) -forced-idr 1");
            } else {
                args.Append("-c:v libx264 -preset veryfast -profile:v high -pix_fmt yuv420p ")
                    .Append("-b:v ").Append(bitrate)
                    .Append(" -maxrate ").Append(maxrate)
                    .Append(" -bufsize ").Append(bufsize)
                    .Append(" -g ").Append(gopText)
                    .Append(" -keyint_min ").Append(gopText)
                    .Append(" -sc_threshold 0 -flags +cgop -force_key_frames expr:eq(t,0)");
            }

            if (probe.HasAudio)
                args.Append(" -c:a aac -b:a 128k -ar 48000 -ac 2");
            // 全局统一 lead=0.5s：MPEG-TS 绝对 PTS = start + 0.5 + 源内真实相对 PTS。
            // 保留每轨相对偏移（包括音频晚起与 AAC priming），不再逐流归零；DTS/PTS 仍为正。
            args.Append(" -muxdelay 0 -muxpreload 0 -output_ts_offset ")
                .Append((start + HlsTimestampLeadSeconds).ToString("0.000000", inv))
                .Append(" -f mpegts pipe:1");
            return args.ToString();
        }

        private static string BuildAv1HlsFfmpegArgs(string sourcePath, HlsProbeResult probe,
            HlsRenditionSpec spec, double start, double encodeDuration)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            double fps = (double)probe.FpsNum / probe.FpsDen;
            int gop = Math.Max(1, (int)Math.Round(fps * HlsSegmentSeconds, MidpointRounding.AwayFromZero));
            string gopText = gop.ToString(inv);
            string bitrate = spec.BitrateKbps.ToString(inv) + "k";
            string bufsize = (spec.BitrateKbps * 2).ToString(inv) + "k";
            string filter = "fps=" + probe.FpsNum.ToString(inv) + "/" + probe.FpsDen.ToString(inv)
                + ":round=near,scale=" + spec.Width.ToString(inv) + ":" + spec.Height.ToString(inv)
                + ":flags=bicubic,setsar=1";
            var args = new StringBuilder(720);
            args.Append("-hide_banner -loglevel error -nostdin -ss ")
                .Append(start.ToString("0.000000", inv))
                .Append(" -i ").Append(QuoteProcessArgument(sourcePath))
                .Append(" -t ").Append(encodeDuration.ToString("0.000000", inv))
                .Append(" -map 0:v:0");
            if (probe.HasAudio)
                args.Append(" -map 0:a:0?");
            args.Append(" -sn -dn -vf ").Append(filter)
                .Append(" -fps_mode passthrough ")
                .Append("-c:v av1_nvenc -preset p4 -rc vbr -b:v ").Append(bitrate)
                .Append(" -maxrate ").Append(bitrate)
                .Append(" -bufsize ").Append(bufsize)
                .Append(" -pix_fmt yuv420p -g ").Append(gopText)
                .Append(" -keyint_min ").Append(gopText)
                .Append(" -force_key_frames expr:eq(t,0)");
            if (probe.HasAudio)
                args.Append(" -c:a aac -b:a 128k -ar 48000 -ac 2");
            // 每段独立输出 fragmented MP4；绝对 tfdt 由服务端按 moov/mdhd timescale 写入，
            // 不依赖 ffmpeg 的 MP4 -output_ts_offset（实测该 muxer 会把两轨起点都归一成 0）。
            args.Append(" -muxdelay 0 -muxpreload 0 -movflags empty_moov+default_base_moof+frag_keyframe -f mp4 pipe:1");
            return args.ToString();
        }

        private sealed class Av1Fmp4Parts
        {
            public byte[] Init;
            public byte[] Media;
        }

        private sealed class Av1Box
        {
            public string Type;
            public int Offset;
            public int HeaderSize;
            public int Size;
        }

        private static uint Av1ReadU32(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16)
                | ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        private static ulong Av1ReadU64(byte[] data, int offset)
        {
            return ((ulong)Av1ReadU32(data, offset) << 32) | Av1ReadU32(data, offset + 4);
        }

        private static void Av1WriteU32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }

        private static void Av1WriteU64(byte[] data, int offset, ulong value)
        {
            Av1WriteU32(data, offset, (uint)(value >> 32));
            Av1WriteU32(data, offset + 4, (uint)value);
        }

        private static bool Av1ReadBoxes(byte[] data, int start, int end, List<Av1Box> boxes, out string error)
        {
            error = null;
            int pos = start;
            while (pos + 8 <= end) {
                uint size32 = Av1ReadU32(data, pos);
                string type = Encoding.ASCII.GetString(data, pos + 4, 4);
                int header = 8;
                long size = size32;
                if (size32 == 1) {
                    if (pos + 16 > end) { error = "truncated extended box"; return false; }
                    ulong size64 = Av1ReadU64(data, pos + 8);
                    if (size64 > (ulong)int.MaxValue) { error = "box too large"; return false; }
                    size = (long)size64;
                    header = 16;
                } else if (size32 == 0) {
                    size = end - pos;
                }
                if (size < header || pos + size > end) {
                    error = "invalid box size";
                    return false;
                }
                boxes.Add(new Av1Box { Type = type, Offset = pos, HeaderSize = header, Size = (int)size });
                pos += (int)size;
            }
            if (pos != end) {
                error = "trailing bytes after boxes";
                return false;
            }
            return boxes.Count > 0;
        }

        private static bool Av1ContainsAscii(byte[] data, int start, int length, string ascii)
        {
            if (data == null || start < 0 || length <= 0 || start + length > data.Length || string.IsNullOrEmpty(ascii))
                return false;
            for (int i = start; i <= start + length - ascii.Length; i++) {
                bool match = true;
                for (int j = 0; j < ascii.Length; j++) {
                    if (data[i + j] != (byte)ascii[j]) { match = false; break; }
                }
                if (match) return true;
            }
            return false;
        }

        private static bool TryParseAv1Init(byte[] init, out Dictionary<uint, uint> timescales, out string error)
        {
            timescales = new Dictionary<uint, uint>();
            error = null;
            if (init == null || init.Length < 16) { error = "init too short"; return false; }
            List<Av1Box> top;
            string boxErr;
            top = new List<Av1Box>();
            if (!Av1ReadBoxes(init, 0, init.Length, top, out boxErr)) { error = "init boxes: " + boxErr; return false; }
            if (top.Count != 2 || top[0].Type != "ftyp" || top[1].Type != "moov") {
                error = "init must be ftyp+moov";
                return false;
            }
            Av1Box moov = top[1];
            int mb = moov.Offset + moov.HeaderSize;
            int me = moov.Offset + moov.Size;
            if (!Av1ContainsAscii(init, mb, me - mb, "av01") || !Av1ContainsAscii(init, mb, me - mb, "av1C")) {
                error = "av01/av1C missing from init";
                return false;
            }
            var moovChildren = new List<Av1Box>();
            if (!Av1ReadBoxes(init, mb, me, moovChildren, out boxErr)) { error = "moov children: " + boxErr; return false; }
            bool hasVideo = false;
            bool hasAudio = false;
            foreach (Av1Box child in moovChildren) {
                if (child.Type != "trak") continue;
                uint trackId = 0, timescale = 0;
                string handler = string.Empty;
                var trakChildren = new List<Av1Box>();
                if (!Av1ReadBoxes(init, child.Offset + child.HeaderSize, child.Offset + child.Size,
                    trakChildren, out boxErr)) { error = "trak children: " + boxErr; return false; }
                foreach (Av1Box tc in trakChildren) {
                    int tb = tc.Offset + tc.HeaderSize;
                    int te = tc.Offset + tc.Size;
                    if (tc.Type == "tkhd" && te - tb >= 24) {
                        int version = init[tb];
                        int idOff = tb + (version == 1 ? 20 : 12);
                        if (idOff + 4 <= te) trackId = Av1ReadU32(init, idOff);
                    } else if (tc.Type == "mdia") {
                        var mdiaChildren = new List<Av1Box>();
                        if (!Av1ReadBoxes(init, tb, te, mdiaChildren, out boxErr)) { error = "mdia children: " + boxErr; return false; }
                        foreach (Av1Box mc in mdiaChildren) {
                            int cb = mc.Offset + mc.HeaderSize;
                            int ce = mc.Offset + mc.Size;
                            if (mc.Type == "mdhd" && ce - cb >= 20) {
                                int version = init[cb];
                                int tsOff = cb + (version == 1 ? 20 : 12);
                                if (tsOff + 4 <= ce) timescale = Av1ReadU32(init, tsOff);
                            } else if (mc.Type == "hdlr" && ce - cb >= 12) {
                                handler = Encoding.ASCII.GetString(init, cb + 8, 4);
                            }
                        }
                    }
                }
                if (trackId == 0 || timescale == 0 || (handler != "vide" && handler != "soun")) {
                    error = "invalid track header";
                    return false;
                }
                if (handler == "vide") hasVideo = true;
                if (handler == "soun") hasAudio = true;
                timescales[trackId] = timescale;
            }
            if (!hasVideo) { error = "no video track in init"; return false; }
            if (hasAudio && !Av1ContainsAscii(init, mb, me - mb, "mp4a")) {
                error = "audio sample entry missing";
                return false;
            }
            return timescales.Count > 0;
        }

        private static bool TryValidateAv1Init(byte[] init, out string error)
        {
            Dictionary<uint, uint> timescales;
            return TryParseAv1Init(init, out timescales, out error);
        }

        private static bool TryPatchAv1MoofTfdt(byte[] moof, Dictionary<uint, uint> timescales,
            double absoluteStart, out string error)
        {
            error = null;
            var top = new List<Av1Box>();
            if (!Av1ReadBoxes(moof, 0, moof.Length, top, out error) || top.Count != 1 || top[0].Type != "moof") {
                if (string.IsNullOrEmpty(error)) error = "media is not a single moof";
                return false;
            }
            Av1Box moofBox = top[0];
            var children = new List<Av1Box>();
            if (!Av1ReadBoxes(moof, moofBox.Offset + moofBox.HeaderSize, moofBox.Offset + moofBox.Size,
                children, out error)) return false;
            int patched = 0;
            foreach (Av1Box traf in children) {
                if (traf.Type != "traf") continue;
                var tchildren = new List<Av1Box>();
                if (!Av1ReadBoxes(moof, traf.Offset + traf.HeaderSize, traf.Offset + traf.Size,
                    tchildren, out error)) return false;
                uint trackId = 0;
                Av1Box tfdt = null;
                foreach (Av1Box tc in tchildren) {
                    int tb = tc.Offset + tc.HeaderSize;
                    if (tc.Type == "tfhd" && tc.Size - tc.HeaderSize >= 8)
                        trackId = Av1ReadU32(moof, tb + 4);
                    else if (tc.Type == "tfdt")
                        tfdt = tc;
                }
                if (trackId == 0 || tfdt == null) { error = "traf missing tfhd/tfdt"; return false; }
                uint timescale;
                if (!timescales.TryGetValue(trackId, out timescale) || timescale == 0) {
                    error = "traf track missing from init";
                    return false;
                }
                int body = tfdt.Offset + tfdt.HeaderSize;
                int payload = tfdt.Size - tfdt.HeaderSize;
                if (payload < 8 || body + payload > moof.Length) { error = "bad tfdt"; return false; }
                int version = moof[body];
                ulong oldValue;
                if (version == 0) {
                    if (payload < 8) { error = "short tfdt v0"; return false; }
                    oldValue = Av1ReadU32(moof, body + 4);
                } else if (version == 1) {
                    if (payload < 12) { error = "short tfdt v1"; return false; }
                    oldValue = Av1ReadU64(moof, body + 4);
                } else {
                    error = "unsupported tfdt version";
                    return false;
                }
                long absoluteTicks = (long)Math.Round(absoluteStart * timescale, MidpointRounding.AwayFromZero);
                if (absoluteTicks < 0) { error = "negative tfdt"; return false; }
                ulong newValue = (ulong)absoluteTicks + oldValue;
                if (version == 0) {
                    if (newValue > uint.MaxValue) { error = "tfdt v0 overflow"; return false; }
                    Av1WriteU32(moof, body + 4, (uint)newValue);
                } else {
                    Av1WriteU64(moof, body + 4, newValue);
                }
                patched++;
            }
            if (patched == 0) { error = "no traf in moof"; return false; }
            return true;
        }

        private static bool IsValidAv1InitBytes(byte[] bytes, out string error)
        {
            return TryValidateAv1Init(bytes, out error);
        }

        private static bool IsValidAv1MediaBytes(byte[] bytes, out string error)
        {
            error = null;
            if (bytes == null || bytes.Length < 16) { error = "media too short"; return false; }
            var boxes = new List<Av1Box>();
            if (!Av1ReadBoxes(bytes, 0, bytes.Length, boxes, out error)) return false;
            return boxes.Count >= 2 && boxes[0].Type == "moof"
                && boxes[boxes.Count - 1].Type == "mdat";
        }

        private static bool TrySplitAv1Fmp4(byte[] raw, double absoluteStart,
            out Av1Fmp4Parts parts, out string error)
        {
            parts = null;
            error = null;
            if (raw == null || raw.Length < 24) { error = "raw fmp4 too short"; return false; }
            var boxes = new List<Av1Box>();
            if (!Av1ReadBoxes(raw, 0, raw.Length, boxes, out error)) return false;
            bool seenFtyp = false, seenMoov = false, seenMoof = false, seenMdat = false;
            int moovOffset = -1, moovSize = 0;
            int ftypOffset = -1, ftypSize = 0;
            Av1Box moofBox = null;
            Av1Box mdatBox = null;
            foreach (Av1Box box in boxes) {
                if (box.Type == "ftyp") {
                    if (ftypOffset >= 0 || seenMoov) { error = "duplicate/late ftyp"; return false; }
                    ftypOffset = box.Offset; ftypSize = box.Size; seenFtyp = true;
                } else if (box.Type == "moov") {
                    if (!seenFtyp || seenMoov) { error = "invalid moov order"; return false; }
                    if (moovOffset >= 0) { error = "duplicate moov"; return false; }
                    moovOffset = box.Offset; moovSize = box.Size; seenMoov = true;
                } else if (box.Type == "moof") {
                    if (!seenFtyp || !seenMoov || seenMoof) { error = "invalid moof count/order"; return false; }
                    seenMoof = true; moofBox = box;
                } else if (box.Type == "mdat") {
                    if (!seenMoof || seenMdat) { error = "invalid mdat count/order"; return false; }
                    seenMdat = true; mdatBox = box;
                } else if (box.Type == "mfra") {
                    // 非流式索引没有意义，丢弃。
                } else {
                    error = "unexpected top-level box " + box.Type;
                    return false;
                }
            }
            if (!seenFtyp || !seenMoov || !seenMoof || !seenMdat || moofBox == null || mdatBox == null) {
                error = "incomplete fragmented mp4";
                return false;
            }
            if (moofBox.Offset + moofBox.Size > mdatBox.Offset) {
                error = "moof overlaps mdat";
                return false;
            }
            byte[] init = new byte[ftypSize + moovSize];
            Buffer.BlockCopy(raw, ftypOffset, init, 0, ftypSize);
            Buffer.BlockCopy(raw, moovOffset, init, ftypSize, moovSize);
            Dictionary<uint, uint> timescales;
            if (!TryParseAv1Init(init, out timescales, out error)) return false;
            byte[] moof = new byte[moofBox.Size];
            Buffer.BlockCopy(raw, moofBox.Offset, moof, 0, moofBox.Size);
            if (!TryPatchAv1MoofTfdt(moof, timescales, absoluteStart, out error)) return false;
            byte[] media = new byte[moof.Length + mdatBox.Size];
            Buffer.BlockCopy(moof, 0, media, 0, moof.Length);
            Buffer.BlockCopy(raw, mdatBox.Offset, media, moof.Length, mdatBox.Size);
            parts = new Av1Fmp4Parts { Init = init, Media = media };
            return true;
        }

        private static HlsStdoutCapture ReadHlsStdout(Stream stream, int maxBytes)
        {
            var capture = new HlsStdoutCapture();
            using (var ms = new MemoryStream()) {
                byte[] buffer = new byte[64 * 1024];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
                    if (ms.Length + read > maxBytes) {
                        capture.Overflow = true;
                    } else {
                        ms.Write(buffer, 0, read);
                    }
                }
                capture.Data = ms.ToArray();
            }
            return capture;
        }

        private static string ReadHlsStderrTail(StreamReader reader)
        {
            var tail = new StringBuilder();
            char[] buffer = new char[2048];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0) {
                tail.Append(buffer, 0, read);
                if (tail.Length > 8192)
                    tail.Remove(0, tail.Length - 8192);
            }
            return tail.ToString();
        }

        /// <summary>
        /// 启动一个转码子进程，持续排空 stdout/stderr，超时或服务停止时 Kill 并回收。
        /// stdout 收集上限 32MB；超限仍继续排空但结果标失败，避免管道写满把进程憋死。
        /// </summary>
        private static async Task<HlsProcessOutcome> RunHlsProcessAsync(string exe, string args,
            int timeoutMs, int maxOutputBytes, CancellationToken token)
        {
            var outcome = new HlsProcessOutcome();
            var psi = new ProcessStartInfo {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var process = new Process { StartInfo = psi }) {
                try {
                    if (!process.Start()) {
                        outcome.ErrorText = "process start failed";
                        return outcome;
                    }
                } catch (Exception ex) {
                    outcome.ErrorText = ex.Message;
                    return outcome;
                }

                Task<HlsStdoutCapture> stdoutTask = Task.Run(
                    () => ReadHlsStdout(process.StandardOutput.BaseStream, maxOutputBytes));
                Task<string> stderrTask = Task.Run(() => ReadHlsStderrTail(process.StandardError));
                var elapsed = Stopwatch.StartNew();
                bool killed = false;

                try {
                    while (!process.HasExited) {
                        if (token.IsCancellationRequested) {
                            outcome.Canceled = true;
                            killed = true;
                            break;
                        }
                        if (elapsed.ElapsedMilliseconds >= timeoutMs) {
                            outcome.TimedOut = true;
                            killed = true;
                            break;
                        }
                        await Task.Delay(20).ConfigureAwait(false);
                    }
                } catch (Exception ex) {
                    outcome.ErrorText = ex.Message;
                    killed = true;
                }

                if (killed || !process.HasExited) {
                    try {
                        if (!process.HasExited)
                            process.Kill();
                    } catch { }
                    try { process.WaitForExit(3000); } catch { }
                }
                if (!killed && process.HasExited && token.IsCancellationRequested)
                    outcome.Canceled = true;

                Task both = Task.WhenAll(stdoutTask, stderrTask);
                try {
                    if (await Task.WhenAny(both, Task.Delay(3000)).ConfigureAwait(false) == both)
                        await both.ConfigureAwait(false);
                    else
                        outcome.ErrorText = "process output drain timeout";
                } catch (Exception ex) {
                    if (string.IsNullOrEmpty(outcome.ErrorText))
                        outcome.ErrorText = ex.Message;
                }

                HlsStdoutCapture stdout = stdoutTask.Status == TaskStatus.RanToCompletion
                    ? stdoutTask.Result : null;
                string stderr = stderrTask.Status == TaskStatus.RanToCompletion
                    ? stderrTask.Result : string.Empty;
                outcome.Overflow = stdout != null && stdout.Overflow;
                if (stdout != null && !stdout.Overflow && stdout.Data != null)
                    outcome.Output = stdout.Data;

                bool exited = false;
                try { exited = process.HasExited; } catch { }
                int exitCode = -1;
                if (exited) {
                    try { exitCode = process.ExitCode; } catch { }
                }
                if (outcome.Canceled || outcome.TimedOut) {
                    outcome.Success = false;
                } else if (!exited) {
                    outcome.Success = false;
                    if (string.IsNullOrEmpty(outcome.ErrorText))
                        outcome.ErrorText = "process did not exit";
                } else {
                    outcome.Success = exitCode == 0 && !outcome.Overflow
                        && outcome.Output != null && outcome.Output.Length > 0;
                    if (!outcome.Success && string.IsNullOrEmpty(outcome.ErrorText)) {
                        outcome.ErrorText = outcome.Overflow
                            ? "segment exceeds size cap"
                            : ("exit=" + exitCode.ToString(CultureInfo.InvariantCulture)
                                + (string.IsNullOrEmpty(stderr) ? string.Empty : " " + stderr));
                    }
                }

                try {
                    if (!process.HasExited)
                        process.Kill();
                } catch { }
                return outcome;
            }
        }

        private async Task<byte[]> TranscodeHlsSegmentAsync(long dataId, string sourcePath,
            HlsProbeResult probe, HlsRenditionSpec spec, int index, CancellationToken token)
        {
            double start = index * HlsSegmentSeconds;
            int segmentCount = GetHlsSegmentCount(probe.DurationSeconds);
            double segmentDuration = Math.Min(HlsSegmentSeconds, probe.DurationSeconds - start);
            if (segmentDuration <= 0)
                throw new InvalidOperationException("empty segment");
            double encodeDuration = segmentDuration;
            if (index == segmentCount - 1) {
                // 片尾仅剩几毫秒时也给它至少一帧的编码窗口，清单 EXTINF 仍按真实剩余时长。
                double oneFrame = (double)probe.FpsDen / probe.FpsNum;
                encodeDuration = Math.Min(HlsSegmentSeconds, Math.Max(segmentDuration, oneFrame + 0.002));
            }

            bool gateTaken = false;
            var queueWatch = Stopwatch.StartNew();
            Interlocked.Increment(ref _HlsStatQueueWaiters);
            try {
                bool entered = false;
                try {
                    entered = await HlsTranscodeGate.WaitAsync(HlsQueueTimeoutMs, token).ConfigureAwait(false);
                } finally {
                    Interlocked.Decrement(ref _HlsStatQueueWaiters);
                    long waitMs = queueWatch.ElapsedMilliseconds;
                    Interlocked.Add(ref _HlsStatQueueWaitMsTotal, waitMs);
                    Interlocked.Increment(ref _HlsStatQueueWaitCount);
                    HlsUpdateMax(ref _HlsStatQueueWaitMsMax, waitMs);
                }
                if (!entered) {
                    Interlocked.Increment(ref _HlsStatQueueTimeouts);
                    throw new TimeoutException("transcoder busy");
                }
                gateTaken = true;

                Interlocked.Increment(ref _HlsStatActiveEncodes);
                var encodeWatch = Stopwatch.StartNew();
                try {
                    string ffmpeg = ResolveHlsFFmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg))
                        throw new InvalidOperationException("hls ffmpeg unavailable");

                    int encoder = EnsureHlsEncoder(ffmpeg);
                    // 占用转码槽后的单段总预算固定 60s：包含首次 NVENC 探测、NVENC 失败后的
                    // libx264 回退，以及编码失败后的输出排空/回收；排队 15s 在该预算之外。
                    for (int attempt = 0; attempt < 2; attempt++) {
                        token.ThrowIfCancellationRequested();
                        int remainingMs = HlsSegmentTimeoutMs - (int)encodeWatch.ElapsedMilliseconds;
                        if (remainingMs <= 0) {
                            Interlocked.Increment(ref _HlsStatTotalTimeouts);
                            throw new HlsSegmentTimeoutException();
                        }
                        string args = BuildHlsFfmpegArgs(sourcePath, probe, spec, start, encodeDuration, encoder);
                        HlsProcessOutcome result = await RunHlsProcessAsync(ffmpeg, args,
                            remainingMs, HlsMaxOutputBytes, token).ConfigureAwait(false);
                        if (result.Success) {
                            if (encoder == 1)
                                Interlocked.Increment(ref _HlsStatEncNvenc);
                            else
                                Interlocked.Increment(ref _HlsStatEncX264);
                            Interlocked.Add(ref _HlsStatOutputBytes, result.Output.Length);
                            return result.Output;
                        }

                        if (result.Canceled || token.IsCancellationRequested)
                            throw new OperationCanceledException(token);

                        if (result.TimedOut) {
                            // 总预算到期：下层已 Kill 并 WaitForExit。超时不是 NVENC 故障证据，
                            // 不改全局 encoder/冷却；不再启动第二段编码，保证总墙钟不叠加成双份预算。
                            Interlocked.Increment(ref _HlsStatTotalTimeouts);
                            App.Logger?.Warn("HLS 单段总时限到期：dataId="
                                + dataId.ToString(CultureInfo.InvariantCulture)
                                + " key=" + spec.Key
                                + " seg=" + index.ToString(CultureInfo.InvariantCulture)
                                + " encoder=" + (encoder == 1 ? "h264_nvenc" : "libx264"));
                            throw new HlsSegmentTimeoutException();
                        }

                        string reason = result.Overflow
                            ? "segment too large"
                            : (result.ErrorText ?? "encoder failure");

                        if (encoder == 1 && attempt == 0) {
                            // 输出超限/取消不是 NVENC 故障证据；只有其余非超时编码失败才进入有界冷却。
                            if (!result.Overflow) {
                                CooldownHlsNvenc(reason);
                            } else {
                                App.Logger?.Warn("HLS NVENC 段输出超限，不降级全局 encoder，仅本次回退 libx264：dataId="
                                    + dataId.ToString(CultureInfo.InvariantCulture)
                                    + " key=" + spec.Key
                                    + " seg=" + index.ToString(CultureInfo.InvariantCulture)
                                    + " reason=" + SanitizeHlsLog(reason));
                            }
                            if (HlsSegmentTimeoutMs - (int)encodeWatch.ElapsedMilliseconds <= 0) {
                                Interlocked.Increment(ref _HlsStatTotalTimeouts);
                                throw new HlsSegmentTimeoutException();
                            }
                            Interlocked.Increment(ref _HlsStatFallbacks);
                            encoder = 2;
                            continue;
                        }

                        App.Logger?.Warn("HLS 段转码失败：dataId="
                            + dataId.ToString(CultureInfo.InvariantCulture)
                            + " key=" + spec.Key
                            + " seg=" + index.ToString(CultureInfo.InvariantCulture)
                            + " encoder=" + (encoder == 1 ? "h264_nvenc" : "libx264")
                            + " reason=" + SanitizeHlsLog(reason));
                        throw new InvalidOperationException("transcode failed");
                    }
                    throw new InvalidOperationException("transcode failed");
                } finally {
                    Interlocked.Decrement(ref _HlsStatActiveEncodes);
                    long encodeMs = encodeWatch.ElapsedMilliseconds;
                    Interlocked.Add(ref _HlsStatEncodeMsTotal, encodeMs);
                    Interlocked.Increment(ref _HlsStatEncodeCount);
                    HlsUpdateMax(ref _HlsStatEncodeMsMax, encodeMs);
                }
            } finally {
                if (gateTaken)
                    HlsTranscodeGate.Release();
            }
        }

        private async Task<Av1Fmp4Parts> TranscodeHlsAv1SegmentRawAsync(long dataId, string sourcePath,
            HlsProbeResult probe, HlsRenditionSpec spec, int index, CancellationToken token)
        {
            double start = index * HlsSegmentSeconds;
            int segmentCount = GetHlsSegmentCount(probe.DurationSeconds);
            double segmentDuration = Math.Min(HlsSegmentSeconds, probe.DurationSeconds - start);
            if (segmentDuration <= 0)
                throw new InvalidOperationException("empty segment");
            double encodeDuration = segmentDuration;
            if (index == segmentCount - 1) {
                double oneFrame = (double)probe.FpsDen / probe.FpsNum;
                encodeDuration = Math.Min(HlsSegmentSeconds, Math.Max(segmentDuration, oneFrame + 0.002));
            }
            bool gateTaken = false;
            var queueWatch = Stopwatch.StartNew();
            Interlocked.Increment(ref _HlsStatQueueWaiters);
            try {
                bool entered = false;
                try {
                    entered = await HlsTranscodeGate.WaitAsync(HlsQueueTimeoutMs, token).ConfigureAwait(false);
                } finally {
                    Interlocked.Decrement(ref _HlsStatQueueWaiters);
                    long waitMs = queueWatch.ElapsedMilliseconds;
                    Interlocked.Add(ref _HlsStatQueueWaitMsTotal, waitMs);
                    Interlocked.Increment(ref _HlsStatQueueWaitCount);
                    HlsUpdateMax(ref _HlsStatQueueWaitMsMax, waitMs);
                }
                if (!entered) {
                    Interlocked.Increment(ref _HlsStatQueueTimeouts);
                    throw new TimeoutException("transcoder busy");
                }
                gateTaken = true;
                Interlocked.Increment(ref _HlsStatActiveEncodes);
                var encodeWatch = Stopwatch.StartNew();
                try {
                    token.ThrowIfCancellationRequested();
                    string ffmpeg = ResolveHlsFFmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg))
                        throw new InvalidOperationException("hls ffmpeg unavailable");
                    int remainingMs = HlsSegmentTimeoutMs - (int)encodeWatch.ElapsedMilliseconds;
                    if (remainingMs <= 0) {
                        Interlocked.Increment(ref _HlsStatTotalTimeouts);
                        Interlocked.Increment(ref _HlsStatAv1TotalTimeouts);
                        throw new HlsSegmentTimeoutException();
                    }
                    string args = BuildAv1HlsFfmpegArgs(sourcePath, probe, spec, start, encodeDuration);
                    HlsProcessOutcome result = await RunHlsProcessAsync(ffmpeg, args,
                        remainingMs, HlsMaxOutputBytes, token).ConfigureAwait(false);
                    if (result.Success) {
                        Av1Fmp4Parts parts;
                        string splitError;
                        if (!TrySplitAv1Fmp4(result.Output, start + HlsTimestampLeadSeconds,
                            out parts, out splitError)) {
                            MarkAv1RuntimeFailure("fmp4: " + splitError);
                            App.Logger?.Warn("HLS AV1 fMP4 结构无效：dataId="
                                + dataId.ToString(CultureInfo.InvariantCulture)
                                + " key=" + spec.Key
                                + " seg=" + index.ToString(CultureInfo.InvariantCulture)
                                + " reason=" + SanitizeHlsLog(splitError));
                            throw new InvalidOperationException("av1 fmp4 invalid");
                        }
                        Interlocked.Increment(ref _HlsStatAv1NvencOk);
                        Interlocked.Add(ref _HlsStatOutputBytes, result.Output.Length);
                        return parts;
                    }
                    if (result.Canceled || token.IsCancellationRequested)
                        throw new OperationCanceledException(token);
                    if (result.TimedOut) {
                        Interlocked.Increment(ref _HlsStatTotalTimeouts);
                        Interlocked.Increment(ref _HlsStatAv1TotalTimeouts);
                        App.Logger?.Warn("HLS AV1 单段总时限到期：dataId="
                            + dataId.ToString(CultureInfo.InvariantCulture)
                            + " key=" + spec.Key
                            + " seg=" + index.ToString(CultureInfo.InvariantCulture));
                        throw new HlsSegmentTimeoutException();
                    }
                    string reason = result.Overflow
                        ? "segment too large"
                        : (result.ErrorText ?? "av1 encoder failure");
                    MarkAv1RuntimeFailure(reason);
                    App.Logger?.Warn("HLS AV1 段编码失败（无 CPU 回退）：dataId="
                        + dataId.ToString(CultureInfo.InvariantCulture)
                        + " key=" + spec.Key
                        + " seg=" + index.ToString(CultureInfo.InvariantCulture)
                        + " reason=" + SanitizeHlsLog(reason));
                    throw new InvalidOperationException("av1 encode failed");
                } finally {
                    Interlocked.Decrement(ref _HlsStatActiveEncodes);
                    long encodeMs = encodeWatch.ElapsedMilliseconds;
                    Interlocked.Add(ref _HlsStatEncodeMsTotal, encodeMs);
                    Interlocked.Increment(ref _HlsStatEncodeCount);
                    HlsUpdateMax(ref _HlsStatEncodeMsMax, encodeMs);
                }
            } finally {
                if (gateTaken)
                    HlsTranscodeGate.Release();
            }
        }

        private static string MakeAv1AssetCacheKey(long dataId, HlsProbeResult probe,
            HlsRenditionSpec spec, int assetIndex)
        {
            string identity = GetHlsSourceIdentityForCache(probe);
            return dataId.ToString(CultureInfo.InvariantCulture) + "|" + probe.Identity
                + "|" + spec.Key + "|av1|fmp4|v1|"
                + (assetIndex < 0 ? "init" : "seg-" + assetIndex.ToString(CultureInfo.InvariantCulture));
        }

        private static string GetHlsSourceIdentityForCache(HlsProbeResult probe)
        {
            return probe != null ? probe.Identity : string.Empty;
        }

        private byte[] EnsureCanonicalAv1Init(long dataId, HlsProbeResult probe, HlsRenditionSpec spec,
            byte[] generatedInit)
        {
            string initKey = MakeAv1AssetCacheKey(dataId, probe, spec, -1);
            lock (_HlsAv1InitLock) {
                byte[] existing;
                if (!TryGetHlsCachedSegment(initKey, out existing)) {
                    if (TryGetHlsDiskEntry(initKey, ".mp4", 1, out existing))
                        PutHlsCachedSegment(initKey, existing);
                }
                if (existing != null) {
                    if (existing.Length != generatedInit.Length)
                        throw new InvalidOperationException("AV1 init length mismatch");
                    for (int i = 0; i < existing.Length; i++)
                        if (existing[i] != generatedInit[i])
                            throw new InvalidOperationException("AV1 init/av1C mismatch");
                    return existing;
                }
                string error;
                if (!IsValidAv1InitBytes(generatedInit, out error))
                    throw new InvalidOperationException("AV1 init invalid: " + error);
                PutHlsCachedSegment(initKey, generatedInit);
                PutHlsDiskEntry(initKey, generatedInit, ".mp4");
                return generatedInit;
            }
        }

        private async Task<byte[]> TranscodeAndCacheAv1AssetAsync(string cacheKey,
            long dataId, string sourcePath, HlsProbeResult probe, HlsRenditionSpec spec,
            int assetIndex, CancellationToken token)
        {
            try {
                Av1Fmp4Parts parts = await TranscodeHlsAv1SegmentRawAsync(dataId, sourcePath,
                    probe, spec, assetIndex, token).ConfigureAwait(false);
                try {
                    EnsureCanonicalAv1Init(dataId, probe, spec, parts.Init);
                } catch (Exception ex) {
                    MarkAv1RuntimeFailure(ex.Message);
                    throw new InvalidOperationException("av1 init consistency failed");
                }
                PutHlsCachedSegment(cacheKey, parts.Media);
                PutHlsDiskEntry(cacheKey, parts.Media, ".m4s");
                return parts.Media;
            } catch (OperationCanceledException) {
                Interlocked.Increment(ref _HlsStatCanceled);
                Interlocked.Increment(ref _HlsStatAv1Canceled);
                throw;
            } catch {
                Interlocked.Increment(ref _HlsStatFailed);
                Interlocked.Increment(ref _HlsStatAv1Failed);
                throw;
            }
        }

        private async Task<byte[]> GetOrTranscodeHlsAv1AssetAsync(long dataId, string sourcePath,
            HlsProbeResult probe, HlsRenditionSpec spec, int assetIndex, CancellationToken requestToken)
        {
            if (assetIndex < 0) {
                // init 总是复用 seg-0 的同一 singleflight/缓存（冷启动并发也只编码一次，且 tfdt/media 来自同一实编码）；
                // 段媒体完成后 canonical init 已由 worker 校验并写入同一 init 缓存键。
                Interlocked.Increment(ref _HlsStatInitRequests);
                Interlocked.Increment(ref _HlsStatAv1InitRequests);
                requestToken.ThrowIfCancellationRequested();
                await GetOrTranscodeHlsAv1AssetAsync(dataId, sourcePath, probe, spec, 0, requestToken)
                    .ConfigureAwait(false);
                string initCacheKey = MakeAv1AssetCacheKey(dataId, probe, spec, -1);
                byte[] initBytes;
                if (TryGetHlsCachedSegment(initCacheKey, out initBytes))
                    return initBytes;
                if (TryGetHlsDiskEntry(initCacheKey, ".mp4", 1, out initBytes)) {
                    PutHlsCachedSegment(initCacheKey, initBytes);
                    return initBytes;
                }
                throw new InvalidOperationException("av1 init cache unavailable");
            }
            Interlocked.Increment(ref _HlsStatSegmentRequests);
            Interlocked.Increment(ref _HlsStatAv1Requests);
            requestToken.ThrowIfCancellationRequested();
            string cacheKey = MakeAv1AssetCacheKey(dataId, probe, spec, assetIndex);
            string extension = ".m4s";
            int kind = 2;
            byte[] cached;
            if (TryGetHlsCachedSegment(cacheKey, out cached)) {
                Interlocked.Increment(ref _HlsStatMemHits);
                Interlocked.Increment(ref _HlsStatAv1MemHits);
                return cached;
            }
            if (TryGetHlsDiskEntry(cacheKey, extension, kind, out cached)) {
                Interlocked.Increment(ref _HlsStatDiskHits);
                Interlocked.Increment(ref _HlsStatAv1DiskHits);
                PutHlsCachedSegment(cacheKey, cached);
                return cached;
            }
            Interlocked.Increment(ref _HlsStatMisses);
            Interlocked.Increment(ref _HlsStatAv1Misses);

            HlsInflightSegment inflight;
            lock (_HlsInflightLock) {
                if (!_HlsSegmentInflight.TryGetValue(cacheKey, out inflight) || inflight.Finished) {
                    if (TryGetHlsCachedSegment(cacheKey, out cached)) {
                        Interlocked.Increment(ref _HlsStatMemHits);
                        Interlocked.Increment(ref _HlsStatAv1MemHits);
                        return cached;
                    }
                    CancellationToken serverToken = _Cts != null ? _Cts.Token : CancellationToken.None;
                    var created = new HlsInflightSegment {
                        Key = cacheKey,
                        Cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken),
                        Waiters = 1
                    };
                    created.Task = Task.Run(async () => {
                        try {
                            return await TranscodeAndCacheAv1AssetAsync(cacheKey, dataId, sourcePath,
                                probe, spec, assetIndex, created.Cts.Token).ConfigureAwait(false);
                        } finally {
                            CompleteHlsInflight(created);
                        }
                    });
                    _HlsSegmentInflight[cacheKey] = created;
                    inflight = created;
                    Interlocked.Increment(ref _HlsStatTranscodesStarted);
                    Interlocked.Increment(ref _HlsStatAv1TranscodesStarted);
                } else {
                    inflight.Waiters++;
                }
            }
            var canceled = new TaskCompletionSource<bool>();
            using (requestToken.Register(() => canceled.TrySetResult(true))) {
                Task finished = await Task.WhenAny(inflight.Task, canceled.Task).ConfigureAwait(false);
                if (!object.ReferenceEquals(finished, inflight.Task)) {
                    Interlocked.Increment(ref _HlsStatWaiterCanceled);
                    Interlocked.Increment(ref _HlsStatAv1WaiterCanceled);
                    LeaveHlsInflight(inflight);
                    throw new OperationCanceledException(requestToken);
                }
            }
            try {
                return await inflight.Task.ConfigureAwait(false);
            } finally {
                LeaveHlsInflight(inflight);
            }
        }

        private bool TryGetHlsCachedSegment(string key, out byte[] bytes)
        {
            bytes = null;
            lock (_HlsSegmentCacheLock) {
                HlsCachedSegment entry;
                if (!_HlsSegmentCache.TryGetValue(key, out entry))
                    return false;
                if (DateTime.UtcNow - entry.CachedUtc > HlsCacheTtl) {
                    RemoveHlsCachedSegmentLocked(key, entry);
                    return false;
                }
                _HlsSegmentLru.Remove(entry.Node);
                _HlsSegmentLru.AddFirst(entry.Node);
                bytes = entry.Bytes;
                return true;
            }
        }

        private void PutHlsCachedSegment(string key, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > HlsMaxCachedBytes)
                return;
            lock (_HlsSegmentCacheLock) {
                HlsCachedSegment old;
                if (_HlsSegmentCache.TryGetValue(key, out old))
                    RemoveHlsCachedSegmentLocked(key, old);

                LinkedListNode<string> node = _HlsSegmentLru.AddFirst(key);
                _HlsSegmentCache[key] = new HlsCachedSegment {
                    Bytes = bytes,
                    Node = node,
                    CachedUtc = DateTime.UtcNow
                };
                _HlsCacheBytes += bytes.Length;

                while ((_HlsCacheBytes > HlsMaxCachedBytes || _HlsSegmentCache.Count > HlsMaxCachedSegments)
                    && _HlsSegmentLru.Last != null) {
                    string oldestKey = _HlsSegmentLru.Last.Value;
                    HlsCachedSegment oldest;
                    if (_HlsSegmentCache.TryGetValue(oldestKey, out oldest)) {
                        RemoveHlsCachedSegmentLocked(oldestKey, oldest);
                    } else {
                        _HlsSegmentLru.RemoveLast();
                    }
                }
            }
        }

        private void RemoveHlsCachedSegmentLocked(string key, HlsCachedSegment entry)
        {
            _HlsSegmentCache.Remove(key);
            if (entry.Node != null && entry.Node.List != null)
                _HlsSegmentLru.Remove(entry.Node);
            _HlsCacheBytes -= entry.Bytes.Length;
            if (_HlsCacheBytes < 0)
                _HlsCacheBytes = 0;
        }

        private async Task<byte[]> TranscodeAndCacheHlsSegmentAsync(string cacheKey, long dataId,
            string sourcePath, HlsProbeResult probe, HlsRenditionSpec spec, int index, CancellationToken token)
        {
            try {
                byte[] bytes = await TranscodeHlsSegmentAsync(dataId, sourcePath, probe, spec, index, token)
                    .ConfigureAwait(false);
                PutHlsCachedSegment(cacheKey, bytes);
                PutHlsDiskSegment(cacheKey, bytes);
                return bytes;
            } catch (OperationCanceledException) {
                Interlocked.Increment(ref _HlsStatCanceled);
                throw;
            } catch {
                Interlocked.Increment(ref _HlsStatFailed);
                throw;
            }
        }

        private void CompleteHlsInflight(HlsInflightSegment entry)
        {
            lock (_HlsInflightLock) {
                entry.Finished = true;
                HlsInflightSegment current;
                if (_HlsSegmentInflight.TryGetValue(entry.Key, out current)
                    && object.ReferenceEquals(current, entry)) {
                    _HlsSegmentInflight.TryRemove(entry.Key, out current);
                }
                try { entry.Cts.Dispose(); } catch { }
            }
        }

        /// <summary>等待者退出：仅当最后一个等待者离开且任务未完成时，撤销共享排队/编码。</summary>
        private void LeaveHlsInflight(HlsInflightSegment entry)
        {
            lock (_HlsInflightLock) {
                if (entry.Waiters > 0)
                    entry.Waiters--;
                if (entry.Waiters == 0 && !entry.Finished) {
                    HlsInflightSegment current;
                    if (_HlsSegmentInflight.TryGetValue(entry.Key, out current)
                        && object.ReferenceEquals(current, entry)) {
                        _HlsSegmentInflight.TryRemove(entry.Key, out current);
                    }
                    try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private async Task<byte[]> GetOrTranscodeHlsSegmentAsync(long dataId, string sourcePath,
            HlsProbeResult probe, HlsRenditionSpec spec, int index, CancellationToken requestToken)
        {
            Interlocked.Increment(ref _HlsStatSegmentRequests);
            requestToken.ThrowIfCancellationRequested();
            string cacheKey = dataId.ToString(CultureInfo.InvariantCulture) + "|"
                + probe.Identity + "|" + spec.Key + "|" + index.ToString(CultureInfo.InvariantCulture);
            byte[] cached;
            if (TryGetHlsCachedSegment(cacheKey, out cached)) {
                Interlocked.Increment(ref _HlsStatMemHits);
                return cached;
            }
            if (TryGetHlsDiskSegment(cacheKey, out cached)) {
                Interlocked.Increment(ref _HlsStatDiskHits);
                // 磁盘命中提升到内存 LRU 并立即返回；不重复写盘。
                PutHlsCachedSegment(cacheKey, cached);
                return cached;
            }
            Interlocked.Increment(ref _HlsStatMisses);

            // 同一段并发只跑一个 ffmpeg；每个请求只持有自己的等待取消，不取消别人的共享任务。
            HlsInflightSegment inflight;
            lock (_HlsInflightLock) {
                if (!_HlsSegmentInflight.TryGetValue(cacheKey, out inflight) || inflight.Finished) {
                    if (TryGetHlsCachedSegment(cacheKey, out cached)) {
                        Interlocked.Increment(ref _HlsStatMemHits);
                        return cached;
                    }
                    CancellationToken serverToken = _Cts != null ? _Cts.Token : CancellationToken.None;
                    var created = new HlsInflightSegment {
                        Key = cacheKey,
                        Cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken),
                        Waiters = 1
                    };
                    created.Task = Task.Run(async () => {
                        try {
                            return await TranscodeAndCacheHlsSegmentAsync(cacheKey, dataId, sourcePath,
                                probe, spec, index, created.Cts.Token).ConfigureAwait(false);
                        } finally {
                            CompleteHlsInflight(created);
                        }
                    });
                    _HlsSegmentInflight[cacheKey] = created;
                    inflight = created;
                    Interlocked.Increment(ref _HlsStatTranscodesStarted);
                } else {
                    inflight.Waiters++;
                }
            }

            var canceled = new TaskCompletionSource<bool>();
            using (requestToken.Register(() => canceled.TrySetResult(true))) {
                Task finished = await Task.WhenAny(inflight.Task, canceled.Task).ConfigureAwait(false);
                if (!object.ReferenceEquals(finished, inflight.Task)) {
                    Interlocked.Increment(ref _HlsStatWaiterCanceled);
                    LeaveHlsInflight(inflight);
                    throw new OperationCanceledException(requestToken);
                }
            }
            try {
                return await inflight.Task.ConfigureAwait(false);
            } finally {
                LeaveHlsInflight(inflight);
            }
        }

        private static int GetHlsSegmentCount(double duration)
        {
            int count = (int)Math.Ceiling((duration - 0.000001) / HlsSegmentSeconds);
            if (count < 1)
                count = 1;
            if (count > HlsMaxSegments)
                count = HlsMaxSegments;
            return count;
        }

        private static bool TryParseHlsDataId(string raw, out long dataId)
        {
            dataId = 0;
            if (string.IsNullOrEmpty(raw) || raw.Length > 18)
                return false;
            foreach (char c in raw) {
                if (c < '0' || c > '9')
                    return false;
            }
            return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out dataId) && dataId > 0;
        }

        private static bool TryParseHlsSegmentFile(string leaf, out int index)
        {
            index = -1;
            const string prefix = "seg-";
            const string suffix = ".ts";
            if (leaf == null || !leaf.StartsWith(prefix, StringComparison.Ordinal)
                || !leaf.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            int length = leaf.Length - prefix.Length - suffix.Length;
            if (length <= 0 || length > 9)
                return false;
            string digits = leaf.Substring(prefix.Length, length);
            foreach (char c in digits) {
                if (c < '0' || c > '9')
                    return false;
            }
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
        }

        private static bool TryParseHlsAv1SegmentFile(string leaf, out int index)
        {
            index = -1;
            const string prefix = "seg-";
            const string suffix = ".m4s";
            if (leaf == null || !leaf.StartsWith(prefix, StringComparison.Ordinal)
                || !leaf.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            int length = leaf.Length - prefix.Length - suffix.Length;
            if (length <= 0 || length > 9)
                return false;
            string digits = leaf.Substring(prefix.Length, length);
            foreach (char c in digits) {
                if (c < '0' || c > '9')
                    return false;
            }
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
        }

        private static string BuildHlsPlaylist(HttpRequest request, HlsProbeResult probe, HlsRenditionSpec spec)
        {
            int count = GetHlsSegmentCount(probe.DurationSeconds);
            string query = string.Empty;
            string token = GetQuery(request, "token");
            if (!string.IsNullOrEmpty(token))
                query = "?token=" + Uri.EscapeDataString(token);

            bool av1 = spec != null && spec.IsAv1;
            var sb = new StringBuilder(128 + count * 52);
            sb.Append("#EXTM3U\n");
            sb.Append(av1 ? "#EXT-X-VERSION:7\n" : "#EXT-X-VERSION:3\n");
            sb.Append("#EXT-X-TARGETDURATION:4\n");
            sb.Append("#EXT-X-MEDIA-SEQUENCE:0\n");
            sb.Append("#EXT-X-PLAYLIST-TYPE:VOD\n");
            if (av1)
                sb.Append("#EXT-X-MAP:URI=\"init.mp4").Append(query).Append("\"\n");
            for (int i = 0; i < count; i++) {
                double start = i * HlsSegmentSeconds;
                double duration = Math.Min(HlsSegmentSeconds, probe.DurationSeconds - start);
                if (duration <= 0)
                    break;
                sb.Append("#EXTINF:")
                    .Append(duration.ToString("0.000", CultureInfo.InvariantCulture))
                    .Append(",\n");
                sb.Append("seg-").Append(i.ToString(CultureInfo.InvariantCulture))
                    .Append(av1 ? ".m4s" : ".ts")
                    .Append(query).Append('\n');
            }
            sb.Append("#EXT-X-ENDLIST\n");
            return sb.ToString();
        }

        /// <summary>
        /// GET/HEAD /hls/{dataId}/{key}/playlist.m3u8 与 /hls/{dataId}/{key}/seg-{index}.ts
        /// <para>只读库内视频，不接收路径或编码参数；档位必须命中 BuildHlsRenditions 的候选。</para>
        /// </summary>
        /// <summary>仅汇总计数/时长/容量，不含 token、源路径或缓存路径；需正常鉴权。</summary>
        private object BuildHlsStatsSnapshot()
        {
            string encoder;
            long cooldownRemaining = 0;
            lock (HlsEncoderLock) {
                if (_HlsEncoderChoice == 1)
                    encoder = "h264_nvenc";
                else if (_HlsEncoderChoice == 2) {
                    encoder = "libx264";
                    cooldownRemaining = Math.Max(0,
                        (long)Math.Ceiling((_HlsNvencCooldownUntilUtc - DateTime.UtcNow).TotalSeconds));
                } else {
                    encoder = "unknown";
                }
            }
            bool av1Available, av1Known;
            long av1CooldownRemaining;
            GetAv1Status(out av1Available, out av1Known, out av1CooldownRemaining);
            long memBytes;
            int memSegments;
            lock (_HlsSegmentCacheLock) {
                memBytes = _HlsCacheBytes;
                memSegments = _HlsSegmentCache.Count;
            }
            long diskBytes = 0;
            int diskFiles = 0;
            try {
                lock (_HlsDiskLock) {
                    EnsureHlsDiskCacheInitializedLocked();
                    var statsSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string pattern in new[] { "*.ts", "*.m4s", "*.mp4" }) {
                        foreach (string file in Directory.GetFiles(HlsDiskCacheDir, pattern)) {
                            if (!statsSeen.Add(file)) continue;
                            try {
                                var info = new FileInfo(file);
                                if (info.Exists && info.Length > 0) {
                                    diskBytes += info.Length;
                                    diskFiles++;
                                }
                            } catch { }
                        }
                    }
                }
            } catch { }
            return new {
                ok = true,
                generatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                timeouts = new {
                    queueMs = HlsQueueTimeoutMs,
                    encodeMs = HlsSegmentTimeoutMs,
                    encodeTotalMs = HlsSegmentTimeoutMs,
                    maxWallMs = HlsQueueTimeoutMs + HlsSegmentTimeoutMs
                },
                encoder = new {
                    current = encoder,
                    nvencOk = Interlocked.Read(ref _HlsStatEncNvenc),
                    x264Ok = Interlocked.Read(ref _HlsStatEncX264),
                    fallbacks = Interlocked.Read(ref _HlsStatFallbacks),
                    cooldownSeconds = HlsNvencCooldownSeconds,
                    cooldownRemainingSeconds = cooldownRemaining,
                    av1Available = av1Available,
                    av1CapabilityKnown = av1Known,
                    av1NvencOk = Interlocked.Read(ref _HlsStatAv1NvencOk),
                    av1Failures = Interlocked.Read(ref _HlsStatAv1Failures),
                    av1CooldownSeconds = HlsAv1CooldownSeconds,
                    av1CooldownRemainingSeconds = av1CooldownRemaining
                },
                requests = new {
                    segments = Interlocked.Read(ref _HlsStatSegmentRequests),
                    initRequests = Interlocked.Read(ref _HlsStatInitRequests),
                    memoryHits = Interlocked.Read(ref _HlsStatMemHits),
                    diskHits = Interlocked.Read(ref _HlsStatDiskHits),
                    misses = Interlocked.Read(ref _HlsStatMisses),
                    transcodesStarted = Interlocked.Read(ref _HlsStatTranscodesStarted),
                    waiterCanceled = Interlocked.Read(ref _HlsStatWaiterCanceled),
                    canceled = Interlocked.Read(ref _HlsStatCanceled),
                    failed = Interlocked.Read(ref _HlsStatFailed),
                    queueTimeouts = Interlocked.Read(ref _HlsStatQueueTimeouts),
                    totalTimeouts = Interlocked.Read(ref _HlsStatTotalTimeouts),
                    av1Requests = Interlocked.Read(ref _HlsStatAv1Requests),
                    av1InitRequests = Interlocked.Read(ref _HlsStatAv1InitRequests),
                    av1MemoryHits = Interlocked.Read(ref _HlsStatAv1MemHits),
                    av1DiskHits = Interlocked.Read(ref _HlsStatAv1DiskHits),
                    av1Misses = Interlocked.Read(ref _HlsStatAv1Misses),
                    av1TranscodesStarted = Interlocked.Read(ref _HlsStatAv1TranscodesStarted),
                    av1WaiterCanceled = Interlocked.Read(ref _HlsStatAv1WaiterCanceled),
                    av1Canceled = Interlocked.Read(ref _HlsStatAv1Canceled),
                    av1Failed = Interlocked.Read(ref _HlsStatAv1Failed),
                    av1TotalTimeouts = Interlocked.Read(ref _HlsStatAv1TotalTimeouts)
                },
                timing = new {
                    queueWaitMsTotal = Interlocked.Read(ref _HlsStatQueueWaitMsTotal),
                    queueWaitMsMax = Interlocked.Read(ref _HlsStatQueueWaitMsMax),
                    queueWaitCount = Interlocked.Read(ref _HlsStatQueueWaitCount),
                    encodeMsTotal = Interlocked.Read(ref _HlsStatEncodeMsTotal),
                    encodeMsMax = Interlocked.Read(ref _HlsStatEncodeMsMax),
                    encodeCount = Interlocked.Read(ref _HlsStatEncodeCount),
                    outputBytes = Interlocked.Read(ref _HlsStatOutputBytes)
                },
                cache = new {
                    memoryBytes = memBytes,
                    memorySegments = memSegments,
                    memoryMaxBytes = HlsMaxCachedBytes,
                    memoryMaxSegments = HlsMaxCachedSegments,
                    memoryTtlSeconds = (int)HlsCacheTtl.TotalSeconds,
                    diskBytes = diskBytes,
                    diskFiles = diskFiles,
                    diskMaxBytes = _HlsDiskCacheLimitBytes,
                    diskWrites = Interlocked.Read(ref _HlsStatDiskWrites),
                    diskEvictions = Interlocked.Read(ref _HlsStatDiskEvictions),
                    diskErrors = Interlocked.Read(ref _HlsStatDiskErrors)
                },
                active = new {
                    encodes = Volatile.Read(ref _HlsStatActiveEncodes),
                    queueWaiters = Volatile.Read(ref _HlsStatQueueWaiters),
                    inflight = _HlsSegmentInflight.Count
                },
                faststart = FaststartStatsSnapshot()
            };
        }

        private void HandleHls(HttpRequest request, HttpResponse response, string path)
        {
            try {
                HandleHlsCore(request, response, path);
            } catch (OperationCanceledException) {
                try { WriteError(response, 500, "transcode cancelled"); } catch { }
            } catch (IOException) {
                // 段响应写出途中客户端 seek/关页会断连；交回 HandleClient 按正常断开处理，
                // 不在已写出的响应后再补错误 JSON。
                throw;
            } catch (ObjectDisposedException) {
                throw;
            } catch (HlsSegmentTimeoutException) {
                App.Logger?.Warn("LAN /hls 单段总时限 " + HlsSegmentTimeoutMs.ToString(CultureInfo.InvariantCulture)
                    + "s 到期（含回退编码）");
                try { WriteError(response, 502, "transcode timeout"); } catch { }
            } catch (TimeoutException) {
                App.Logger?.Warn("LAN /hls 转码排队超时（全局并发上限 2）");
                try { WriteError(response, 502, "transcode busy"); } catch { }
            } catch (Exception ex) {
                App.Logger?.Warn("LAN /hls 失败 [" + ex.GetType().Name + "]: " + ex.Message);
                try { WriteError(response, 502, "transcode failed"); } catch { }
            }
        }

        private void HandleHlsCore(HttpRequest request, HttpResponse response, string path)
        {
            string[] parts = path.Split('/');
            if (parts.Length != 5 || !string.Equals(parts[1], "hls", StringComparison.Ordinal)) {
                WriteError(response, 404, "not found");
                return;
            }

            long dataId;
            if (!TryParseHlsDataId(parts[2], out dataId)) {
                WriteError(response, 400, "invalid dataId");
                return;
            }

            string key = parts[3];
            string leaf = parts[4];
            bool isPlaylist = string.Equals(leaf, "playlist.m3u8", StringComparison.Ordinal);
            int segmentIndex;
            bool isSegment = TryParseHlsSegmentFile(leaf, out segmentIndex);
            bool isAv1Init = string.Equals(leaf, "init.mp4", StringComparison.Ordinal);
            int av1Index;
            bool isAv1Segment = TryParseHlsAv1SegmentFile(leaf, out av1Index);
            if (!isPlaylist && !isSegment && !isAv1Init && !isAv1Segment) {
                WriteError(response, 404, "not found");
                return;
            }

            Video video;
            try {
                video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            } catch (Exception ex) {
                App.Logger?.Warn("LAN /hls 读取视频失败 DataID="
                    + dataId.ToString(CultureInfo.InvariantCulture) + ": " + ex.Message);
                WriteError(response, 500, "video lookup failed");
                return;
            }
            if (video == null || string.IsNullOrEmpty(video.Path) || !File.Exists(video.Path)) {
                WriteError(response, 404, "file not found");
                return;
            }

            HlsProbeResult probe = GetHlsProbe(dataId, video.Path);
            if (probe == null || !probe.Success) {
                WriteError(response, 404, "playback unavailable");
                return;
            }

            HlsRenditionSpec spec = null;
            foreach (HlsRenditionSpec candidate in BuildHlsRenditions(probe)) {
                if (string.Equals(candidate.Key, key, StringComparison.Ordinal)) {
                    spec = candidate;
                    break;
                }
            }
            if (spec == null) {
                WriteError(response, 404, "rendition not found");
                return;
            }

            int segmentCount = GetHlsSegmentCount(probe.DurationSeconds);
            CancellationToken token = request.Aborted.CanBeCanceled
                ? request.Aborted
                : (_Cts != null ? _Cts.Token : CancellationToken.None);
            if (spec.IsAv1) {
                if (isSegment) {
                    WriteError(response, 404, "not found");
                    return;
                }
                if (isPlaylist) {
                    string playlist = BuildHlsPlaylist(request, probe, spec);
                    byte[] body = Encoding.UTF8.GetBytes(playlist);
                    response.WriteBinary(200, "application/vnd.apple.mpegurl; charset=utf-8",
                        body, "private, no-store");
                    return;
                }
                if (!isAv1Init && (av1Index < 0 || av1Index >= segmentCount)) {
                    WriteError(response, 404, "segment not found");
                    return;
                }
                if (!IsAv1HlsAvailable()) {
                    WriteError(response, 502, "av1 unavailable");
                    return;
                }
                int assetIndex = isAv1Init ? -1 : av1Index;
                byte[] asset = GetOrTranscodeHlsAv1AssetAsync(dataId, video.Path, probe, spec, assetIndex, token)
                    .GetAwaiter().GetResult();
                response.WriteBinary(200, isAv1Init ? "video/mp4" : "video/iso.segment",
                    asset, "private, no-store");
                return;
            }
            if (isAv1Init || isAv1Segment) {
                WriteError(response, 404, "not found");
                return;
            }
            if (isPlaylist) {
                string playlist = BuildHlsPlaylist(request, probe, spec);
                byte[] body = Encoding.UTF8.GetBytes(playlist);
                response.WriteBinary(200, "application/vnd.apple.mpegurl; charset=utf-8",
                    body, "private, no-store");
                return;
            }
            if (segmentIndex < 0 || segmentIndex >= segmentCount) {
                WriteError(response, 404, "segment not found");
                return;
            }
            byte[] segment = GetOrTranscodeHlsSegmentAsync(dataId, video.Path, probe, spec, segmentIndex, token)
                .GetAwaiter().GetResult();
            response.WriteBinary(200, "video/mp2t", segment, "private, no-store");
        }

        #endregion

        #region "无损 faststart 磁盘缓存"

        // 只针对 moov 在 mdat 之后的 MP4/MOV 系列；-c copy 仅移动容器索引，不改音视频 payload。
        private const long FaststartDefaultQuotaBytes = 16L * 1024 * 1024 * 1024;
        private const long FaststartDefaultMaxSourceBytes = 12L * 1024 * 1024 * 1024;
        private static readonly string FaststartCacheDir =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PlaybackCache", "faststart");
        private static readonly UTF8Encoding FaststartUtf8NoBom = new UTF8Encoding(false);
        private readonly object _FaststartLock = new object();
        private readonly Dictionary<string, int> _FaststartLeases =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _FaststartLastUsedUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<long, FaststartCandidate> _FaststartCandidates =
            new Dictionary<long, FaststartCandidate>();
        private readonly long _FaststartQuotaBytes = ReadFaststartLongEnv(
            "ReelIsle_FASTSTART_CACHE_BYTES", FaststartDefaultQuotaBytes, 1L * 1024 * 1024, 1024L * 1024 * 1024 * 1024);
        private readonly long _FaststartMaxSourceBytes = ReadFaststartLongEnv(
            "ReelIsle_FASTSTART_MAX_SOURCE_BYTES", FaststartDefaultMaxSourceBytes, 1L * 1024 * 1024, FaststartDefaultMaxSourceBytes);
        private readonly int _FaststartIdleSeconds = ReadFaststartIntEnv("ReelIsle_FASTSTART_IDLE_SECONDS", 30, 0, 3600);
        private readonly int _FaststartMinResidencySeconds = ReadFaststartIntEnv(
            "ReelIsle_FASTSTART_MIN_RESIDENCY_SECONDS", 120, 0, 86400);
        private bool _FaststartCacheInitialized;
        private Thread _FaststartWorker;
        private CancellationTokenSource _FaststartWorkerCts;
        private AutoResetEvent _FaststartSignal;
        private Process _FaststartCurrentProcess;
        private int _FaststartRawActive;
        private long _FaststartLastActivityTicks = DateTime.UtcNow.Ticks;
        private long _FsStatCandidates, _FsStatCompleted, _FsStatFailed, _FsStatCanceled, _FsStatEvictions, _FsStatDiskEvictions;

        private sealed class FaststartCandidate
        {
            public long DataId;
            public string FullPath;
            public long Size;
            public long MtimeTicks;
            public string TrackSignature;
            public DateTime RegisteredUtc;
        }

        private sealed class FaststartManifest
        {
            public long DataId { get; set; }
            public string SourcePath { get; set; }
            public long SourceSize { get; set; }
            public long SourceMtimeUtcTicks { get; set; }
            public long CacheBytes { get; set; }
            public string CacheFileName { get; set; }
            public string StreamsDigest { get; set; }
            public bool TrackLayoutEligible { get; set; }
            public string TrackSignature { get; set; }
            public DateTime GeneratedUtc { get; set; }
        }

        private static long ReadFaststartLongEnv(string name, long fallback, long min, long max)
        {
            try {
                // name 为新名 ReelIsle_FASTSTART_*；未设置时 GetEnvCompat 回退旧名 Jvedio_FASTSTART_*
                string raw = GetEnvCompat(name);
                long value;
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                    return Math.Max(min, Math.Min(max, value));
            } catch { }
            return fallback;
        }

        private static int ReadFaststartIntEnv(string name, int fallback, int min, int max)
        {
            try {
                // name 为新名 ReelIsle_FASTSTART_*；未设置时 GetEnvCompat 回退旧名 Jvedio_FASTSTART_*
                string raw = GetEnvCompat(name);
                int value;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                    return Math.Max(min, Math.Min(max, value));
            } catch { }
            return fallback;
        }

        /// <summary>读取 MP4 顶层 box 偏移（只读头部，不读取 mdat 内容）；用于判断 moov 是否在尾部/修复后是否在前。</summary>
        private static bool TryGetMp4TopLevelOffsets(string path, out long moovOffset, out long mdatOffset)
        {
            moovOffset = -1;
            mdatOffset = -1;
            try {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    long length = fs.Length;
                    long pos = 0;
                    byte[] header = new byte[16];
                    int guard = 0;
                    while (pos + 8 <= length && guard++ < 100000) {
                        fs.Seek(pos, SeekOrigin.Begin);
                        int got = 0;
                        while (got < 8) {
                            int n = fs.Read(header, got, 8 - got);
                            if (n <= 0)
                                return false;
                            got += n;
                        }
                        ulong size = 0;
                        for (int i = 0; i < 4; i++)
                            size = (size << 8) | header[i];
                        string type = Encoding.ASCII.GetString(header, 4, 4);
                        int headerSize = 8;
                        if (size == 1) {
                            got = 0;
                            while (got < 8) {
                                int n = fs.Read(header, 8 + got, 8 - got);
                                if (n <= 0)
                                    return false;
                                got += n;
                            }
                            ulong large = 0;
                            for (int i = 0; i < 8; i++)
                                large = (large << 8) | header[8 + i];
                            size = large;
                            headerSize = 16;
                        } else if (size == 0) {
                            size = (ulong)(length - pos);
                        }
                        if (size < (ulong)headerSize || size > (ulong)(length - pos))
                            break;
                        if (type == "moov" && moovOffset < 0)
                            moovOffset = pos;
                        if (type == "mdat" && mdatOffset < 0)
                            mdatOffset = pos;
                        if (moovOffset >= 0 && mdatOffset >= 0)
                            break;
                        pos += (long)size;
                    }
                }
            } catch {
                return false;
            }
            return moovOffset >= 0 && mdatOffset >= 0;
        }

        private static bool IsFaststartContainerName(string path)
        {
            string ext = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
            return ext == ".mp4" || ext == ".m4v" || ext == ".mov";
        }

        private static string FaststartBaseName(long dataId, string fullPath, long size, long mtimeTicks)
        {
            string identity = dataId.ToString(CultureInfo.InvariantCulture) + "|"
                + fullPath.ToLowerInvariant() + "|" + size.ToString(CultureInfo.InvariantCulture)
                + "|" + mtimeTicks.ToString(CultureInfo.InvariantCulture);
            return "fs-" + dataId.ToString(CultureInfo.InvariantCulture) + "-"
                + HlsSha256Hex(identity).Substring(0, 24);
        }

        private void EnsureFaststartCacheReadyLocked()
        {
            if (_FaststartCacheInitialized)
                return;
            _FaststartCacheInitialized = true;
            try {
                Directory.CreateDirectory(FaststartCacheDir);
                foreach (string pattern in new[] { "*.tmp", "*.part" })
                    foreach (string temp in Directory.GetFiles(FaststartCacheDir, pattern)) {
                        try { File.Delete(temp); } catch { }
                    }
            } catch { }
        }

        private bool TryGetFaststartSourceIdentity(long dataId, string sourcePath,
            out string fullPath, out long size, out long mtimeTicks)
        {
            fullPath = null;
            size = 0;
            mtimeTicks = 0;
            try {
                if (dataId <= 0 || string.IsNullOrWhiteSpace(sourcePath) || !IsFaststartContainerName(sourcePath))
                    return false;
                fullPath = Path.GetFullPath(sourcePath);
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    return false;
                size = info.Length;
                mtimeTicks = info.LastWriteTimeUtc.Ticks;
                return size > 0;
            } catch {
                return false;
            }
        }

        private bool IsFaststartReady(long dataId, string sourcePath, out string cachePath)
        {
            cachePath = null;
            string full;
            long size, ticks;
            if (!TryGetFaststartSourceIdentity(dataId, sourcePath, out full, out size, out ticks))
                return false;
            if (size > _FaststartMaxSourceBytes)
                return false;
            string baseName = FaststartBaseName(dataId, full, size, ticks);
            string manifestPath = Path.Combine(FaststartCacheDir, baseName + ".json");
            cachePath = Path.Combine(FaststartCacheDir, baseName + ".mp4");
            try {
                if (!File.Exists(manifestPath) || !File.Exists(cachePath))
                    return false;
                var manifest = JsonConvert.DeserializeObject<FaststartManifest>(File.ReadAllText(manifestPath));
                if (manifest == null || manifest.DataId != dataId)
                    return false;
                if (!string.Equals(manifest.SourcePath, full, StringComparison.OrdinalIgnoreCase)
                    || manifest.SourceSize != size || manifest.SourceMtimeUtcTicks != ticks)
                    return false;
                if (string.IsNullOrEmpty(manifest.StreamsDigest) || string.IsNullOrEmpty(manifest.CacheFileName)
                    || !string.Equals(manifest.CacheFileName, baseName + ".mp4", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!manifest.TrackLayoutEligible
                    || (manifest.TrackSignature != "video" && manifest.TrackSignature != "video,audio"))
                    return false;
                var info = new FileInfo(cachePath);
                if (!info.Exists || info.Length <= 0 || info.Length != manifest.CacheBytes)
                    return false;
                return true;
            } catch {
                return false;
            }
        }

        /// <summary>详情页用：ready 且 manifest 与当前源完全匹配才返回独立 faststream 路由。</summary>
        private bool TryGetFaststartRoute(long dataId, string sourcePath, out string route)
        {
            route = null;
            string cachePath;
            lock (_FaststartLock) {
                EnsureFaststartCacheReadyLocked();
                if (!IsFaststartReady(dataId, sourcePath, out cachePath))
                    return false;
                _FaststartLastUsedUtc[cachePath] = DateTime.UtcNow;
            }
            route = "/faststream/" + dataId.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>闲置候选登记：只做后缀/大小/顶层 box 偏移检查，不读 mdat、不启动转码。</summary>
        private void RegisterFaststartCandidate(long dataId, string sourcePath)
        {
            try {
                string full;
                long size, ticks;
                if (!TryGetFaststartSourceIdentity(dataId, sourcePath, out full, out size, out ticks))
                    return;
                if (size > _FaststartMaxSourceBytes)
                    return;
                string alreadyReady;
                if (IsFaststartReady(dataId, sourcePath, out alreadyReady))
                    return;
                // 全轨资格探测：多音轨/字幕/数据/附件/章节或非 video[,audio] 顺序一律不登记缓存。
                HlsProbeResult layoutProbe = GetHlsProbe(dataId, full);
                if (!IsFaststartTrackLayoutEligible(layoutProbe))
                    return;
                string trackSignature = layoutProbe.TrackSignature;
                lock (_FaststartLock) {
                    EnsureFaststartCacheReadyLocked();
                    string readyPath;
                    if (IsFaststartReady(dataId, sourcePath, out readyPath))
                        return;
                    long moovOffset, mdatOffset;
                    if (!TryGetMp4TopLevelOffsets(full, out moovOffset, out mdatOffset)
                        || moovOffset <= mdatOffset)
                        return; // 已经 faststart、非 MP4/MOV 或不完整文件都不参与
                    FaststartCandidate current;
                    if (_FaststartCandidates.TryGetValue(dataId, out current)
                        && current.Size == size && current.MtimeTicks == ticks
                        && string.Equals(current.FullPath, full, StringComparison.OrdinalIgnoreCase))
                        return;
                    _FaststartCandidates[dataId] = new FaststartCandidate {
                        DataId = dataId,
                        FullPath = full,
                        Size = size,
                        MtimeTicks = ticks,
                        TrackSignature = trackSignature,
                        RegisteredUtc = DateTime.UtcNow
                    };
                    Interlocked.Increment(ref _FsStatCandidates);
                    EnsureFaststartWorkerStartedLocked();
                    if (_FaststartSignal != null) {
                        try { _FaststartSignal.Set(); } catch { }
                    }
                }
            } catch {
                // 仅登记候选失败不影响原画播放
            }
        }

        private void EnsureFaststartWorkerStartedLocked()
        {
            if (_FaststartWorker != null && _FaststartWorker.IsAlive)
                return;
            if (_FaststartWorkerCts == null || _FaststartWorkerCts.IsCancellationRequested)
                _FaststartWorkerCts = new CancellationTokenSource();
            if (_FaststartSignal == null)
                _FaststartSignal = new AutoResetEvent(false);
            CancellationToken token = _FaststartWorkerCts.Token;
            var thread = new Thread(() => FaststartWorkerLoop(token)) {
                IsBackground = true,
                Name = "ReelIsle-PlaybackFaststart",
                Priority = ThreadPriority.BelowNormal
            };
            _FaststartWorker = thread;
            thread.Start();
        }

        /// <summary>服务停机：取消后台复制、kill ffmpeg、等待 worker 清理临时文件后退出。</summary>
        private void StopFaststartWorker()
        {
            Thread thread;
            CancellationTokenSource cts;
            AutoResetEvent signal;
            Process process;
            lock (_FaststartLock) {
                thread = _FaststartWorker;
                cts = _FaststartWorkerCts;
                signal = _FaststartSignal;
                process = _FaststartCurrentProcess;
                _FaststartWorker = null;
                _FaststartWorkerCts = null;
            }
            try { if (cts != null) cts.Cancel(); } catch { }
            try { if (signal != null) signal.Set(); } catch { }
            try { if (process != null && !process.HasExited) process.Kill(); } catch { }
            if (thread != null && thread.IsAlive && thread != Thread.CurrentThread) {
                try { thread.Join(1500); } catch { }
            }
            try { if (cts != null) cts.Dispose(); } catch { }
        }

        private void EnterFaststartRawStream()
        {
            Interlocked.Increment(ref _FaststartRawActive);
            Volatile.Write(ref _FaststartLastActivityTicks, DateTime.UtcNow.Ticks);
        }

        private void LeaveFaststartRawStream()
        {
            Volatile.Write(ref _FaststartLastActivityTicks, DateTime.UtcNow.Ticks);
            Interlocked.Decrement(ref _FaststartRawActive);
        }

        private bool IsFaststartIdle(CancellationToken token, out int waitMs)
        {
            waitMs = 1000;
            if (token.IsCancellationRequested)
                return false;
            if (Volatile.Read(ref _FaststartRawActive) > 0)
                return false;
            if (Volatile.Read(ref _HlsStatActiveEncodes) > 0
                || Volatile.Read(ref _HlsStatQueueWaiters) > 0
                || !_HlsSegmentInflight.IsEmpty)
                return false;
            long lastTicks = Volatile.Read(ref _FaststartLastActivityTicks);
            double elapsed = (DateTime.UtcNow - new DateTime(lastTicks, DateTimeKind.Utc)).TotalSeconds;
            if (elapsed < _FaststartIdleSeconds) {
                waitMs = Math.Max(100, (int)((_FaststartIdleSeconds - elapsed) * 1000));
                return false;
            }
            return true;
        }

        private bool IsCandidateStillSame(FaststartCandidate candidate)
        {
            try {
                var info = new FileInfo(candidate.FullPath);
                return info.Exists && info.Length == candidate.Size
                    && info.LastWriteTimeUtc.Ticks == candidate.MtimeTicks;
            } catch {
                return false;
            }
        }

        private void FaststartWorkerLoop(CancellationToken token)
        {
            try {
                lock (_FaststartLock) { EnsureFaststartCacheReadyLocked(); }
            } catch { }
            while (!token.IsCancellationRequested) {
                FaststartCandidate candidate = null;
                lock (_FaststartLock) {
                    foreach (var pair in _FaststartCandidates) {
                        if (IsCandidateStillSame(pair.Value)) {
                            candidate = pair.Value;
                            break;
                        }
                    }
                }
                if (candidate == null) {
                    WaitFaststartSignal(token, 1000);
                    continue;
                }
                if (!IsCandidateStillSame(candidate)) {
                    lock (_FaststartLock) {
                        FaststartCandidate current;
                        if (_FaststartCandidates.TryGetValue(candidate.DataId, out current)
                            && object.ReferenceEquals(current, candidate))
                            _FaststartCandidates.Remove(candidate.DataId);
                    }
                    continue;
                }
                int waitMs;
                if (!IsFaststartIdle(token, out waitMs)) {
                    WaitFaststartSignal(token, Math.Max(100, Math.Min(1000, waitMs)));
                    continue;
                }
                bool retryLater = ProcessFaststartCandidate(candidate, token);
                if (!retryLater) {
                    lock (_FaststartLock) {
                        FaststartCandidate current;
                        if (_FaststartCandidates.TryGetValue(candidate.DataId, out current)
                            && object.ReferenceEquals(current, candidate))
                            _FaststartCandidates.Remove(candidate.DataId);
                    }
                } else {
                    WaitFaststartSignal(token, 2000);
                }
            }
        }

        private void WaitFaststartSignal(CancellationToken token, int milliseconds)
        {
            if (token.IsCancellationRequested)
                return;
            try {
                AutoResetEvent signal = _FaststartSignal;
                if (signal != null) {
                    WaitHandle.WaitAny(new WaitHandle[] { signal, token.WaitHandle }, milliseconds);
                } else {
                    Thread.Sleep(Math.Min(milliseconds, 100));
                }
            } catch { }
        }

        private bool RunFaststartCopy(string ffmpeg, string args, string tempPath, CancellationToken token, out string error)
        {
            error = null;
            var psi = new ProcessStartInfo {
                FileName = ffmpeg,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = false
            };
            using (var process = new Process { StartInfo = psi }) {
                try {
                    if (!process.Start()) {
                        error = "process start failed";
                        return false;
                    }
                    try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    lock (_FaststartLock) { _FaststartCurrentProcess = process; }
                    Task<string> errTask = process.StandardError.ReadToEndAsync();
                    bool canceled = false;
                    while (!process.HasExited) {
                        if (token.IsCancellationRequested) {
                            canceled = true;
                            break;
                        }
                        Thread.Sleep(100);
                    }
                    if (canceled || token.IsCancellationRequested) {
                        try { if (!process.HasExited) process.Kill(); } catch { }
                        try { process.WaitForExit(3000); } catch { }
                        error = "canceled";
                        return false;
                    }
                    string stderr = string.Empty;
                    try {
                        if (errTask.Wait(3000))
                            stderr = errTask.Result;
                    } catch { }
                    int exitCode = -1;
                    try { exitCode = process.ExitCode; } catch { }
                    if (exitCode != 0) {
                        error = SanitizeHlsLog(stderr);
                        return false;
                    }
                    return File.Exists(tempPath) && new FileInfo(tempPath).Length > 0;
                } catch (Exception ex) {
                    error = ex.Message;
                    return false;
                } finally {
                    lock (_FaststartLock) {
                        if (object.ReferenceEquals(_FaststartCurrentProcess, process))
                            _FaststartCurrentProcess = null;
                    }
                    try { if (!process.HasExited) process.Kill(); } catch { }
                }
            }
        }

        private static bool TryValidateFaststartOutput(string ffprobe, string tempPath,
            HlsProbeResult expected, out string streamsDigest, out string error)
        {
            streamsDigest = null;
            error = null;
            try {
                string args = "-v error -print_format json -show_format -show_streams "
                    + QuoteProcessArgument(tempPath);
                string stdout, stderr;
                bool ran = RunProcessWithTimeout(ffprobe, args, HlsProbeTimeoutMs, out stdout, out stderr);
                if (!ran || string.IsNullOrWhiteSpace(stdout)) {
                    error = "ffprobe failed";
                    return false;
                }
                JObject root = JObject.Parse(stdout);
                JToken format = root["format"];
                string formatName = format != null ? Convert.ToString(format["format_name"]) : string.Empty;
                if (string.IsNullOrEmpty(formatName)
                    || (formatName.IndexOf("mp4", StringComparison.OrdinalIgnoreCase) < 0
                        && formatName.IndexOf("mov", StringComparison.OrdinalIgnoreCase) < 0)) {
                    error = "container not mp4/mov";
                    return false;
                }
                double duration = format != null ? ParseHlsDouble(format["duration"]) : 0;
                double tolerance = Math.Max(0.5, expected.DurationSeconds * 0.01);
                if (duration <= 0 || Math.Abs(duration - expected.DurationSeconds) > tolerance) {
                    error = "duration mismatch";
                    return false;
                }
                var streams = root["streams"] as JArray;
                if (streams == null) {
                    error = "no streams";
                    return false;
                }
                int videoCount = 0, audioCount = 0;
                int firstVideoWidth = 0, firstVideoHeight = 0;
                var parts = new List<string>();
                var outputTrackTypes = new List<string>();
                foreach (JToken stream in streams) {
                    string type = (Convert.ToString(stream["codec_type"]) ?? string.Empty).Trim().ToLowerInvariant();
                    string codec = Convert.ToString(stream["codec_name"]) ?? string.Empty;
                    int width = 0, height = 0;
                    int.TryParse(Convert.ToString(stream["width"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out width);
                    int.TryParse(Convert.ToString(stream["height"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
                    if (type == "video") {
                        videoCount++;
                        if (videoCount == 1) {
                            int rotation = 0;
                            var sideData = stream["side_data_list"] as JArray;
                            if (sideData != null) {
                                foreach (JToken sd in sideData) {
                                    int parsed;
                                    if (sd["rotation"] != null && int.TryParse(
                                        Convert.ToString(sd["rotation"], CultureInfo.InvariantCulture),
                                        NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                                        rotation = parsed;
                                }
                            }
                            if (Math.Abs(rotation) % 180 == 90) {
                                int swap = width;
                                width = height;
                                height = swap;
                            }
                            firstVideoWidth = width;
                            firstVideoHeight = height;
                        }
                    } else if (type == "audio") {
                        audioCount++;
                    }
                    if (!string.IsNullOrEmpty(type))
                        outputTrackTypes.Add(type);
                    parts.Add(type + ":" + codec + ":"
                        + (type == "video" ? (width.ToString(CultureInfo.InvariantCulture) + "x"
                            + height.ToString(CultureInfo.InvariantCulture)) : "-"));
                }
                if (videoCount != 1) {
                    error = "video track count mismatch";
                    return false;
                }
                if (audioCount != expected.AudioCount) {
                    error = "audio track count mismatch";
                    return false;
                }
                string outputTrackSignature = string.Join(",", outputTrackTypes.ToArray());
                if (!string.Equals(outputTrackSignature, expected.TrackSignature, StringComparison.Ordinal)) {
                    error = "track layout/order mismatch";
                    return false;
                }
                if (firstVideoWidth != expected.Width || firstVideoHeight != expected.Height) {
                    error = "video dimensions mismatch";
                    return false;
                }
                parts.Sort(StringComparer.Ordinal);
                streamsDigest = HlsSha256Hex(string.Join(";", parts.ToArray()));
                return true;
            } catch (Exception ex) {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 淘汰冷且未租用的已完成缓存，使 totalCompleted + neededBytes <= quota。
        /// 热项：最近访问/生成未满最小驻留时间；正在 faststream 的项有 lease；二者绝不删除。
        /// </summary>
        private bool EvictFaststartColdLocked(long neededBytes, string protectedPath)
        {
            EnsureFaststartCacheReadyLocked();
            var entries = new List<KeyValuePair<FileInfo, DateTime>>();
            long total = 0;
            foreach (string file in Directory.GetFiles(FaststartCacheDir, "fs-*.mp4")) {
                var info = new FileInfo(file);
                if (!info.Exists)
                    continue;
                if (info.Length <= 0) {
                    try { info.Delete(); } catch { }
                    continue;
                }
                total += info.Length;
                if (protectedPath != null && string.Equals(file, protectedPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                DateTime lastUsed;
                if (!_FaststartLastUsedUtc.TryGetValue(file, out lastUsed))
                    lastUsed = info.LastWriteTimeUtc;
                entries.Add(new KeyValuePair<FileInfo, DateTime>(info, lastUsed));
            }
            if (total + neededBytes <= _FaststartQuotaBytes)
                return true;
            entries.Sort((a, b) => a.Value.CompareTo(b.Value));
            DateTime now = DateTime.UtcNow;
            foreach (var pair in entries) {
                if (total + neededBytes <= _FaststartQuotaBytes)
                    break;
                FileInfo info = pair.Key;
                int leases;
                if (_FaststartLeases.TryGetValue(info.FullName, out leases) && leases > 0)
                    continue;
                if (_FaststartMinResidencySeconds > 0
                    && (now - pair.Value).TotalSeconds < _FaststartMinResidencySeconds)
                    continue;
                long length = info.Length;
                try {
                    info.Delete();
                    string manifest = Path.ChangeExtension(info.FullName, ".json");
                    if (File.Exists(manifest))
                        File.Delete(manifest);
                    _FaststartLastUsedUtc.Remove(info.FullName);
                    total -= length;
                    Interlocked.Increment(ref _FsStatEvictions);
                    Interlocked.Increment(ref _FsStatDiskEvictions);
                } catch { }
            }
            return total + neededBytes <= _FaststartQuotaBytes;
        }

        /// <summary>返回 true 表示因配额/热项暂不能提交，候选保留稍后重试。</summary>
        private bool ProcessFaststartCandidate(FaststartCandidate candidate, CancellationToken token)
        {
            string tempPath = null;
            var elapsed = Stopwatch.StartNew();
            try {
                string full;
                long size, ticks;
                if (!TryGetFaststartSourceIdentity(candidate.DataId, candidate.FullPath,
                    out full, out size, out ticks))
                    return false;
                if (size != candidate.Size || ticks != candidate.MtimeTicks
                    || !string.Equals(full, candidate.FullPath, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (size > _FaststartMaxSourceBytes)
                    return false;
                string baseName = FaststartBaseName(candidate.DataId, full, size, ticks);
                string finalPath = Path.Combine(FaststartCacheDir, baseName + ".mp4");
                string manifestPath = Path.Combine(FaststartCacheDir, baseName + ".json");
                string readyPath;
                if (IsFaststartReady(candidate.DataId, full, out readyPath))
                    return false;

                long moovOffset, mdatOffset;
                if (!TryGetMp4TopLevelOffsets(full, out moovOffset, out mdatOffset)
                    || moovOffset <= mdatOffset)
                    return false;

                try {
                    string root = Path.GetPathRoot(FaststartCacheDir);
                    var drive = new DriveInfo(root);
                    long requiredFree = size + Math.Max(64L * 1024 * 1024, size / 20);
                    if (drive.AvailableFreeSpace < requiredFree) {
                        App.Logger?.Info("LAN faststart 跳过：卷剩余空间不足 dataId="
                            + candidate.DataId.ToString(CultureInfo.InvariantCulture));
                        return false;
                    }
                } catch { }

                lock (_FaststartLock) {
                    // 按源大小预留配额；若全是 hot/租用项则保留候选稍后重试，不挤掉正在播放的文件。
                    if (!EvictFaststartColdLocked(size, finalPath))
                        return true;
                }

                HlsProbeResult expected = GetHlsProbe(candidate.DataId, full);
                if (expected == null || !expected.Success || token.IsCancellationRequested
                    || !IsCandidateStillSame(candidate)
                    || !IsFaststartTrackLayoutEligible(expected)
                    || !string.Equals(expected.TrackSignature, candidate.TrackSignature, StringComparison.Ordinal))
                    return false;

                string ffmpeg = ResolveHlsFFmpegPath();
                if (string.IsNullOrEmpty(ffmpeg))
                    return false;
                string ffprobe = ResolveHlsFFprobePath(ffmpeg);
                if (string.IsNullOrEmpty(ffprobe))
                    return false;

                string tempName = baseName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                tempPath = Path.Combine(FaststartCacheDir, tempName);
                string args = "-hide_banner -loglevel error -nostdin -y -i " + QuoteProcessArgument(full)
                    + " -map 0:v:0 -map 0:a:0? -sn -dn -c copy -movflags +faststart -f mp4 "
                    + QuoteProcessArgument(tempPath);
                string copyError;
                bool copied = RunFaststartCopy(ffmpeg, args, tempPath, token, out copyError);
                if (!copied) {
                    if (token.IsCancellationRequested) {
                        Interlocked.Increment(ref _FsStatCanceled);
                    } else {
                        Interlocked.Increment(ref _FsStatFailed);
                        App.Logger?.Warn("LAN faststart 复制失败 dataId="
                            + candidate.DataId.ToString(CultureInfo.InvariantCulture)
                            + " reason=" + SanitizeHlsLog(copyError ?? "unknown"));
                    }
                    return false;
                }
                if (token.IsCancellationRequested || !IsCandidateStillSame(candidate))
                    return false;

                long outMoov, outMdat;
                if (!TryGetMp4TopLevelOffsets(tempPath, out outMoov, out outMdat) || outMoov >= outMdat) {
                    Interlocked.Increment(ref _FsStatFailed);
                    App.Logger?.Warn("LAN faststart 校验失败：moov 不在 mdat 前 dataId="
                        + candidate.DataId.ToString(CultureInfo.InvariantCulture));
                    return false;
                }
                string digest, validateError;
                if (!TryValidateFaststartOutput(ffprobe, tempPath, expected, out digest, out validateError)) {
                    Interlocked.Increment(ref _FsStatFailed);
                    App.Logger?.Warn("LAN faststart 校验失败 dataId="
                        + candidate.DataId.ToString(CultureInfo.InvariantCulture)
                        + " reason=" + SanitizeHlsLog(validateError ?? "unknown"));
                    return false;
                }

                long cacheBytes = new FileInfo(tempPath).Length;
                if (cacheBytes <= 0 || cacheBytes > _FaststartMaxSourceBytes) {
                    Interlocked.Increment(ref _FsStatFailed);
                    return false;
                }
                lock (_FaststartLock) {
                    FaststartCandidate latest;
                    if (token.IsCancellationRequested || !IsCandidateStillSame(candidate)
                        || !_FaststartCandidates.TryGetValue(candidate.DataId, out latest)
                        || !object.ReferenceEquals(latest, candidate))
                        return false;
                    if (!EvictFaststartColdLocked(cacheBytes, finalPath)) {
                        // 临时文件在 finally 清理，候选保留稍后重试。
                        return true;
                    }
                    int activeLeases;
                    if (_FaststartLeases.TryGetValue(finalPath, out activeLeases) && activeLeases > 0)
                        return true;
                    if (File.Exists(finalPath))
                        File.Delete(finalPath);
                    if (File.Exists(manifestPath))
                        File.Delete(manifestPath);
                    File.Move(tempPath, finalPath);
                    tempPath = null; // 已移入最终路径，finally 不再删除
                    var manifest = new FaststartManifest {
                        DataId = candidate.DataId,
                        SourcePath = full,
                        SourceSize = size,
                        SourceMtimeUtcTicks = ticks,
                        CacheBytes = cacheBytes,
                        CacheFileName = Path.GetFileName(finalPath),
                        StreamsDigest = digest,
                        TrackLayoutEligible = true,
                        TrackSignature = expected.TrackSignature,
                        GeneratedUtc = DateTime.UtcNow
                    };
                    string manifestTemp = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try {
                        File.WriteAllText(manifestTemp,
                            JsonConvert.SerializeObject(manifest), FaststartUtf8NoBom);
                        File.Move(manifestTemp, manifestPath);
                    } catch {
                        try { if (File.Exists(manifestTemp)) File.Delete(manifestTemp); } catch { }
                        try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch { }
                        Interlocked.Increment(ref _FsStatFailed);
                        return false;
                    }
                    _FaststartLastUsedUtc[finalPath] = DateTime.UtcNow;
                    Interlocked.Increment(ref _FsStatCompleted);
                }
                App.Logger?.Info("LAN faststart 完成 dataId="
                    + candidate.DataId.ToString(CultureInfo.InvariantCulture)
                    + " bytes=" + cacheBytes.ToString(CultureInfo.InvariantCulture)
                    + " elapsedMs=" + elapsed.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
                return false;
            } catch (Exception ex) {
                if (token.IsCancellationRequested)
                    Interlocked.Increment(ref _FsStatCanceled);
                else
                    Interlocked.Increment(ref _FsStatFailed);
                App.Logger?.Warn("LAN faststart 异常 dataId="
                    + candidate.DataId.ToString(CultureInfo.InvariantCulture)
                    + " type=" + ex.GetType().Name);
                return false;
            } finally {
                if (tempPath != null) {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }

        private bool TryAcquireFaststartLease(long dataId, string sourcePath, out string cachePath)
        {
            cachePath = null;
            lock (_FaststartLock) {
                EnsureFaststartCacheReadyLocked();
                string readyPath;
                if (!IsFaststartReady(dataId, sourcePath, out readyPath))
                    return false;
                int count;
                _FaststartLeases.TryGetValue(readyPath, out count);
                _FaststartLeases[readyPath] = count + 1;
                _FaststartLastUsedUtc[readyPath] = DateTime.UtcNow;
                cachePath = readyPath;
                return true;
            }
        }

        private void ReleaseFaststartLease(string cachePath)
        {
            if (string.IsNullOrEmpty(cachePath))
                return;
            lock (_FaststartLock) {
                int count;
                if (_FaststartLeases.TryGetValue(cachePath, out count)) {
                    if (count <= 1)
                        _FaststartLeases.Remove(cachePath);
                    else
                        _FaststartLeases[cachePath] = count - 1;
                }
                _FaststartLastUsedUtc[cachePath] = DateTime.UtcNow;
            }
        }

        /// <summary>GET/HEAD /faststream/{dataId}：仅从已完成的 faststart 缓存文件读，Range/HEAD 语义同 /stream，不回退原文件。</summary>
        private void HandleFaststream(HttpRequest request, HttpResponse response, string path)
        {
            long dataId = ParseLong(path.Substring("/faststream/".Length), 0);
            response.StreamInfo = BuildStreamTelemetry(request, dataId);
            if (dataId <= 0) {
                WriteError(response, 400, "invalid dataId");
                return;
            }
            Video video;
            try {
                video = MapperManager.videoMapper?.SelectVideoByID(dataId);
            } catch {
                WriteError(response, 500, "video lookup failed");
                return;
            }
            if (video == null || string.IsNullOrEmpty(video.Path)) {
                WriteError(response, 404, "faststart cache unavailable");
                return;
            }
            string cachePath;
            if (!TryAcquireFaststartLease(dataId, video.Path, out cachePath)) {
                WriteError(response, 404, "faststart cache unavailable");
                return;
            }
            try {
                // 缓存统一是 -c copy 重封装的标准 MP4；即使源扩展名是 .mov，faststream 也固定 video/mp4。
                response.WriteFileRange(cachePath,
                    request.Headers.ContainsKey("Range") ? request.Headers["Range"] : null,
                    "video/mp4");
            } finally {
                ReleaseFaststartLease(cachePath);
            }
        }

        private object FaststartStatsSnapshot()
        {
            int pending, leases = 0, rawActive;
            long completedBytes = 0;
            int completedFiles = 0;
            lock (_FaststartLock) {
                pending = _FaststartCandidates.Count;
                foreach (int count in _FaststartLeases.Values)
                    leases += count;
                rawActive = Volatile.Read(ref _FaststartRawActive);
                try {
                    if (Directory.Exists(FaststartCacheDir)) {
                        foreach (string file in Directory.GetFiles(FaststartCacheDir, "fs-*.mp4")) {
                            try {
                                var info = new FileInfo(file);
                                if (info.Exists) {
                                    completedBytes += info.Length;
                                    completedFiles++;
                                }
                            } catch { }
                        }
                    }
                } catch { }
            }
            return new {
                completed = Interlocked.Read(ref _FsStatCompleted),
                candidates = Interlocked.Read(ref _FsStatCandidates),
                failed = Interlocked.Read(ref _FsStatFailed),
                canceled = Interlocked.Read(ref _FsStatCanceled),
                evictions = Interlocked.Read(ref _FsStatEvictions),
                diskEvictions = Interlocked.Read(ref _FsStatDiskEvictions),
                pending = pending,
                leases = leases,
                rawActive = rawActive,
                idleSeconds = _FaststartIdleSeconds,
                minResidencySeconds = _FaststartMinResidencySeconds,
                quotaBytes = _FaststartQuotaBytes,
                maxSourceBytes = _FaststartMaxSourceBytes,
                completedFiles = completedFiles,
                completedBytes = completedBytes
            };
        }

        #endregion

        #region "HTTP 输出"

        private void WriteJson(HttpResponse response, object obj)
        {
            WriteJson(response, 200, obj);
        }

        /// <summary>
        /// 指定 HTTP 状态码写 JSON。
        /// <para>
        /// 错误响应必须用这个重载，否则客户端拿到的永远是 200。
        /// </para>
        /// </summary>
        private void WriteJson(HttpResponse response, int status, object obj)
        {
            string json = JsonConvert.SerializeObject(obj, Formatting.Indented);
            response.WriteText(status, "application/json; charset=utf-8", json);
        }

        private void WriteError(HttpResponse response, int status, string message)
        {
            try {
                // 必须把 status 传进 WriteJson：
                // 早期版本直接调 WriteJson（内部固定 200），
                // 导致所有错误响应都是 HTTP 200 + body 里带 status 字段，
                // 客户端与 curl 无法通过状态码判断失败。
                WriteJson(response, status, new { error = message, status });
            } catch {
                // 响应可能已开始写入，忽略
            }
        }

        private string GetContentType(string path)
        {
            string ext = Path.GetExtension(path);
            if (ext == null)
                return "application/octet-stream";

            switch (ext.ToLowerInvariant()) {
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".bmp": return "image/bmp";
                case ".mp4": return "video/mp4";
                case ".mkv": return "video/x-matroska";
                case ".avi": return "video/x-msvideo";
                case ".wmv": return "video/x-ms-wmv";
                case ".mov": return "video/quicktime";
                case ".ts": return "video/mp2t";
                case ".m4v": return "video/mp4";
                case ".flv": return "video/x-flv";
                default: return "application/octet-stream";
            }
        }

        #endregion

        #region "工具"

        private static string GetQuery(HttpRequest request, string key)
        {
            string value;
            return request.Query.TryGetValue(key, out value) ? value : null;
        }

        private static int ParseInt(string s, int fallback)
        {
            int v;
            return int.TryParse(s, out v) ? v : fallback;
        }

        private static long ParseLong(string s, long fallback)
        {
            long v;
            return long.TryParse(s, out v) ? v : fallback;
        }

        /// <summary>
        /// 获取本机局域网 IP（用于生成对外访问地址）。
        /// <para>
        /// 不能简单返回「第一个非回环地址」：装了 VPN / 虚拟网卡时，
        /// 枚举顺序里常出现 <c>192.168.3.32/32</c> 这类点对点地址，
        /// 手机和投影仪根本访问不到（实测就踩了这个坑，
        /// 投屏地址给成了 VPN 网卡，投影仪一直卡在 TRANSITIONING）。
        /// 这里优先选有默认网关、掩码小于 /32 的常规局域网地址。
        /// </para>
        /// </summary>
        public static string GetLocalIpAddress()
        {
            try {
                var all = GetLocalIPv4WithMask();

                // 优先：真实局域网段（192.168.x.x / 10.x.x.x）且非 /32
                var lan = all.Where(x => x.Item2 < 32 && IsPrivateLanAddress(x.Item1)).ToList();
                if (lan.Count > 0)
                    return lan[0].Item1.ToString();

                var normal = all.Where(x => x.Item2 < 32).ToList();
                if (normal.Count > 0)
                    return normal[0].Item1.ToString();

                if (all.Count > 0)
                    return all[0].Item1.ToString();
            } catch {
                // 获取失败时退回本机回环地址
            }
            return "127.0.0.1";
        }

        /// <summary>
        /// 取与目标设备处于同一网段的本机 IP。
        /// <para>
        /// 投屏必须用这个：投影仪只能访问和它同网段的地址。
        /// 本机同时连以太网、WiFi、VPN 时，随便挑一个必然出错。
        /// </para>
        /// </summary>
        public static string GetLocalIpFor(string remoteIp)
        {
            IPAddress target;
            if (string.IsNullOrEmpty(remoteIp) || !IPAddress.TryParse(remoteIp, out target))
                return GetLocalIpAddress();

            try {
                var candidates = GetLocalIPv4WithMask();
                // 先找精确同网段（排除 /32，那不是真实局域网）
                foreach (var c in candidates) {
                    if (c.Item2 <= 0 || c.Item2 >= 32)
                        continue;
                    if (SameSubnet(c.Item1, c.Item2, target))
                        return c.Item1.ToString();
                }
            } catch { /* 忽略 */ }

            return GetLocalIpAddress();
        }

        /// <summary>列出本机所有 IPv4 地址及其掩码位数</summary>
        private static List<Tuple<IPAddress, int>> GetLocalIPv4WithMask()
        {
            var list = new List<Tuple<IPAddress, int>>();
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()) {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                    continue;

                System.Net.NetworkInformation.IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); } catch { continue; }

                foreach (var ua in props.UnicastAddresses) {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (IPAddress.IsLoopback(ua.Address))
                        continue;

                    byte[] b = ua.Address.GetAddressBytes();
                    // 169.254.x.x 是拿不到 DHCP 时的自动地址，无意义
                    if (b[0] == 169 && b[1] == 254)
                        continue;

                    if (!list.Any(x => x.Item1.Equals(ua.Address)))
                        list.Add(Tuple.Create(ua.Address, ua.PrefixLength));
                }
            }
            return list;
        }

        private static bool IsPrivateLanAddress(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 192 && b[1] == 168
                || b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
        }

        private static bool SameSubnet(IPAddress a, int prefix, IPAddress b)
        {
            byte[] x = a.GetAddressBytes();
            byte[] y = b.GetAddressBytes();
            int bits = prefix;
            for (int i = 0; i < 4 && bits > 0; i++) {
                int take = Math.Min(8, bits);
                int mask = (0xFF << (8 - take)) & 0xFF;
                if ((x[i] & mask) != (y[i] & mask))
                    return false;
                bits -= take;
            }
            return true;
        }

        #endregion
    }
}
