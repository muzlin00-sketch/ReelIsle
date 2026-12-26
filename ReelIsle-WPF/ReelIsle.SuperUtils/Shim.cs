// 自建 SuperUtils.dll（装配名 SuperUtils，版本 1.2.0.0，无强名称）。
// 实现闭源 SuperUtils.dll 里消费者（SuperControls.Style.dll、ReelIsle 自身、
// plugins\crawlers\*.dll 等）实际引用到的类型 / 成员，用来顶替那份闭源二进制
//（简单名绑定，忽略版本号）。签名一律照原版 Cecil 元数据逐字抄，语义照原版 IL。
// 校验：_buildtools/probe_meta/check-superutils-api.ps1 必须报「缺失 0」。
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Newtonsoft.Json;
using SuperUtils.NetWork.Entity;
using SuperUtils.NetWork.Enums;

namespace SuperUtils.Framework.Logger
{
    public enum Level { None = 0, Error = 1, Warn = 2, Info = 3, Debug = 4 }

    public interface ILogger
    {
        void Error(string str, int lineNumber = 0, string caller = null);
        void Warn(string str, int lineNumber = 0, string caller = null);
        void Info(string str, int lineNumber = 0, string caller = null);
        void Debug(string str, int lineNumber = 0, string caller = null);
    }

    /// <summary>日志基类：级别过滤 + 交给 <see cref="LogPrint"/> 输出（宿主负责接管）。</summary>
    public abstract class AbstractLogger : ILogger
    {
        /// <summary>级别枚举（原实现是嵌套在 AbstractLogger 里的，调用方按嵌套名引用）。</summary>
        public enum Level { None = 0, Error = 1, Warn = 2, Info = 3, Debug = 4 }

        public Level LogLevel { get; set; } = Level.Info;

        public virtual void LogPrint(string str) { }

        public void Error(string str, int lineNumber = 0, string caller = null)
        {
            if (LogLevel >= Level.Error) LogPrint(Format("E", str, lineNumber, caller));
        }

        public void Warn(string str, int lineNumber = 0, string caller = null)
        {
            if (LogLevel >= Level.Warn) LogPrint(Format("W", str, lineNumber, caller));
        }

        public void Info(string str, int lineNumber = 0, string caller = null)
        {
            if (LogLevel >= Level.Info) LogPrint(Format("I", str, lineNumber, caller));
        }

        public void Debug(string str, int lineNumber = 0, string caller = null)
        {
            if (LogLevel >= Level.Debug) LogPrint(Format("D", str, lineNumber, caller));
        }

        public void Error(Exception e)
        {
            if (e != null && LogLevel >= Level.Error) LogPrint(Format("E", e.ToString(), 0, null));
        }

        private static string Format(string level, string str, int lineNumber, string caller)
        {
            string where = string.IsNullOrEmpty(caller) ? string.Empty : caller + "/" + lineNumber;
            return "[" + level + "] [" + where + "] " + str;
        }
    }
}

namespace SuperUtils.Common
{
    public static class JsonUtils
    {
        public static T TryDeserializeObject<T>(string value)
        {
            try { return JsonConvert.DeserializeObject<T>(value); } catch (Exception) { return default; }
        }

        public static string TrySerializeObject(object obj)
        {
            return TrySerializeObject(obj, Formatting.None);
        }

        public static string TrySerializeObject(object value, Formatting formatting)
        {
            try { return JsonConvert.SerializeObject(value, formatting); } catch (Exception) { return string.Empty; }
        }

        public static string ClasstoJson(System.Reflection.TypeInfo[] types)
        {
            try { return JsonConvert.SerializeObject(types); } catch (Exception) { return string.Empty; }
        }
    }

    /// <summary>
    /// 字典 / 集合 / 字符串小工具。
    /// <para>
    /// 原版有 16 个公开成员，这里逐个按原版签名实现（签名取自 Cecil 读原版 DLL，
    /// 语义参照原版 IL）。签名必须逐字一致，否则 CLR 绑定不上：
    /// 例如 <c>GetInt/GetDouble/GetLong/GetString/GetBool</c> 在原版里都有 <c>T1,T2</c> 两个泛型参数
    /// （<c>T2</c> 只用于字典值类型），写成单泛型就仍然 MissingMethodException。
    /// </para>
    /// </summary>
    public static class DataHelper
    {
        /// <summary>泛型重载（历史遗留，保留不删）。</summary>
        public static bool ContainsKeys<T1, T2>(this Dictionary<T1, T2> dict, params T1[] keys)
        {
            if (dict == null || keys == null) return false;
            foreach (T1 key in keys) {
                if (key == null || !dict.ContainsKey(key)) return false;
            }
            return true;
        }

        /// <summary>
        /// 原版签名：<c>ContainsKeys(this Dictionary&lt;string, object&gt;, params string[])</c>。
        /// 语义：字典为空 / keys 为空 <b>返回 false</b>；任一 key 不存在或值为 null 也返回 false。
        /// </summary>
        public static bool ContainsKeys(this Dictionary<string, object> dict, params string[] keys)
        {
            if (dict == null || dict.Count == 0 || keys == null || keys.Length == 0) return false;
            foreach (string key in keys) {
                if (!dict.ContainsKey(key) || dict[key] == null) return false;
            }
            return true;
        }

        public static T2 Get<T1, T2>(this Dictionary<T1, T2> dict, T1 key, T2 defaultValue)
        {
            if (key == null) return defaultValue;
            return (dict != null && dict.ContainsKey(key)) ? dict[key] : defaultValue;
        }

        public static int GetInt<T1, T2>(this Dictionary<T1, T2> dict, T1 key, int defaultValue)
        {
            if (key == null) return defaultValue;
            if (dict == null || !dict.ContainsKey(key)) return defaultValue;
            int value;
            return int.TryParse(ToText(dict[key]), out value) ? value : defaultValue;
        }

        public static double GetDouble<T1, T2>(this Dictionary<T1, T2> dict, T1 key, double defaultValue)
        {
            if (key == null) return defaultValue;
            if (dict == null || !dict.ContainsKey(key)) return defaultValue;
            double value;
            return double.TryParse(ToText(dict[key]), out value) ? value : defaultValue;
        }

        public static long GetLong<T1, T2>(this Dictionary<T1, T2> dict, T1 key, long defaultValue)
        {
            if (key == null) return defaultValue;
            if (dict == null || !dict.ContainsKey(key)) return defaultValue;
            long value;
            return long.TryParse(ToText(dict[key]), out value) ? value : defaultValue;
        }

        public static string GetString<T1, T2>(this Dictionary<T1, T2> dict, T1 key, string defaultValue)
        {
            if (key == null) return defaultValue;
            if (dict == null || !dict.ContainsKey(key)) return defaultValue;
            string value = ToText(dict[key]);
            return value == null ? defaultValue : value;
        }

        public static bool GetBool<T1, T2>(this Dictionary<T1, T2> dict, T1 key, bool defaultValue)
        {
            if (key == null) return defaultValue;
            if (dict == null || !dict.ContainsKey(key)) return defaultValue;
            object value = dict[key];
            return value is bool ? (bool)value : defaultValue;
        }

        /// <summary>把 <paramref name="to_remove"/> 里每个元素从 <paramref name="data"/> 里移除。</summary>
        public static void RemoveMany<T>(this ICollection<T> data, ICollection<T> to_remove)
        {
            if (data == null || to_remove == null) return;
            foreach (T item in to_remove) data.Remove(item);
        }

        /// <summary>读图片元数据查询值（无该项/转换失败给默认值）。</summary>
        public static T GetQueryOrDefault<T>(this BitmapMetadata metadata, string query, T defaultValue)
        {
            if (metadata != null && metadata.ContainsQuery(query))
                return (T)Convert.ChangeType(metadata.GetQuery(query), typeof(T));
            return defaultValue;
        }

        /// <summary>
        /// 给任务加超时（原版：<c>Task.WhenAny</c> + <c>Task.Delay</c>，
        /// 参数为空分别抛 <see cref="ArgumentNullException"/> / <see cref="ArgumentOutOfRangeException"/>，
        /// 超时抛 <see cref="TimeoutException"/>「Time Out!」）。
        /// </summary>
        public static async Task<TResult> TimeoutAfter<TResult>(this Task<TResult> task, TimeSpan timeout)
        {
            if (task == null) throw new ArgumentNullException("task");
            if (timeout == TimeSpan.Zero) throw new ArgumentOutOfRangeException("timeout");
            using (CancellationTokenSource timeoutCancellationTokenSource = new CancellationTokenSource()) {
                Task completedTask = await Task.WhenAny(task, Task.Delay(timeout, timeoutCancellationTokenSource.Token));
                if (completedTask == task) {
                    timeoutCancellationTokenSource.Cancel();
                    return await task;
                }
                throw new TimeoutException("Time Out!");
            }
        }

        /// <summary>
        /// 判断 <paramref name="dir"/> 与已有路径集合是否相交（按 IL 复刻）：
        /// 集合或 dir 为空返回 false；遍历集合，第一个与 dir 互相包含的项，
        /// 目录不同则返回 true，目录相同则返回「集合里的文件名（含扩展名，小写）是否等于 dir 的裸文件名」。
        /// </summary>
        public static bool IsIntersectWith(this ICollection<string> collections, string dir)
        {
            if (collections == null || collections.Count <= 0 || string.IsNullOrEmpty(dir)) return false;

            List<string> names = collections.Select(item => Path.GetFileName(item).ToLower()).ToList();

            string dirName;
            string fileName;
            try {
                dirName = Path.GetDirectoryName(dir).ToLower();
                fileName = Path.GetFileNameWithoutExtension(dir);
            } catch (Exception) {
                return false;
            }
            if (string.IsNullOrEmpty(dirName) || string.IsNullOrEmpty(fileName)) return false;

            foreach (string item in collections) {
                if (item.IndexOf(dir) < 0 && dir.IndexOf(item) < 0) continue;

                string itemDirName;
                try {
                    itemDirName = Path.GetDirectoryName(item).ToLower();
                } catch (Exception) {
                    continue;
                }
                if (!string.Equals(dirName, itemDirName)) return true;
                return names.Contains(fileName);
            }
            return false;
        }

        /// <summary>
        /// 自然排序：把数字段用 '0'、非数字段用 '\uffff' 左填充到最长串长度后排序，
        /// 再还原成原始字符串（按 IL 复刻）。
        /// </summary>
        public static IEnumerable<string> CustomSort(this IEnumerable<string> list)
        {
            if (list == null || list.Count() == 0) return new string[0];
            try {
                int maxLen = list.Select(s => s.Length).Max();
                return list
                    .Select(s => new {
                        OrgStr = s,
                        SortStr = Regex.Replace(
                            s,
                            @"(\d+)|(\D+)",
                            m => m.Value.PadLeft(maxLen, char.IsDigit(m.Value[0]) ? '0' : '\uffff')),
                    })
                    .OrderBy(x => x.SortStr)
                    .Select(x => x.OrgStr);
            } catch (Exception) {
                return new string[0];
            }
        }

        /// <summary>
        /// 返回任一子串首次出现的下标（忽略大小写），都没命中返回 -1。
        /// 子串为空时：<paramref name="str"/> 也为空返回 0，否则跳过。
        /// </summary>
        public static int IndexOfAnyString(this string str, string[] parameter)
        {
            if (str == null || parameter == null || parameter.Length == 0) return -1;
            foreach (string item in parameter) {
                if (string.IsNullOrEmpty(item)) {
                    if (string.IsNullOrEmpty(str)) return 0;
                    continue;
                }
                int index = str.IndexOf(item, StringComparison.CurrentCultureIgnoreCase);
                if (index >= 0) return index;
            }
            return -1;
        }

        /// <summary>把 <c>\uXXXX</c> 转义还原成字符（忽略大小写）。</summary>
        public static string Unicode2String(string unicode)
        {
            if (string.IsNullOrEmpty(unicode)) return string.Empty;
            try {
                return Regex.Replace(
                    unicode,
                    @"\\u([0-9A-F]{4})",
                    x => string.Empty + Convert.ToChar(Convert.ToUInt16(x.Result("$1"), 16)),
                    RegexOptions.IgnoreCase | RegexOptions.Compiled);
            } catch (Exception) {
                return string.Empty;
            }
        }

        /// <summary>对象 → JSON → <c>Dictionary&lt;string, TValue&gt;</c>（失败返回 null）。</summary>
        public static Dictionary<string, TValue> ToDictionary<TValue>(object obj)
        {
            return JsonUtils.TryDeserializeObject<Dictionary<string, TValue>>(JsonUtils.TrySerializeObject(obj));
        }

        /// <summary>取计数最大的键（空字典返回 null）。注意返回类型是 object，不是 T。</summary>
        public static object TryGetMaxCountKey<T>(Dictionary<T, int> dict)
        {
            if (dict == null || dict.Count == 0) return null;
            try {
                return dict.FirstOrDefault(x => x.Value == dict.Values.Max()).Key;
            } catch (Exception) {
                return null;
            }
        }

        /// <summary>
        /// 原版直接对值调 <c>ToString()</c>（值为 null 会 NRE）。这里改为 null 安全的取值，
        /// 值不合法时统一落到调用方给的默认值，避免为同一份数据抛异常。
        /// </summary>
        private static string ToText<T>(T value)
        {
            object boxed = value;
            return boxed == null ? null : boxed.ToString();
        }
    }

    public static class KeyBoardHelper
    {
        public static bool IsDigitOrNumberKey(Key key)
        {
            return (key >= Key.D0 && key <= Key.D9) || (key >= Key.NumPad0 && key <= Key.NumPad9);
        }
    }
}

namespace SuperUtils.CustomEventArgs
{
    public class MessageCallBackEventArgs : EventArgs
    {
        public string Message;

        public MessageCallBackEventArgs(string message)
        {
            Message = message;
        }
    }
}

namespace SuperUtils.Values
{
    /// <summary>
    /// 跨模块常量（原版是普通类，不是静态类）。
    /// <para>
    /// <c>Separator</c> 是 <c>const char</c> = U+0007（BEL），<c>SeparatorString</c> 是
    /// <b>可变静态字段</b>（不是属性也不是常量）——刮削插件按 <c>ldsfld</c> 读它，
    /// 写成属性/常量会 MissingFieldException。
    /// </para>
    /// </summary>
    public class ConstValues
    {
        public const char Separator = '\u0007';

        public static string SeparatorString = Separator.ToString();

        public const string FILTER_JSON = "*.json|*.json";
    }
}

namespace SuperUtils.Framework.MarkDown
{
    /// <summary>极简 MarkDown → FlowDocument：按行切段，空行分段，保留原文。</summary>
    public class MarkDown
    {
        public const int DEFAULT_FONT_SIZE = 14;
        public List<int> FontSize { get; set; } = new List<int>();

        public static FlowDocument Parse(string str)
        {
            FlowDocument document = new FlowDocument();
            if (string.IsNullOrEmpty(str)) return document;

            string[] lines = str.Replace("\r\n", "\n").Split('\n');
            Paragraph paragraph = new Paragraph();
            foreach (string line in lines) {
                if (string.IsNullOrWhiteSpace(line)) {
                    if (paragraph.Inlines.Count > 0) {
                        document.Blocks.Add(paragraph);
                        paragraph = new Paragraph();
                    }
                    continue;
                }
                if (paragraph.Inlines.Count > 0) paragraph.Inlines.Add(new LineBreak());
                paragraph.Inlines.Add(new Run(line.TrimEnd()));
            }
            if (paragraph.Inlines.Count > 0) document.Blocks.Add(paragraph);
            return document;
        }
    }
}

namespace SuperUtils.Framework.ORM.Utils
{
    public static class SqlStringFormat
    {
        public static string HandleNewLine(string str)
        {
            if (string.IsNullOrEmpty(str)) return string.Empty;
            return str.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ");
        }

        public static string Format(object obj)
        {
            if (obj == null) return string.Empty;
            return HandleNewLine(obj.ToString()).Replace("'", "''");
        }

        public static string FormatQuote(string str)
        {
            if (string.IsNullOrEmpty(str)) return string.Empty;
            return "'" + Format(str) + "'";
        }

        public static string CleanSqlString(string str)
        {
            if (str == null) return string.Empty;
            return System.Text.RegularExpressions.Regex.Replace(str, @"[\s']", "");
        }

        public static string ToProperSql(string sql, bool toUpper)
        {
            if (sql == null) return string.Empty;
            string result = sql.Replace("'", "");
            return toUpper ? result.ToUpper() : result;
        }
    }
}

namespace SuperUtils.IO
{
    public static class FileHelper
    {
        public static string DEFAULT_CONFIG_JSON_NAME = "config.json";

        // 注意：这四个在原实现里是**属性**（控件库按 get_XXX 调用），写成字段会 MissingMethodException。
        public static string PICTURE_EXTENSIONS { get; } = ".jpg|.jpeg|.png|.bmp|.gif|.webp";
        public static List<string> PICTURE_EXTENSIONS_LIST { get; } = new List<string>() { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp" };
        public static string VIDEO_EXTENSIONS { get; } = ".mp4|.mkv|.avi|.wmv|.mov|.rmvb|.flv|.ts|.m2ts|.iso";
        public static List<string> VIDEO_EXTENSIONS_LIST { get; } = new List<string>() { ".mp4", ".mkv", ".avi", ".wmv", ".mov", ".rmvb", ".flv", ".ts", ".m2ts", ".iso" };

        public static bool ByteArrayToFile(byte[] byteArray, string fileName)
        {
            try {
                if (byteArray == null || string.IsNullOrEmpty(fileName)) return false;
                string dir = Path.GetDirectoryName(fileName);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(fileName, byteArray);
                return true;
            } catch (Exception) { return false; }
        }

        public static string FindWithExt(string path, List<string> exts)
        {
            try {
                if (string.IsNullOrEmpty(path) || exts == null) return null;
                foreach (string ext in exts) {
                    string candidate = path + ext;
                    if (File.Exists(candidate)) return candidate;
                }
                return null;
            } catch (Exception) { return null; }
        }

        public static bool TryGetAllFiles(string path, string pattern, SearchOption option, out string[] files)
        {
            files = new string[0];
            try {
                if (!Directory.Exists(path)) return false;
                files = Directory.GetFiles(path, string.IsNullOrEmpty(pattern) ? "*" : pattern, option);
                return true;
            } catch (Exception) { return false; }
        }

        public static string[] TryGetAllFiles(string path, string pattern, SearchOption option)
        {
            TryGetAllFiles(path, pattern, option, out string[] files);
            return files;
        }

        public static string TryReadFile(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : string.Empty; } catch (Exception) { return string.Empty; }
        }

        public static void TryWriteToFile(string filePath, string content, Encoding encoding)
        {
            try {
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(filePath, content, encoding ?? Encoding.UTF8);
            } catch (Exception) { }
        }

        public static bool TryDeleteFile(string path, Action<Exception> errorCallBack = null)
        {
            try {
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            } catch (Exception ex) {
                errorCallBack?.Invoke(ex);
                return false;
            }
        }

        public static bool TryOpenPath(string dir)
        {
            try {
                if (!Directory.Exists(dir)) return false;
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
                return true;
            } catch (Exception) { return false; }
        }

        public static bool TryOpenFile(string filename)
        {
            try {
                if (!File.Exists(filename)) return false;
                Process.Start(new ProcessStartInfo(filename) { UseShellExecute = true });
                return true;
            } catch (Exception) { return false; }
        }

        public static bool TryOpenUrl(string url, Action<Exception> callBack = null)
        {
            try {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return true;
            } catch (Exception ex) {
                callBack?.Invoke(ex);
                return false;
            }
        }

        /// <summary>
        /// 原版签名：<c>TryOpenUrl(string, Action&lt;string&gt;)</c>。
        /// 只有 http/https 的地址才真的打开；否则回调传 "not proper url"，异常时回调传异常消息，
        /// 两种情况都返回 false（按原版 IL 复刻）。闭源控件库按这个签名调用。
        /// </summary>
        public static bool TryOpenUrl(string url, Action<string> callBack)
        {
            if (string.IsNullOrEmpty(url)) return false;
            try {
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) {
                    Process.Start(url);
                    return true;
                }
                callBack?.Invoke("not proper url");
            } catch (Exception ex) {
                callBack?.Invoke(ex.Message);
            }
            return false;
        }
    }

    public static class DirHelper
    {
        public static bool TryCreateDirectory(string dir, Action<Exception> errorCallBack = null)
        {
            try {
                if (Directory.Exists(dir)) return true;
                Directory.CreateDirectory(dir);
                return true;
            } catch (Exception ex) {
                errorCallBack?.Invoke(ex);
                return false;
            }
        }

        public static bool TryDelete(string dir, bool recursive = false)
        {
            try {
                if (!Directory.Exists(dir)) return false;
                Directory.Delete(dir, recursive);
                return true;
            } catch (Exception) { return false; }
        }
    }

    public static class ClipBoard
    {
        public static bool TrySetDataObject(object o)
        {
            try {
                Clipboard.SetDataObject(o, true);
                return true;
            } catch (Exception) { return false; }
        }
    }
}

namespace SuperUtils.Media
{
    public static class ImageHelper
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern bool DestroyIcon(IntPtr handle);

        public static BitmapImage BitmapImageFromFile(string filepath, int DecodePixelWidth = 0)
        {
            try {
                if (!File.Exists(filepath)) return null;
                BitmapImage image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                if (DecodePixelWidth > 0) image.DecodePixelWidth = DecodePixelWidth;
                image.UriSource = new Uri(filepath, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            } catch (Exception) { return null; }
        }

        public static BitmapImage ImageFromUri(string uri, double DecodePixelWidth = 0)
        {
            return ImageFromUri(uri, UriKind.RelativeOrAbsolute, DecodePixelWidth);
        }

        public static BitmapImage ImageFromUri(string uri, UriKind uriKind, double DecodePixelWidth = 0)
        {
            try {
                BitmapImage image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                if (DecodePixelWidth > 0) image.DecodePixelWidth = (int)DecodePixelWidth;
                image.UriSource = new Uri(uri, uriKind);
                image.EndInit();
                image.Freeze();
                return image;
            } catch (Exception) { return null; }
        }

        public static Bitmap ImageSourceToBitmap(ImageSource imageSource)
        {
            try {
                BitmapSource source = imageSource as BitmapSource;
                if (source == null) return null;
                using (MemoryStream stream = new MemoryStream()) {
                    PngBitmapEncoder encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(source));
                    encoder.Save(stream);
                    stream.Position = 0;
                    return new Bitmap(stream);
                }
            } catch (Exception) { return null; }
        }

        public static Icon BitmapToIcon(Bitmap bmp, ref IntPtr Hicon)
        {
            try {
                if (bmp == null) return null;
                Hicon = bmp.GetHicon();
                return Icon.FromHandle(Hicon);
            } catch (Exception) { return null; }
        }
    }
}

namespace SuperUtils.Reflections
{
    public static class ReflectionHelper
    {
        public static object TryCreateInstance(Type type, object[] args)
        {
            try { return type == null ? null : Activator.CreateInstance(type, args); } catch (Exception) { return null; }
        }

        public static object TryCreateInstance(Type type, int ctorIndex, object[] args)
        {
            try {
                if (type == null) return null;
                var ctors = type.GetConstructors();
                if (ctorIndex < 0 || ctorIndex >= ctors.Length) return null;
                return ctors[ctorIndex].Invoke(args);
            } catch (Exception) { return null; }
        }

        public static System.Reflection.Assembly TryLoadAssembly(string path)
        {
            try { return File.Exists(path) ? System.Reflection.Assembly.LoadFrom(path) : null; } catch (Exception) { return null; }
        }
    }
}

namespace SuperUtils.Security
{
    public enum SHAType { SHA1, SHA256, SHA384, SHA512, MD5 }

    public static class Encrypt
    {
        public static string TryGetFileMD5(string filename)
        {
            try {
                if (!File.Exists(filename)) return string.Empty;
                using (MD5 md5 = MD5.Create())
                using (FileStream stream = File.OpenRead(filename)) {
                    byte[] hash = md5.ComputeHash(stream);
                    StringBuilder builder = new StringBuilder();
                    foreach (byte b in hash) builder.Append(b.ToString("x2"));
                    return builder.ToString();
                }
            } catch (Exception) { return string.Empty; }
        }
    }
}

namespace SuperUtils.Systems
{
    public static class Win32Helper
    {
        public const int WM_COPYDATA = 0x004A;

        /// <summary>WM_COPYDATA 载荷。原实现是 Win32Helper 的嵌套结构，控件库按嵌套名引用。</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct CopyDataStruct
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern int SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref CopyDataStruct lParam);

        public static void SendArgs(IntPtr targetHWnd, string args)
        {
            if (string.IsNullOrEmpty(args)) return;
            CopyDataStruct data = new CopyDataStruct();
            data.lpData = Marshal.StringToHGlobalUni(args);
            data.cbData = (args.Length + 1) * 2;
            try {
                SendMessage(targetHWnd, WM_COPYDATA, IntPtr.Zero, ref data);
            } catch (Exception) { } finally {
                Marshal.FreeHGlobal(data.lpData);
            }
        }

        public static double GetCpuUsage(Process process)
        {
            try {
                if (process == null) return 0;
                return process.TotalProcessorTime.TotalMilliseconds;
            } catch (Exception) { return 0; }
        }
    }
}

namespace SuperUtils.NetWork.Enums
{
    public enum HttpMode { String = 0, Header = 1, Stream = 2 }
    public enum ProxyMode { None = 0, System = 1, Custom = 2 }
    public enum ProxyProtocol { HTTP = 0, SOCKS = 1 }
}

namespace SuperUtils.NetWork.Entity
{
    public class HttpResult
    {
        public const string DEFAULT_ERROR_MSG = "HTTP NOT OK";

        public bool Success { get; set; }
        public string Error { get; set; } = DEFAULT_ERROR_MSG;
        public string SourceCode { get; set; } = string.Empty;
        public byte[] FileByte { get; set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.Forbidden;
        public System.Net.Http.Headers.HttpResponseHeaders Headers { get; set; }
    }

    public class RequestHeader
    {
        public const double DEFAULT_TIMEOUT = 10000;

        public HttpMethod Method { get; set; } = HttpMethod.Get;
        public bool AllowAutoRedirect { get; set; } = true;
        public double TimeOut { get; set; } = DEFAULT_TIMEOUT;
        public HttpContent RequestBody { get; set; }
        public IWebProxy WebProxy { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

        public override string ToString()
        {
            return "Method: " + Method + " TimeOut: " + TimeOut + " Headers: " + Headers?.Count;
        }
    }
}

namespace SuperUtils.NetWork.Crawler
{
    /// <summary>
    /// 抓取请求头。
    /// <para>
    /// 原版是「实例构造 <c>CrawlerHeader(IWebProxy)</c> + 实例只读属性 <c>Default</c>」。
    /// 闭源 <c>SuperControls.Style.Plugin.Crawler.CrawlerHeader</c> 的静态构造就是这样取 GitHub
    /// 请求头的：<c>new SuperUtils.NetWork.Crawler.CrawlerHeader(proxy).Default</c>。
    /// </para>
    /// <para>
    /// 重建时误写成「无参构造 + 静态属性」，编译期不报错（ReelIsle 自己不用这个类型），
    /// 运行时插件中心窗口一打开就抛
    /// <c>MissingMethodException: 找不到方法 "Void SuperUtils.NetWork.Crawler.CrawlerHeader..ctor(System.Net.IWebProxy)"</c>，
    /// 外层还包着 TypeInitializationException，表现为「插件中心点了就程序异常」（见踩坑约定 #38）。
    /// </para>
    /// </summary>
    public class CrawlerHeader
    {
        public const string DEFAULT_USER_AGENT =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

        private readonly IWebProxy webProxy;

        public CrawlerHeader() { }

        public CrawlerHeader(IWebProxy webProxy)
        {
            this.webProxy = webProxy;
        }

        public RequestHeader Default {
            get {
                return new RequestHeader() {
                    WebProxy = webProxy,
                    Headers = new Dictionary<string, string>() {
                        { "User-Agent", DEFAULT_USER_AGENT },
                    },
                };
            }
        }
    }
}

namespace SuperUtils.NetWork
{
    public static class NetUtils
    {
        public static bool IsProperUrl(string source)
        {
            return Uri.TryCreate(source, UriKind.Absolute, out Uri uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        public static Uri TryGetUri(string url)
        {
            try { return new Uri(url); } catch (Exception) { return null; }
        }

        public static Uri TryGetUri(string baseurl, string url)
        {
            try { return new Uri(new Uri(baseurl), url); } catch (Exception) { return null; }
        }

        public static string ToProperUrl(string url, bool appendSplit = false)
        {
            if (string.IsNullOrEmpty(url)) return string.Empty;
            string result = url.Trim();
            if (appendSplit && !result.EndsWith("/")) result += "/";
            return result;
        }

        public static string GetLocalIPAddress() { return string.Empty; }
        public static bool IsPortInUse(int port) { return false; }
    }

    public class SuperWebProxy
    {
        public static IWebProxy SystemWebProxy { get; } = WebRequest.GetSystemWebProxy();

        public ProxyMode ProxyMode { get; set; }
        public string Server { get; set; }
        public int Port { get; set; }
        public string UserName { get; set; }
        public string Pwd { get; set; }
        public ProxyProtocol ProxyProtocol { get; set; }
        public ICredentials Credentials { get; set; }

        public IWebProxy GetWebProxy()
        {
            try {
                switch (ProxyMode) {
                    case ProxyMode.System: return SystemWebProxy;
                    case ProxyMode.Custom:
                        WebProxy proxy = new WebProxy(Server, Port);
                        if (!string.IsNullOrEmpty(UserName))
                            proxy.Credentials = new NetworkCredential(UserName, Pwd);
                        return proxy;
                    default: return null;
                }
            } catch (Exception) { return null; }
        }
    }

    public static class HttpClient
    {
        public static Task<HttpResult> Get(string Url, RequestHeader header, HttpMode httpMode = HttpMode.String)
        {
            return Send(Url, header, httpMode, false, 0);
        }

        public static Task<HttpResult> Get(string Url, RequestHeader header, HttpMode httpMode, bool ignoreCertVal, int timeOut)
        {
            return Send(Url, header, httpMode, ignoreCertVal, timeOut);
        }

        public static Task<HttpResult> Post(string Url, RequestHeader header, HttpMode httpMode, bool ignoreCertVal = false)
        {
            if (header != null) header.Method = HttpMethod.Post;
            return Send(Url, header, httpMode, ignoreCertVal, 0);
        }

        public static Task<HttpResult> Post(string Url, RequestHeader header, HttpMode httpMode, bool ignoreCertVal, int timeOut)
        {
            if (header != null) header.Method = HttpMethod.Post;
            return Send(Url, header, httpMode, ignoreCertVal, timeOut);
        }

        private static async Task<HttpResult> Send(string url, RequestHeader header, HttpMode httpMode, bool ignoreCertVal, int timeOut)
        {
            HttpResult result = new HttpResult();
            try {
                HttpClientHandler handler = new HttpClientHandler() { AllowAutoRedirect = header?.AllowAutoRedirect ?? true };
                if (ignoreCertVal) {
                    handler.ServerCertificateCustomValidationCallback = (a, b, c, d) => true;
                }
                if (header?.WebProxy != null) handler.Proxy = header.WebProxy;

                using (System.Net.Http.HttpClient client = new System.Net.Http.HttpClient(handler)) {
                    if (timeOut > 0) client.Timeout = TimeSpan.FromMilliseconds(timeOut);
                    else if (header != null && header.TimeOut > 0) client.Timeout = TimeSpan.FromMilliseconds(header.TimeOut);

                    HttpRequestMessage request = new HttpRequestMessage(header?.Method ?? HttpMethod.Get, url);
                    if (header?.RequestBody != null) request.Content = header.RequestBody;
                    if (header?.Headers != null) {
                        foreach (KeyValuePair<string, string> kv in header.Headers) {
                            if (!request.Headers.TryAddWithoutValidation(kv.Key, kv.Value))
                                request.Content?.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }
                    }

                    HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
                    result.StatusCode = response.StatusCode;
                    result.Headers = response.Headers;
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    result.FileByte = bytes;
                    if (httpMode == HttpMode.String || httpMode == HttpMode.Header)
                        result.SourceCode = Encoding.UTF8.GetString(bytes);
                }
            } catch (Exception ex) {
                result.Error = ex.Message;
            }
            return result;
        }
    }

    public static class HttpHelper
    {
        public static void SetCertificatePolicy()
        {
            ServicePointManager.ServerCertificateValidationCallback = (a, b, c, d) => true;
        }

        public static async Task<HttpResult> AsyncDownLoadFile(string Url, RequestHeader header)
        {
            HttpResult result = await HttpClient.Get(Url, header, HttpMode.Stream).ConfigureAwait(false);
            if (result.StatusCode != HttpStatusCode.OK)
                throw new WebException("下载失败: " + result.StatusCode);
            return result;
        }
    }
}

namespace SuperUtils.WPF.Entity
{
    public class ObservableString : INotifyPropertyChanged
    {
        private string _value;

        public ObservableString(string value) { _value = value; }

        public string Value
        {
            get { return _value; }
            set {
                if (_value == value) return;
                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public override string ToString() { return _value; }
        public override bool Equals(object obj) { return obj is ObservableString other && other._value == _value; }
        public override int GetHashCode() { return _value == null ? 0 : _value.GetHashCode(); }
    }
}

namespace SuperUtils.WPF.VieModel
{
    /// <summary>命令包装（控件库用 <c>RelayCommand&lt;T&gt;</c> 绑定按钮）。</summary>
    public class RelayCommand<T> : ICommand
    {
        private readonly Action<T> _execute;
        private readonly Func<T, bool> _canExecute;

        public RelayCommand(Action<T> execute) : this(execute, null) { }

        public RelayCommand(Action<T> execute, Func<T, bool> canExecute)
        {
            _execute = execute;
            _canExecute = canExecute;
        }

        public event EventHandler CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }

        public bool CanExecute(object parameter)
        {
            return _canExecute == null || _canExecute(Cast(parameter));
        }

        public void Execute(object parameter)
        {
            _execute?.Invoke(Cast(parameter));
        }

        private static T Cast(object parameter)
        {
            if (parameter is T typed) return typed;
            return default;
        }
    }

    public abstract class ViewModelBase : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public virtual void Init() { }

        public void RaisePropertyChanged(string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public static class DataExtension
    {
        public static void TryRemoveFirst<TSource>(this Collection<TSource> source, Func<TSource, bool> predicate)
        {
            if (source == null || predicate == null) return;
            for (int i = 0; i < source.Count; i++) {
                if (predicate(source[i])) {
                    source.RemoveAt(i);
                    return;
                }
            }
        }

        public static int FindIndex<TSource>(this Collection<TSource> source, Func<TSource, bool> predicate)
        {
            if (source == null || predicate == null) return -1;
            for (int i = 0; i < source.Count; i++) {
                if (predicate(source[i])) return i;
            }
            return -1;
        }
    }

    public class DataLoader
    {
        public static DispatcherOperation InvokeLoadData<T>(ICollection<T> collections, T data, DispatcherPriority priority = DispatcherPriority.Background)
        {
            return Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => {
                if (collections != null && data != null) collections.Add(data);
            }), priority);
        }
    }
}

namespace SuperUtils.WPF.VisualTools
{
    public static class VisualHelper
    {
        public const string ZH_CN = "zh-CN";
        public const string EN_US = "en-US";
        public static readonly Dictionary<string, System.Windows.Media.FontFamily> SYSTEM_FONT_FAMILIES = new Dictionary<string, System.Windows.Media.FontFamily>();

        public static T FindElementByName<T>(FrameworkElement element, string childName) where T : FrameworkElement
        {
            if (element == null || string.IsNullOrEmpty(childName)) return null;
            try {
                DependencyObject child = element.FindName(childName) as DependencyObject;
                if (child is T typed) return typed;
                return FindVisualChildByName<T>(element, childName);
            } catch (Exception) { return null; }
        }

        private static T FindVisualChildByName<T>(DependencyObject parent, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++) {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed && typed.Name == name) return typed;
                T result = FindVisualChildByName<T>(child, name);
                if (result != null) return result;
            }
            return null;
        }

        public static System.Windows.Media.Brush HexStringToBrush(string hexString)
        {
            try {
                if (string.IsNullOrEmpty(hexString)) return null;
                object converted = System.Windows.Media.ColorConverter.ConvertFromString(hexString);
                return converted is System.Windows.Media.Color color ? new SolidColorBrush(color) : null;
            } catch (Exception) { return null; }
        }

        public static SolidColorBrush RGBAToBrush(string[] args)
        {
            try {
                if (args == null || args.Length < 3) return null;
                byte r = byte.Parse(args[0]);
                byte g = byte.Parse(args[1]);
                byte b = byte.Parse(args[2]);
                byte a = args.Length > 3 ? byte.Parse(args[3]) : (byte)255;
                return new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
            } catch (Exception) { return null; }
        }

        public static void SetElementFocus(FrameworkElement element)
        {
            try { element?.Focus(); } catch (Exception) { }
        }

        public static DependencyObject FindChild(DependencyObject parent, string name)
        {
            return FindElementByName<FrameworkElement>(parent as FrameworkElement, name);
        }

        public static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++) {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed) return typed;
                T result = FindChild<T>(child);
                if (result != null) return result;
            }
            return null;
        }

        public static IEnumerable<T> FindVisualChildren<T>(DependencyObject obj) where T : DependencyObject
        {
            if (obj == null) yield break;
            int count = VisualTreeHelper.GetChildrenCount(obj);
            for (int i = 0; i < count; i++) {
                DependencyObject child = VisualTreeHelper.GetChild(obj, i);
                if (child is T typed) yield return typed;
                foreach (T grandChild in FindVisualChildren<T>(child)) yield return grandChild;
            }
        }
    }
}
