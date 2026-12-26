using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ReelIsle.Core.Lan
{
    /// <summary>
    /// 极简 HTTP 请求解析结果。
    /// <para>
    /// 不用 <c>HttpListener</c>：它在绑定 <c>+</c>（所有网卡）时需要管理员权限或预先注册
    /// URL ACL（<c>netsh http add urlacl</c>），普通用户运行时直接报「拒绝访问」。
    /// 改用 <see cref="System.Net.Sockets.TcpListener"/> 自行解析 HTTP，无需任何特权。
    /// </para>
    /// </summary>
    public class HttpRequest
    {
        public string Method { get; set; }

        /// <summary>不含查询串的路径，如 /api/videos</summary>
        public string Path { get; set; }

        /// <summary>原始查询串（不含 ?）</summary>
        public string RawQuery { get; set; }

        public string Version { get; set; }

        public Dictionary<string, string> Headers { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Query { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 请求体（仅在带 Content-Length 且方法允许时读取，最大 64KB）。
        /// <para>
        /// 早期版本不读请求体，所有参数都靠查询串传。
        /// 登录接口需要传口令，把口令放 URL 里会被写进访问日志、
        /// 也会留在浏览器历史里，所以这里补上请求体支持。
        /// </para>
        /// </summary>
        public string Body { get; set; } = string.Empty;

        /// <summary>
        /// 请求体是否已按 <c>Content-Length</c> 完整读走。
        /// <para>
        /// HTTP/1.1 长连接下这是**框架正确性**的开关：没读干净的 body 会留在 socket 里，
        /// 被下一个请求当成请求行来解析，表现为「复用到第二个请求就乱码/400」。
        /// 出现无法定位边界的情况（body 超过上限未读、<c>Transfer-Encoding: chunked</c>
        /// 这类不支持的写法、客户端半途断开）时置 false，服务端在本次响应后关连接。
        /// </para>
        /// </summary>
        public bool BodyDrained { get; set; } = true;

        /// <summary>请求体读取上限（登录口令、表单参数远小于这个量）。</summary>
        private const int MaxRequestBodyBytes = 64 * 1024;

        /// <summary>客户端地址（IP:端口），由服务端在解析后填入。</summary>
        public string RemoteEndPoint { get; set; }

        /// <summary>
        /// 请求级取消信号（默认 None，不影响其它接口/长连接）。
        /// HLS 等长等待请求由 LanServer 写入：TCP 客户端断开或服务停机时触发，
        /// 用来撤销当前等待/共享转码；不是请求解析的一部分。
        /// </summary>
        public CancellationToken Aborted { get; set; } = CancellationToken.None;

        /// <summary>
        /// 从网络流读取并解析一个 HTTP 请求。
        /// </summary>
        /// <returns>解析失败（连接断开/格式非法）时返回 null</returns>
        public static HttpRequest Parse(Stream stream)
        {
            // 逐字节读取直到 \r\n\r\n，避免 BufferedReader 越过请求边界。
            // 长连接（同一 socket 上连续处理多个请求）完全依赖这个性质：
            // 头读完后流的位置必须正好停在 body 的第一个字节，body 再由 Content-Length
            // 精确取走，这样下一个请求才从它自己的请求行开始。
            var headerBytes = new List<byte>(1024);
            int state = 0;
            while (state < 4) {
                int b = stream.ReadByte();
                if (b < 0)
                    return null;
                headerBytes.Add((byte)b);

                if (state == 0 && b == '\r') state = 1;
                else if (state == 1 && b == '\n') state = 2;
                else if (state == 2 && b == '\r') state = 3;
                else if (state == 3 && b == '\n') state = 4;
                else if (b != '\r') state = 0;

                // 防御：请求头过大视为异常
                if (headerBytes.Count > 64 * 1024)
                    return null;
            }

            string headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
                return null;

            string[] requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2)
                return null;

            var req = new HttpRequest {
                Method = requestLine[0],
                Version = requestLine.Length >= 3 ? requestLine[2] : "HTTP/1.1"
            };

            string target = requestLine[1];
            int qIndex = target.IndexOf('?');
            if (qIndex >= 0) {
                req.Path = target.Substring(0, qIndex);
                req.RawQuery = target.Substring(qIndex + 1);
            } else {
                req.Path = target;
                req.RawQuery = string.Empty;
            }

            req.Path = Uri.UnescapeDataString(req.Path);
            req.Query = ParseQuery(req.RawQuery);

            for (int i = 1; i < lines.Length; i++) {
                string line = lines[i];
                int colon = line.IndexOf(':');
                if (colon > 0) {
                    string key = line.Substring(0, colon).Trim();
                    string value = line.Substring(colon + 1).Trim();
                    if (!string.IsNullOrEmpty(key))
                        req.Headers[key] = value;
                }
            }

            // 读请求体。只在声明了 Content-Length 时读，
            // 且限制 64KB——登录口令、表单参数远小于这个量，
            // 限制大小可以防止有人用超大 body 占内存。
            //
            // 长连接下这里必须保证「body 从流里被完整取走」，否则残留字节会被
            // 下一个请求当成请求行（见 BodyDrained 的说明）。三种读不干净的情况
            // 一律标 false，让服务端在本次响应后关连接，而不是冒险复用：
            //   1) 声明长度超过上限（不读，只关连接）
            //   2) Content-Length 不是合法数字（边界未知）
            //   3) 传输中途客户端断开（连接已经废了）
            string lenHeader;
            if (req.Headers.TryGetValue("Transfer-Encoding", out lenHeader)
                && !string.IsNullOrEmpty(lenHeader)) {
                // 不支持分块请求体解码，边界定位不了；也不去猜，直接标记用完即关
                req.BodyDrained = false;
            }

            if (req.Headers.TryGetValue("Content-Length", out lenHeader)) {
                int contentLength;
                if (!int.TryParse(lenHeader, out contentLength)) {
                    req.BodyDrained = false;        // 头非法 → body 边界未知
                } else if (contentLength > MaxRequestBodyBytes) {
                    req.BodyDrained = false;        // 超限：不读，响应后关连接
                } else if (contentLength > 0) {
                    byte[] buf = new byte[contentLength];
                    int read = 0;
                    while (read < contentLength) {
                        int n = stream.Read(buf, read, contentLength - read);
                        if (n <= 0) {
                            req.BodyDrained = false;   // 客户端提前断开
                            break;
                        }
                        read += n;
                    }
                    if (read > 0)
                        req.Body = Encoding.UTF8.GetString(buf, 0, read);
                }
            }

            return req;
        }

        private static Dictionary<string, string> ParseQuery(string raw)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(raw))
                return dict;

            foreach (string pair in raw.Split('&')) {
                if (string.IsNullOrEmpty(pair))
                    continue;
                int eq = pair.IndexOf('=');
                if (eq < 0) {
                    dict[Uri.UnescapeDataString(pair)] = string.Empty;
                } else {
                    string k = Uri.UnescapeDataString(pair.Substring(0, eq));
                    string v = Uri.UnescapeDataString(pair.Substring(eq + 1));
                    dict[k] = v;
                }
            }
            return dict;
        }
    }

    /// <summary>
    /// 极简 HTTP 响应写出器。
    /// </summary>
    public class HttpResponse
    {
        private readonly Stream _Stream;

        /// <summary>
        /// 本响应是否只写头（HEAD 请求）。由服务端在解析请求后按方法设置。
        /// <para>
        /// 路由放行 HEAD，但处理器并不按方法分支，以前 <c>curl -I /stream/4546</c>
        /// 会把整部片写进 socket。统一在这个出口处拦截，比在每个 handler 里各判一次可靠：
        /// 新增接口（包括 JSON）自动继承正确行为，不需要记得补 HEAD 判断。
        /// </para>
        /// <para>
        /// 只跳过 body，<c>Content-Length</c> 仍按「GET 会返回多少字节」填，
        /// 这是 HEAD 的语义要求。
        /// </para>
        /// </summary>
        public bool HeadOnly { get; set; }

        /// <summary>
        /// /stream 传输遥测的请求侧上下文。非 null 时 <see cref="WriteFileRange"/> 会为
        /// 本次响应记一条遥测日志；null 时整套计时/聚合逻辑被跳过。
        /// <para>
        /// 只在 <c>LanServer.HandleStream</c> 里赋值——其它路由（JSON、图片、静态页）
        /// 一律不记，避免日志爆炸。
        /// </para>
        /// <para>
        /// 之所以做成「响应对象上的上下文」而不是给 <see cref="WriteFileRange"/> 加参数：
        /// 本文件同时被 ReelIsle.Core（netstandard2.0）链接编译，不能引用 App.Logger /
        /// Video 等应用层类型；日志出口由 LanServer 通过 <see cref="StreamTelemetry.Sink"/>
        /// 注入，这里只留纯数据 + 计时。
        /// </para>
        /// </summary>
        public StreamRequestInfo StreamInfo { get; set; }

        /// <summary>
        /// 服务端要求「写完这条响应就关连接」。
        /// <para>
        /// 由 <c>LanServer.HandleClient</c> 在路由之前设定，来源有三种：客户端
        /// <c>Connection: close</c>、请求体没读干净（边界未知）、达到单连接请求上限。
        /// 提前设定而不是事后补，是为了让**响应头本身**就是诚实的——
        /// 客户端看到 <c>Connection: close</c> 才不会在下一条请求上白等一个超时。
        /// </para>
        /// <para>
        /// 默认 false：HTTP/1.1 默认持久连接，响应写 <c>Connection: keep-alive</c>。
        /// </para>
        /// </summary>
        public bool ConnectionCloseRequested { get; set; }

        /// <summary>
        /// 响应头是否已经写出。
        /// <para>
        /// 用于兜住「处理器一个字都没写就返回」的异常路径：长连接下这种情况客户端会
        /// 一直等响应头，服务端却以为请求处理完了，于是两边互相干等。
        /// </para>
        /// </summary>
        public bool HeadersWritten { get; private set; }

        /// <summary>
        /// 本响应写完之后，这条 TCP 连接还能不能继续承载下一个请求。
        /// <para>
        /// 在写响应头时定稿（见 <see cref="ResolveConnectionHeader"/>）：错误响应一律为 false，
        /// 正常 200/206 在客户端没要求关闭时为 true。服务端循环据此决定是否退出。
        /// </para>
        /// </summary>
        public bool KeepAlive { get; private set; } = true;

        /// <summary>
        /// 决定本次响应的 <c>Connection</c> 头取值，同时把结论记到 <see cref="KeepAlive"/>。
        /// <para>
        /// 保守取舍：**任何错误响应（4xx/5xx）都关连接**。
        /// 错误路径上 body 长度最容易和状态码对不上（异常发生在写头之后、或者处理器
        /// 中途失败），客户端会卡在「等一个永远不来的 body」上；直接关连接让客户端
        /// 立刻知道这条完了。这样风险面只剩正常 200/206 响应。
        /// </para>
        /// </summary>
        private string ResolveConnectionHeader(int status)
        {
            bool keep = !ConnectionCloseRequested && status < 400;
            KeepAlive = keep;
            return keep ? "keep-alive" : "close";
        }

        /// <summary>
        /// 同源时要下发的 <c>Access-Control-Allow-Origin</c> 值；null / 空表示不下发。
        /// </summary>
        private string _AllowOrigin;

        public HttpResponse(Stream stream)
        {
            _Stream = stream;
        }

        /// <summary>
        /// 记录请求来源，决定本响应要不要下 <c>Access-Control-Allow-Origin</c>。
        /// <para>
        /// 以前无条件写 <c>*</c>，等于允许任意网站在跨域上下文里读接口数据。
        /// 现在只在来源与 <c>Host</c> 同源时回显该来源，其它情况一个 CORS 头都不发。
        /// </para>
        /// <para>
        /// 为什么收窄不影响投屏：投屏 / DLNA 设备（电视、投影仪）是非浏览器客户端，
        /// 它们直接发 HTTP、既不读也不校验 CORS 头，所以这里的取舍对投屏无副作用。
        /// 这不是 bug，别为了「让某个跨域页面能用」又改回 <c>*</c>。
        /// </para>
        /// </summary>
        public void SetRequestOrigin(HttpRequest request)
        {
            if (request == null)
                return;

            string origin;
            if (!request.Headers.TryGetValue("Origin", out origin) || string.IsNullOrEmpty(origin))
                return;     // 同源请求本来就不带 Origin，也就不需要这个头

            string host;
            request.Headers.TryGetValue("Host", out host);
            if (HttpOrigin.IsSameOrigin(origin, host))
                _AllowOrigin = origin.Trim();
        }

        public void WriteText(int status, string contentType, string body)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(body ?? string.Empty);
            WriteHeader(status, contentType, buffer.Length);
            if (!HeadOnly && buffer.Length > 0)
                _Stream.Write(buffer, 0, buffer.Length);
            _Stream.Flush();
        }

        /// <summary>
        /// 写出二进制内容（静态资源：html/css/js/图片等）。
        /// <para>
        /// 与 <see cref="WriteText"/> 的区别：不做编码转换，原样输出字节。
        /// </para>
        /// </summary>
        public void WriteBinary(int status, string contentType, byte[] body)
        {
            WriteBinary(status, contentType, body, null);
        }

        /// <summary>
        /// 写二进制响应，可指定缓存策略。
        /// </summary>
        public void WriteBinary(int status, string contentType, byte[] body, string cacheControl)
        {
            if (body == null)
                body = new byte[0];

            WriteHeader(status, contentType, body.Length, cacheControl);
            if (!HeadOnly && body.Length > 0)
                _Stream.Write(body, 0, body.Length);
            _Stream.Flush();
        }

        /// <summary>
        /// 在异常兜底路径上直接写错误响应。
        /// <para>
        /// 用于 <see cref="HttpResponse"/> 尚未构造完成、或原响应对象已不可用时。
        /// 必须独立成静态方法，因为它拿不到实例状态。
        /// </para>
        /// </summary>
        public static void WriteErrorTo(Stream stream, int status, string message)
        {
            if (stream == null)
                return;

            byte[] body = Encoding.UTF8.GetBytes(message ?? string.Empty);
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(GetStatusText(status)).Append("\r\n");
            sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            // 兜底错误响应永远关连接：这是「错误一律关连接」保守取舍的最后一道
            // （异常处理里原响应对象已经不可用，无法判断前面写到了哪里）
            sb.Append("Connection: close\r\n\r\n");

            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(head, 0, head.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        public void WriteHeader(int status, string contentType, long contentLength)
        {
            WriteHeader(status, contentType, contentLength, null);
        }

        /// <summary>
        /// 写响应头，可指定缓存策略。
        /// <para>
        /// 之前所有响应都不带缓存控制头，浏览器会按启发式规则长期缓存静态资源，
        /// 导致程序升级后页面仍是旧的（实测已踩到：改了布局但浏览器不重新拉取）。
        /// </para>
        /// <para>
        /// <paramref name="cacheControl"/> 为 null 时按「不缓存」处理，这是安全默认值。
        /// </para>
        /// </summary>
        public void WriteHeader(int status, string contentType, long contentLength, string cacheControl)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(GetStatusText(status)).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
            // 仅同源下发（见 SetRequestOrigin）；不跨域读取就不需要这个头
            if (!string.IsNullOrEmpty(_AllowOrigin))
                sb.Append("Access-Control-Allow-Origin: ").Append(_AllowOrigin).Append("\r\n");
            sb.Append("Cache-Control: ").Append(
                string.IsNullOrEmpty(cacheControl) ? "no-store, must-revalidate" : cacheControl).Append("\r\n");
            // 持久连接：正常响应 keep-alive，错误响应/客户端要求关闭时写 close（见 ResolveConnectionHeader）
            sb.Append("Connection: ").Append(ResolveConnectionHeader(status)).Append("\r\n");
            sb.Append("\r\n");

            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            _Stream.Write(head, 0, head.Length);
            HeadersWritten = true;
        }

        /// <summary>
        /// 写出带 Range 支持的文件响应。
        /// <para>
        /// Range 头解析失败（<c>bytes=abc-def</c> 这类）时**忽略整条 Range、按 200 返回整片**：
        /// 猜一个区间比不支持更糟。语法合法但区间不存在（越界、<c>bytes=-0</c>）才回 416。
        /// </para>
        /// <para>
        /// <c>bytes=-N</c> 是后缀范围，取文件**最后 N 字节**——播放器探测 MP4 尾部
        /// <c>moov</c> 索引就用它，解析错会让时长识别和拖动出问题（用户反馈过「播放不流畅」）。
        /// </para>
        /// </summary>
        public void WriteFileRange(string filePath, string rangeHeader, string contentType)
        {
            // 传输遥测（只写日志，不参与任何传输决策）：StreamInfo 为 null 时 trace=false，
            // 所有计时代码被跳过，写出顺序 / 缓冲大小 / 响应头与未接入遥测时完全一致。
            StreamRequestInfo traceInfo = StreamInfo;
            bool trace = traceInfo != null;
            long traceStart = trace ? Stopwatch.GetTimestamp() : 0;

            var info = new FileInfo(filePath);
            long fileLength = info.Length;
            long start = 0;
            long end = fileLength - 1;
            int status = 200;

            long rangeStart;
            long rangeEnd;
            bool unsatisfiable;
            if (TryParseRange(rangeHeader, fileLength, out rangeStart, out rangeEnd, out unsatisfiable)) {
                if (unsatisfiable) {
                    WriteRangeNotSatisfiable(fileLength);
                    if (trace)
                        StreamTelemetry.Record(BuildStreamSample(traceInfo, filePath, 416, false, 0, 0, fileLength,
                            0, 0, Stopwatch.GetTimestamp() - traceStart, 0, 0, 0, null, false));
                    return;
                }
                start = rangeStart;
                end = rangeEnd;
                status = 206;
            }

            long length = end - start + 1;
            if (length < 0)
                length = 0;

            // 200 = 没有 Range 或 Range 非法被忽略：日志里记 range=full
            bool fullRange = status == 200;

            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(GetStatusText(status)).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(length).Append("\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            if (status == 206) {
                sb.Append("Content-Range: bytes ").Append(start).Append('-').Append(end)
                  .Append('/').Append(fileLength).Append("\r\n");
            }
            // 仅同源下发（见 SetRequestOrigin）；投屏设备不看这个头，收窄不影响投屏
            if (!string.IsNullOrEmpty(_AllowOrigin))
                sb.Append("Access-Control-Allow-Origin: ").Append(_AllowOrigin).Append("\r\n");
            // 持久连接：200/206 走 keep-alive，客户端要求关闭或（理论上不可能出现的）
            // 错误状态才写 close。播放器拖进度条时会在同一条连接上连发多个 Range，
            // 每次重连都要在 Wi-Fi 上重走一遍握手，累积成可感知的停顿。
            sb.Append("Connection: ").Append(ResolveConnectionHeader(status)).Append("\r\n");
            sb.Append("\r\n");

            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            _Stream.Write(head, 0, head.Length);
            HeadersWritten = true;

            // HEAD：头已经写完（含正确的 Content-Length），body 一个字节都不发
            if (HeadOnly) {
                _Stream.Flush();
                if (trace)
                    StreamTelemetry.Record(BuildStreamSample(traceInfo, filePath, status, fullRange, start, end,
                        fileLength, length, 0, Stopwatch.GetTimestamp() - traceStart, 0, 0, 0, null, true));
                return;
            }

            // 遥测计时：读盘与写 socket 分开累计，才能看出瓶颈在盘还是在网络。
            // 每块 256KB，Stopwatch.GetTimestamp 的调用开销（~20ns）远小于一次 syscall。
            long sent = 0;
            long diskTicks = 0;
            long sockTicks = 0;
            long ttfbTicks = 0;
            string abortReason = null;
            int phase = 0;      // 0=读盘 1=写 socket 2=flush，用于异常归因

            try {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buffer = new byte[256 * 1024];
                    long remaining = length;

                    while (remaining > 0) {
                        int toRead = (int)Math.Min(buffer.Length, remaining);
                        long t0 = 0;
                        if (trace) {
                            phase = 0;
                            t0 = Stopwatch.GetTimestamp();
                        }
                        int read = fs.Read(buffer, 0, toRead);
                        if (trace)
                            diskTicks += Stopwatch.GetTimestamp() - t0;
                        if (read <= 0)
                            break;
                        if (trace) {
                            phase = 1;
                            t0 = Stopwatch.GetTimestamp();
                        }
                        _Stream.Write(buffer, 0, read);
                        if (trace) {
                            sockTicks += Stopwatch.GetTimestamp() - t0;
                            // 首字节时间：处理器入口 → 第一块数据写出（写响应头不计入 body 首字节）
                            if (sent == 0)
                                ttfbTicks = Stopwatch.GetTimestamp() - traceInfo.StartedTimestamp;
                        }
                        sent += read;
                        remaining -= read;
                    }
                }
                phase = 2;
                _Stream.Flush();
            } catch (Exception ex) when (trace) {
                // 提前结束（客户端断开时 socket 写抛 IOException / ObjectDisposedException，
                // 读盘失败也走这里）：记一条带 aborted_at 的日志，然后**原样抛出**。
                // 异常类型、调用栈、以及 LanServer 现有的 IsClientDisconnect / 记 [E] 逻辑都不变。
                abortReason = DescribeStreamAbort(ex, phase);
                StreamTelemetry.Record(BuildStreamSample(traceInfo, filePath, status, fullRange, start, end,
                    fileLength, length, sent, Stopwatch.GetTimestamp() - traceStart,
                    diskTicks, sockTicks, ttfbTicks, abortReason, false));
                throw;
            }

            if (!trace)
                return;

            // 没有异常但发少了：文件在传输过程中被截断 / 读到 EOF
            if (sent < length)
                abortReason = "file-eof";

            StreamTelemetry.Record(BuildStreamSample(traceInfo, filePath, status, fullRange, start, end,
                fileLength, length, sent, Stopwatch.GetTimestamp() - traceStart,
                diskTicks, sockTicks, ttfbTicks, abortReason, false));
        }

        /// <summary>
        /// 组装一条传输遥测样本（纯数据，格式化在 <see cref="StreamTelemetry"/> 里做）。
        /// </summary>
        private static StreamSample BuildStreamSample(StreamRequestInfo info, string filePath, int status,
            bool fullRange, long start, long end, long fileLength, long planned, long sent,
            long elapsedTicks, long diskTicks, long sockTicks, long ttfbTicks, string abortReason, bool headOnly)
        {
            return new StreamSample {
                DataId = info.DataId,
                FileName = Path.GetFileName(filePath),
                Status = status,
                FullRange = fullRange,
                Start = start,
                End = end,
                Total = fileLength,
                Planned = planned,
                Sent = sent,
                ElapsedTicks = elapsedTicks,
                DiskTicks = diskTicks,
                SockTicks = sockTicks,
                TtfbTicks = ttfbTicks,
                Abort = abortReason,
                HeadOnly = headOnly,
                UserAgent = info.UserAgent,
                HasOrigin = info.HasOrigin,
                SameOrigin = info.SameOrigin,
                BucketTime = DateTime.Now
            };
        }

        /// <summary>
        /// 给提前结束分类：写 socket 失败才算「客户端断开」，读盘失败照实记 read-error。
        /// </summary>
        private static string DescribeStreamAbort(Exception ex, int phase)
        {
            string cause = phase == 1 ? "client-closed" : (phase == 2 ? "flush-failed" : "read-error");
            string type = ex.GetType().Name;
            var sb = new StringBuilder(48);
            sb.Append(cause).Append('(').Append(type);
            string msg = ex.Message;
            if (!string.IsNullOrEmpty(msg))
                sb.Append(": ").Append(StreamTelemetry.Sanitize(msg, 40));
            sb.Append(')');
            return sb.ToString();
        }

        private void WriteRangeNotSatisfiable(long fileLength)
        {
            var sb416 = new StringBuilder();
            sb416.Append("HTTP/1.1 416 Range Not Satisfiable\r\n");
            sb416.Append("Content-Range: bytes */").Append(fileLength).Append("\r\n");
            sb416.Append("Content-Length: 0\r\n");
            // 416 属错误响应，同样走「错误一律关连接」的保守取舍（见 ResolveConnectionHeader）
            KeepAlive = false;
            sb416.Append("Connection: close\r\n\r\n");
            byte[] b416 = Encoding.ASCII.GetBytes(sb416.ToString());
            _Stream.Write(b416, 0, b416.Length);
            _Stream.Flush();
            HeadersWritten = true;
        }

        /// <summary>
        /// 解析单段 Range 头。
        /// <para>
        /// 返回值语义：
        /// <list type="bullet">
        /// <item>false —— 没有 Range 或语法非法（含 <c>long.TryParse</c> 失败）。
        /// 调用方应忽略 Range、按 200 返回整片；以前 TryParse 失败会把出参留成 0 当合法，
        /// 于是 <c>bytes=abc-def</c> 变成 206 + 1 字节。</item>
        /// <item>true 且 <paramref name="unsatisfiable"/> —— 语法合法但区间不存在（416）。</item>
        /// <item>true 且 !unsatisfiable —— 得到闭区间 [start, end]。</item>
        /// </list>
        /// </para>
        /// </summary>
        private static bool TryParseRange(string rangeHeader, long fileLength,
            out long start, out long end, out bool unsatisfiable)
        {
            start = 0;
            end = fileLength - 1;
            unsatisfiable = false;

            // 头名大小写不敏感（RFC 7230）：以前只认小写 bytes=，Bytes=0-1 被整条忽略
            const string prefix = "bytes=";
            if (string.IsNullOrEmpty(rangeHeader))
                return false;

            string header = rangeHeader.Trim();
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            string spec = header.Substring(prefix.Length).Split(',')[0].Trim();
            string[] bounds = spec.Split('-');
            if (bounds.Length != 2)
                return false;          // "bytes=1-2-3" / "bytes=abc-" 之类

            string rawStart = bounds[0].Trim();
            string rawEnd = bounds[1].Trim();

            if (rawStart.Length == 0) {
                // 后缀范围 bytes=-N：最后 N 字节
                if (rawEnd.Length == 0)
                    return false;      // "bytes=-" 没有长度，非法

                long suffix;
                if (!long.TryParse(rawEnd, out suffix))
                    return false;      // "bytes=-abc" 非法 → 忽略 Range，走 200

                if (suffix <= 0 || fileLength <= 0) {
                    unsatisfiable = true;   // "bytes=-0" / 空文件：没有可返回的字节
                    return true;
                }
                if (suffix > fileLength)
                    suffix = fileLength;    // N 超过文件长度：钳到整片
                start = fileLength - suffix;
                end = fileLength - 1;
                return true;
            }

            long first;
            if (!long.TryParse(rawStart, out first))
                return false;          // "bytes=abc-def" 非法 → 忽略 Range，走 200

            long last;
            if (rawEnd.Length == 0) {
                last = fileLength - 1;
            } else if (!long.TryParse(rawEnd, out last)) {
                return false;
            }

            if (first < 0 || last < first || first >= fileLength) {
                unsatisfiable = true;  // 区间反了 / 越界
                return true;
            }

            start = first;
            end = last >= fileLength ? fileLength - 1 : last;
            return true;
        }

        private static string GetStatusText(int status)
        {
            switch (status) {
                case 200: return "OK";
                case 206: return "Partial Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 413: return "Payload Too Large";
                case 416: return "Range Not Satisfiable";
                case 500: return "Internal Server Error";
                case 502: return "Bad Gateway";
                // 未知状态码不能再说成 OK：以前 401/403/502 会发成 "HTTP/1.1 401 OK"
                default: return "Unknown";
            }
        }
    }

    /// <summary>
    /// Origin / Referer 与 Host 的同源判定。
    /// <para>
    /// 两处共用这一份实现，避免口径分叉：
    /// <list type="number">
    /// <item>写接口的来源校验（CSRF）：<c>Origin</c>（退化到 <c>Referer</c>）对 <c>Host</c></item>
    /// <item>CORS 头只在同源时下发（见 <see cref="HttpResponse.SetRequestOrigin"/>）</item>
    /// </list>
    /// </para>
    /// <para>
    /// 限定：<c>Host</c> 由客户端提供，**不是安全边界**，挡不住 curl 伪造（把两个头写成一样即可）。
    /// 这里解决的是「浏览器替用户自动发出的跨站请求」，真正的身份校验仍靠令牌。
    /// </para>
    /// </summary>
    public static class HttpOrigin
    {
        /// <summary>
        /// 从 URL / Origin / Host 里取 <c>host[:port]</c>（转小写）。
        /// <para>
        /// 接受 <c>http://192.168.1.5:5200</c>、<c>192.168.1.5:5200</c>、<c>http://a/b?c</c>；
        /// <c>null</c>（file:// 页面、沙箱 iframe 的 Origin）这类非法值返回空串。
        /// </para>
        /// </summary>
        public static string GetAuthority(string urlOrAuthority)
        {
            if (string.IsNullOrWhiteSpace(urlOrAuthority))
                return string.Empty;

            string s = urlOrAuthority.Trim();

            int scheme = s.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                s = s.Substring(scheme + 3);

            // 去掉路径 / 查询 / 片段，只留 authority
            int cut = s.IndexOfAny(new[] { '/', '?', '#' });
            if (cut >= 0)
                s = s.Substring(0, cut);

            // 去掉 user:pass@
            int at = s.LastIndexOf('@');
            if (at >= 0)
                s = s.Substring(at + 1);

            return s.Trim().ToLowerInvariant();
        }

        /// <summary>
        /// 来源与请求的 <c>Host</c> 是否同源。任一为空或为 <c>null</c> 时返回 false。
        /// </summary>
        public static bool IsSameOrigin(string originOrUrl, string host)
        {
            string a = GetAuthority(originOrUrl);
            string b = GetAuthority(host);
            if (a.Length == 0 || b.Length == 0)
                return false;
            return string.Equals(a, b, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// /stream 传输遥测的请求侧上下文。
    /// <para>
    /// 只承载「LanServer 知道、HttpResponse 不知道」的信息：DataID、User-Agent、
    /// 是否同源，以及进入处理器的时间戳。由 <c>LanServer.HandleStream</c> 在调用
    /// <see cref="HttpResponse.WriteFileRange"/> 前赋给 <see cref="HttpResponse.StreamInfo"/>。
    /// </para>
    /// </summary>
    public class StreamRequestInfo
    {
        /// <summary>影片 DataID；&lt;=0 时日志退化为用文件名（不记完整盘符路径）。</summary>
        public long DataId { get; set; }

        /// <summary>User-Agent 原文；写日志前会清洗并截断到 60 字符。</summary>
        public string UserAgent { get; set; }

        /// <summary>请求是否带 Origin / Referer（带了才参与同源判定）。</summary>
        public bool HasOrigin { get; set; }

        /// <summary>Origin / Referer 与 Host 同源。</summary>
        public bool SameOrigin { get; set; }

        /// <summary>处理器入口的 <see cref="Stopwatch"/> 时间戳，用于 ttfb（不含 HTTP 头解析）。</summary>
        public long StartedTimestamp { get; set; }
    }

    /// <summary>
    /// 一次 /stream 响应的传输遥测样本（纯数据；格式化在 <see cref="StreamTelemetry"/> 里做）。
    /// </summary>
    internal sealed class StreamSample
    {
        public long DataId;
        public string FileName;
        public int Status;
        /// <summary>true = 200 整片（无 Range 或 Range 非法被忽略）。</summary>
        public bool FullRange;
        public long Start;
        public long End;
        public long Total;
        /// <summary>本次计划发送的字节数（= Content-Length）。</summary>
        public long Planned;
        /// <summary>实际写进 socket 的字节数。</summary>
        public long Sent;
        public long ElapsedTicks;
        public long DiskTicks;
        public long SockTicks;
        public long TtfbTicks;
        /// <summary>提前结束的原因；null 表示正常写完。</summary>
        public string Abort;
        public bool HeadOnly;
        public string UserAgent;
        public bool HasOrigin;
        public bool SameOrigin;
        public DateTime BucketTime;
    }

    /// <summary>
    /// /stream 传输遥测：只写日志，不参与任何传输决策。
    /// <para>
    /// 目的：在真实使用中区分「服务端没供上」与「手机端没解出来」。每条日志带
    /// 实际发出字节、总耗时、折算吞吐、首字节时间，以及**分开累计的读盘与写 socket 耗时**，
    /// 这样瓶颈在盘还是在网络一眼可见；提前结束记 <c>aborted_at=已发/计划</c> 与原因。
    /// </para>
    /// <para>
    /// 采样策略：一次 /stream 响应一条（含 HEAD / 416）。计划长度小于 512KB 的响应
    /// （浏览器预探会发大量 1 字节 Range）不逐条记，按「同一 DataID + 同一秒」聚合，
    /// 每秒最多一条，字段为请求数 / 总字节 / 总耗时 / 最大 ttfb。聚合由 1 秒定时器
    /// 落盘，桶空即停表，不在空闲时长期占线程。
    /// </para>
    /// <para>
    /// 本类在 ReelIsle.Core（netstandard2.0）里，不能引用 App.Logger：日志出口由应用层
    /// <c>LanServer.Start</c> 注入 <see cref="Sink"/>（Info 级，Release 下 Debug 不落盘）。
    /// </para>
    /// </summary>
    public static class StreamTelemetry
    {
        /// <summary>
        /// 日志出口。未注入（null）时整条遥测静默——Core 库单独使用时不会写任何东西。
        /// </summary>
        public static Action<string> Sink;

        /// <summary>
        /// 计划长度小于该值的响应按秒聚合。512KB 的依据：正常播放器一次 Range 至少
        /// 几百 KB 到几 MB（256KB 缓冲 × 数块），而预探 / moov 探测是 1 字节到几 KB；
        /// 512KB 能把「预探噪音」和「真实传输」干净分开。
        /// </summary>
        internal const int AggregateBelowBytes = 512 * 1024;

        /// <summary>UA 截断长度。</summary>
        private const int UserAgentMaxLength = 60;

        /// <summary>聚合落盘周期（毫秒）。</summary>
        private const int FlushIntervalMs = 1000;

        private const string Prefix = "[stream] ";

        private static readonly object Gate = new object();

        private static readonly Dictionary<string, Aggregate> Pending =
            new Dictionary<string, Aggregate>(StringComparer.Ordinal);

        private static Timer _flushTimer;

        internal static void Record(StreamSample sample)
        {
            Action<string> sink = Sink;
            if (sink == null || sample == null)
                return;

            try {
                if (ShouldAggregate(sample)) {
                    Enqueue(sample);
                    return;
                }
                Emit(FormatSample(sample), sink);
            } catch {
                // 遥测绝不能影响播放：日志路径上的任何异常都吞掉
            }
        }

        private static bool ShouldAggregate(StreamSample sample)
        {
            if (sample.HeadOnly)
                return false;       // HEAD 每个文件只要一次，逐条更有用
            if (sample.Status == 416)
                return false;       // 范围非法：要看到具体怎么错的
            return sample.Planned < AggregateBelowBytes;
        }

        private static void Enqueue(StreamSample sample)
        {
            long second = sample.BucketTime.Ticks / TimeSpan.TicksPerSecond;
            string key = sample.DataId.ToString(CultureInfo.InvariantCulture)
                + '@' + second.ToString(CultureInfo.InvariantCulture);

            lock (Gate) {
                Aggregate agg;
                if (!Pending.TryGetValue(key, out agg)) {
                    agg = new Aggregate {
                        DataId = sample.DataId,
                        Time = sample.BucketTime,
                        Second = second,
                        Origin = DescribeOrigin(sample)
                    };
                    Pending[key] = agg;
                    EnsureTimerLocked();
                }
                agg.Count++;
                agg.Bytes += sample.Sent;
                agg.Ms += TicksToMs(sample.ElapsedTicks);
                double ttfb = TicksToMs(sample.TtfbTicks);
                if (ttfb > agg.MaxTtfbMs)
                    agg.MaxTtfbMs = ttfb;
                if (sample.Abort != null)
                    agg.Aborts++;
                agg.UserAgent = sample.UserAgent;
            }
        }

        private static void EnsureTimerLocked()
        {
            if (_flushTimer != null)
                return;
            _flushTimer = new Timer(_ => FlushTick(), null, FlushIntervalMs, FlushIntervalMs);
        }

        private static void StopTimerLocked()
        {
            if (_flushTimer == null)
                return;
            _flushTimer.Dispose();
            _flushTimer = null;
        }

        /// <summary>
        /// 把「已结束的那一秒」的桶全部落盘。当前秒的桶再等下一次 tick，保证
        /// 同一秒只出一条、且不会把还在写入的桶提前截断。
        /// </summary>
        private static void FlushTick()
        {
            try {
                List<string> lines = null;
                Action<string> sink = Sink;

                lock (Gate) {
                    if (Pending.Count == 0) {
                        StopTimerLocked();
                        return;
                    }

                    long nowSecond = DateTime.Now.Ticks / TimeSpan.TicksPerSecond;
                    List<string> expiredKeys = null;
                    foreach (KeyValuePair<string, Aggregate> pair in Pending) {
                        if (pair.Value.Second < nowSecond) {
                            if (expiredKeys == null)
                                expiredKeys = new List<string>();
                            expiredKeys.Add(pair.Key);
                        }
                    }
                    if (expiredKeys == null)
                        return;     // 全是当前秒的桶，下一拍再看

                    lines = new List<string>(expiredKeys.Count);
                    foreach (string key in expiredKeys) {
                        lines.Add(FormatAggregate(Pending[key]));
                        Pending.Remove(key);
                    }
                    if (Pending.Count == 0)
                        StopTimerLocked();
                }

                if (sink == null || lines == null)
                    return;
                foreach (string line in lines)
                    Emit(line, sink);
            } catch {
                // 定时器回调里抛异常会终结进程，这里必须兜住
            }
        }

        private static void Emit(string line, Action<string> sink)
        {
            if (line == null || sink == null)
                return;
            try {
                sink(line);
            } catch {
                // 日志器自身的失败不影响传输
            }
        }

        private static string FormatSample(StreamSample s)
        {
            var sb = new StringBuilder(224);
            sb.Append(Prefix);
            sb.Append("id=");
            if (s.DataId > 0)
                sb.Append(s.DataId.ToString(CultureInfo.InvariantCulture));
            else
                sb.Append("file:").Append(Sanitize(s.FileName, 64));

            sb.Append(" range=").Append(DescribeRange(s));
            sb.Append(" status=").Append(s.Status.ToString(CultureInfo.InvariantCulture));
            sb.Append(" sent=").Append(s.Sent.ToString(CultureInfo.InvariantCulture));
            sb.Append(" of=").Append(s.Planned.ToString(CultureInfo.InvariantCulture));

            double ms = TicksToMs(s.ElapsedTicks);
            sb.Append(" ms=").Append(OneDecimal(ms));
            sb.Append(" thr=").Append(OneDecimal(ThroughputMBps(s.Sent, ms))).Append("MB/s");
            sb.Append(" disk=").Append(OneDecimal(TicksToMs(s.DiskTicks))).Append("ms");
            sb.Append(" sock=").Append(OneDecimal(TicksToMs(s.SockTicks))).Append("ms");
            sb.Append(" ttfb=").Append(OneDecimal(TicksToMs(s.TtfbTicks))).Append("ms");
            sb.Append(" ua=\"").Append(Sanitize(s.UserAgent, UserAgentMaxLength)).Append('"');
            sb.Append(" origin=").Append(DescribeOrigin(s));
            sb.Append(" head=").Append(s.HeadOnly ? "1" : "0");

            if (s.Abort == null) {
                sb.Append(" aborted=");
            } else {
                sb.Append(" aborted_at=").Append(s.Sent.ToString(CultureInfo.InvariantCulture))
                  .Append('/').Append(s.Planned.ToString(CultureInfo.InvariantCulture))
                  .Append(" reason=").Append(s.Abort);
            }
            return sb.ToString();
        }

        private static string FormatAggregate(Aggregate a)
        {
            var sb = new StringBuilder(192);
            sb.Append(Prefix).Append("agg=1 id=").Append(a.DataId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" sec=").Append(a.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append(" n=").Append(a.Count.ToString(CultureInfo.InvariantCulture));
            sb.Append(" sent=").Append(a.Bytes.ToString(CultureInfo.InvariantCulture));
            sb.Append(" ms=").Append(OneDecimal(a.Ms));
            sb.Append(" thr=").Append(OneDecimal(ThroughputMBps(a.Bytes, a.Ms))).Append("MB/s");
            sb.Append(" max_ttfb=").Append(OneDecimal(a.MaxTtfbMs)).Append("ms");
            sb.Append(" ua=\"").Append(Sanitize(a.UserAgent, UserAgentMaxLength)).Append('"');
            sb.Append(" origin=").Append(a.Origin);
            sb.Append(" aborted=").Append(a.Aborts.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string DescribeRange(StreamSample s)
        {
            if (s.Status == 416)
                return "416";
            if (s.FullRange)
                return "full";
            return s.Start.ToString(CultureInfo.InvariantCulture) + "-"
                + s.End.ToString(CultureInfo.InvariantCulture) + "/"
                + s.Total.ToString(CultureInfo.InvariantCulture);
        }

        private static string DescribeOrigin(StreamSample s)
        {
            if (!s.HasOrigin)
                return "none";      // curl / 播放器直连不发 Origin，不等于跨站
            return s.SameOrigin ? "same" : "cross";
        }

        /// <summary>
        /// 单行化：换行 / 制表 / 控制字符换成空格，双引号换成单引号（避免 ua="..." 配对被破坏），
        /// 并截断到 <paramref name="maxLength"/>。日志必须一行一条，好 grep。
        /// </summary>
        internal static string Sanitize(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var sb = new StringBuilder(Math.Min(value.Length, maxLength));
            foreach (char c in value) {
                if (sb.Length >= maxLength)
                    break;
                if (c == '\r' || c == '\n' || c == '\t' || c < ' ')
                    sb.Append(' ');
                else if (c == '"')
                    sb.Append('\'');
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static double TicksToMs(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        /// <summary>按 1MB = 1024×1024 字节折算（与「MB/s」在局域网语境里的习惯口径一致）。</summary>
        private static double ThroughputMBps(long bytes, double ms)
        {
            if (ms <= 0)
                return 0;
            return bytes / 1048576.0 / (ms / 1000.0);
        }

        private static string OneDecimal(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }

        private sealed class Aggregate
        {
            public long DataId;
            public DateTime Time;
            public long Second;
            public int Count;
            public long Bytes;
            public double Ms;
            public double MaxTtfbMs;
            public int Aborts;
            public string UserAgent;
            public string Origin;
        }
    }
}
