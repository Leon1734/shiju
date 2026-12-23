using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using QuoteWidget.Models;

namespace QuoteWidget.Services;

/// <summary>
/// 「拾取」服务：在任意应用里复制一句话，一键收进自己的词库「我的拾句」，
/// 出处自动取自前台窗口标题。文件由本服务整文件重写管理，格式与
/// QuoteRepository.ParseBankFile 兼容，因此拾到的句子会自动成为挂件词库里的
/// 自定义分类 custom:我的拾句（用户也可以手动编辑该文件）。
/// </summary>
public sealed class PickService
{
    public const string BankFileName = "我的拾句.md";
    public const string Category = "custom:我的拾句";

    private const string DuplicateMessage = "这句已经在「我的拾句」里了";
    private const int MaxTextLength = 300;
    private const int MaxSourceLength = 40;

    /// <summary>拾取结果。</summary>
    public sealed record PickResult(bool Success, string Message, Quote? Quote);

    /// <summary>全局单例：文件 = QuoteRepository.BankDir\我的拾句.md</summary>
    public static PickService Instance { get; } = new();

    private readonly string _filePath;

    /// <summary>供测试注入文件路径（所在目录会自动创建）。</summary>
    public PickService(string bankFilePath)
    {
        _filePath = bankFilePath;
    }

    private PickService() : this(Path.Combine(QuoteRepository.BankDir, BankFileName)) { }

    /// <summary>「我的拾句」文件的完整路径。</summary>
    public string FilePath => _filePath;

    /// <summary>任何增删改后触发（UI 线程）。主开发订阅后重新加载词库。</summary>
    public event Action? Changed;

    // ———————— 纯函数 ————————

    /// <summary>
    /// 规范化剪贴板文本，无有效文本返回 null：
    /// ①统一换行；②每行去首尾空白并去掉行首引用符号（&gt;、-、*、•、#、| 及其后的空格）；
    /// ③去掉整段最外层成对引号（“” 「」 "" ''）；④删除空行；⑤超过 3 行合并为一行（空格连接）；
    /// ⑥行内连续空白合并为一个空格；⑦总长超过 300 字截断为 300 字加"…"。
    /// </summary>
    public static string? NormalizeText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n');      // ① 统一换行
        var lines = text.Split('\n').Select(StripLinePrefix).ToList(); // ② 逐行去空白与引用符号

        while (StripOutermostQuotes(lines)) { }                        // ③ 去整段最外层成对引号

        lines = lines.Where(l => l.Length > 0).ToList();               // ④ 删除空行
        if (lines.Count == 0) return null;

        if (lines.Count > 3)                                           // ⑤ 超过 3 行合并为一行
            lines = [string.Join(" ", lines)];

        for (int i = 0; i < lines.Count; i++)                          // ⑥ 连续空白合并为一个空格
            lines[i] = Regex.Replace(lines[i], @"\s+", " ").Trim();

        lines = lines.Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;

        var result = string.Join("\n", lines);
        if (result.Length > MaxTextLength)                             // ⑦ 截断
            result = result[..MaxTextLength] + "…";
        return result;
    }

    /// <summary>去掉行首的引用符号（&gt;、-、*、•、#、| 及其后的空格），可连续多层（如引用里的列表）。</summary>
    private static string StripLinePrefix(string line)
    {
        var t = line.Trim();
        while (t.Length > 0 && t[0] is '>' or '-' or '*' or '•' or '#' or '|')
            t = t[1..].TrimStart();
        return t;
    }

    /// <summary>整段首尾是成对引号时剥掉一层；剥掉了一层返回 true（外层循环反复调用）。</summary>
    private static bool StripOutermostQuotes(List<string> lines)
    {
        int first = lines.FindIndex(l => l.Length > 0);
        int last = lines.FindLastIndex(l => l.Length > 0);
        if (first < 0 || (first == last && lines[first].Length < 2)) return false;
        bool paired = (lines[first][0], lines[last][^1]) switch
        {
            ('“', '”') => true,
            ('「', '」') => true,
            ('"', '"') => true,
            ('\'', '\'') => true,
            _ => false
        };
        if (!paired) return false;
        lines[last] = lines[last][..^1];
        lines[first] = lines[first][1..];
        return true;
    }

    /// <summary>已知应用名后缀（按 " - " 分段后整段精确匹配，忽略大小写）。</summary>
    private static readonly HashSet<string> KnownAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "google chrome", "microsoft edge", "edge", "mozilla firefox", "firefox",
        "notepad", "记事本", "visual studio", "visual studio code", "vs code", "code",
        "windows terminal", "powershell", "cmd", "word", "excel", "powerpoint", "outlook",
        "wps", "wps office", "typora", "obsidian", "pdf", "adobe acrobat", "adobe reader",
        "微信", "wechat", "qq", "浏览器", "zcode", "intellij idea", "pycharm", "idea"
    };

    /// <summary>
    /// 从窗口标题提取出处：先去掉零宽字符；按 " - " 分段，从末尾反复剥掉已知应用名后缀，
    /// 取剩余的最后一段；超过 40 字截断加"…"；空标题 → ""。
    /// </summary>
    public static string SourceFromWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var cleaned = new string(title.Where(c => !IsZeroWidth(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return "";

        var segments = cleaned.Split([" - "], StringSplitOptions.None);
        int last = segments.Length - 1;
        while (last >= 0 && KnownAppNames.Contains(segments[last].Trim()))
            last--;
        var source = last >= 0 ? segments[last].Trim() : "";
        if (source.Length > MaxSourceLength)
            source = source[..MaxSourceLength] + "…";
        return source;
    }

    /// <summary>零宽字符（零宽空格 / 连接符 / BOM 等），从窗口标题里剔除。</summary>
    private static bool IsZeroWidth(char c) =>
        c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060' or '\u180E';

    /// <summary>行内以"——出处"结尾时拆开（取最后一个"——"）；没有则 (line, "")。</summary>
    public static (string Text, string Source) SplitSource(string line)
    {
        if (string.IsNullOrEmpty(line)) return (line ?? "", "");
        var sep = line.LastIndexOf("——", StringComparison.Ordinal);
        if (sep <= 0) return (line, "");
        return (line[..sep].Trim(), line[(sep + 2)..].Trim());
    }

    /// <summary>
    /// Add/Update 入口的文本校验与规整（剪贴板拾取、拖拽拾取、管理窗口手工编辑三条路径共用），
    /// 保证写入「我的拾句」的每一条都能被 ParseBankFile 原样读回：
    /// ①每行 Trim、删除空行；②出处为空且最后一行含"——"时拆出出处（与 PickText 一致，幂等）；
    /// ③正文只剩出处 / 非最后一行含"——" / 第 2 行起以"数字."开头 → 返回 false 且不改文件。
    /// </summary>
    private static bool PrepareEntry(string? text, string? source, out string normText, out string normSource, out string error)
    {
        error = "";
        normText = "";
        normSource = CleanSource(source);

        // ① 每行 Trim、删除空行（空行会破坏"每行一句"的文件格式，直接去掉是安全的）
        var lines = (text ?? "")
            .Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0)
        {
            error = "句子不能为空";
            return false;
        }

        // ② 出处为空且最后一行自带"——出处" → 拆出来（Add 层重做一次是幂等的）
        if (normSource.Length == 0)
        {
            var last = lines[^1];
            var (lastBody, inlineSource) = SplitSource(last);
            if (last.StartsWith("——", StringComparison.Ordinal))
            {
                // 整行就是"——出处"（SplitSource 对行首"——"按原样返回）：正文为空，解析时整条会消失
                lastBody = "";
                inlineSource = last[2..].Trim();
            }
            lines[^1] = lastBody;
            if (inlineSource.Length > 0) normSource = CleanSource(inlineSource);
            lines = lines.Where(l => l.Length > 0).ToList(); // 末行只有"——出处"时会留下空行
            if (lines.Count == 0)
            {
                error = "内容只有出处，没有句子正文";
                return false;
            }
        }

        // ③a 非最后一行含"——"：写盘后该行会被解析成"正文 + 出处"并提前收尾，句子被截断
        for (int i = 0; i < lines.Count - 1; i++)
        {
            if (lines[i].Contains("——"))
            {
                error = "句子中间的“——”会被当作出处分隔符，请删掉它或改用单个“—”";
                return false;
            }
        }

        // ③b 第 2 行起以"数字."开头：写盘后即使缩进也会被当作新句编号行
        for (int i = 1; i < lines.Count; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\d+[\.、．]"))
            {
                error = "多行内容的续行不能以“数字.”开头（会被当作新句），请删掉行首编号";
                return false;
            }
        }

        normText = string.Join("\n", lines);
        return true;
    }

    // ———————— 词库文件读写 ————————

    /// <summary>解析「我的拾句」文件（复用 QuoteRepository.ParseBankFile）；文件不存在或读取失败时返回空列表。</summary>
    public List<Quote> Load() => QuoteRepository.ParseBankFile(_filePath, Category);

    /// <summary>是否已拾取过这句（Text 精确相同，Ordinal）。</summary>
    public bool Contains(string text) =>
        !string.IsNullOrEmpty(text) &&
        Load().Any(q => string.Equals(q.Text, text, StringComparison.Ordinal));

    /// <summary>追加一句；文本空白、内容不合法（见 PrepareEntry）或已存在同文本时失败（原因写入 error，不改文件）。成功后触发 Changed。</summary>
    public bool Add(string text, string source, out string error)
    {
        if (!PrepareEntry(text, source, out text, out source, out error)) return false;
        var quotes = Load();
        if (quotes.Any(q => string.Equals(q.Text, text, StringComparison.Ordinal)))
        {
            error = DuplicateMessage;
            return false;
        }
        quotes.Add(new Quote { Id = "", Text = text, Source = source, Category = Category });
        return SaveAndNotify(quotes, out error);
    }

    /// <summary>修改一句；文本空白、内容不合法或改成与其它句重复时失败（文件保持原样）。成功后触发 Changed。</summary>
    public bool Update(string oldText, string newText, string newSource, out string error)
    {
        if (!PrepareEntry(newText, newSource, out newText, out newSource, out error)) return false;
        var quotes = Load();
        var index = FindIndex(quotes, oldText);
        if (index < 0)
        {
            error = "没有找到要修改的句子";
            return false;
        }
        for (int i = 0; i < quotes.Count; i++)
        {
            if (i != index && string.Equals(quotes[i].Text, newText, StringComparison.Ordinal))
            {
                error = "已有一句相同的句子，不能改成重复";
                return false;
            }
        }
        quotes[index] = new Quote { Id = quotes[index].Id, Text = newText, Source = newSource, Category = Category };
        return SaveAndNotify(quotes, out error);
    }

    /// <summary>按文本删除一句；找不到时失败。成功后触发 Changed。</summary>
    public bool Remove(string text, out string error)
    {
        var quotes = Load();
        var index = FindIndex(quotes, text);
        if (index < 0)
        {
            error = "没有找到要删除的句子";
            return false;
        }
        quotes.RemoveAt(index);
        return SaveAndNotify(quotes, out error);
    }

    private static int FindIndex(List<Quote> quotes, string? text) =>
        quotes.FindIndex(q => string.Equals(q.Text, text ?? "", StringComparison.Ordinal));

    /// <summary>出处里的换行会破坏"每行一句"的文件格式，替换成空格。</summary>
    private static string CleanSource(string? source) =>
        string.IsNullOrEmpty(source)
            ? ""
            : source.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();

    private bool SaveAndNotify(List<Quote> quotes, out string error)
    {
        if (!WriteBankFile(quotes, out error)) return false;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// 整文件重写（UTF-8 无 BOM，写临时文件再 File.Move 覆盖）：
    /// 首行是 # 标题（解析时被忽略）；条目之间空一行、连续编号；
    /// 多行句第 2 行起缩进 3 个空格（= ParseBankFile 的续行）；出处"——出处"追加在最后一行末尾。
    /// </summary>
    private bool WriteBankFile(List<Quote> quotes, out string error)
    {
        error = "";
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.AppendLine("# 我的拾句（由“拾取”功能自动收集，也可手动编辑：每行一句，—— 后为出处）");
            for (int i = 0; i < quotes.Count; i++)
            {
                sb.AppendLine(); // 条目之间空一行
                var lines = quotes[i].Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                for (int j = 0; j < lines.Length; j++)
                {
                    if (j == 0) sb.Append(i + 1).Append(". ");
                    else sb.Append("   "); // 多行句续行缩进 3 个空格
                    sb.Append(lines[j]);
                    if (j == lines.Length - 1 && !string.IsNullOrEmpty(quotes[i].Source))
                        sb.Append("——").Append(quotes[i].Source); // 出处追加在最后一行末尾
                    sb.AppendLine();
                }
            }

            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = "写入词库失败：" + ex.Message;
            Log.Warn("拾取：写入「我的拾句」失败 :: " + ex);
            return false;
        }
    }

    // ———————— 一键拾取（UI 线程调用） ————————

    /// <summary>
    /// 读剪贴板文本 → NormalizeText → SplitSource（若句子自带"——出处"则用它，
    /// 否则出处 = 前台窗口标题经 SourceFromWindowTitle）→ 去重 → 追加。
    /// 所有失败都以结果返回（含原因），不抛异常到 UI。
    /// </summary>
    public PickResult PickFromClipboard()
    {
        string raw;
        try
        {
            raw = Clipboard.GetText();
        }
        catch (Exception ex)
        {
            Log.Warn("拾取：读取剪贴板失败 :: " + ex.Message);
            return new PickResult(false, "无法读取剪贴板，请稍后再试", null);
        }
        return PickText(raw, GetForegroundWindowTitle());
    }

    /// <summary>
    /// 把一段文字收进「我的拾句」（剪贴板拾取与拖拽拾取共用）：
    /// NormalizeText → 最后一行自带"——出处"则用它，否则出处 = sourceTitle 经 SourceFromWindowTitle → 去重 → 追加。
    /// 出处只看最后一行，保证写盘后出处落在条目末行（与 ParseBankFile 兼容）。
    /// 所有失败都以结果返回（含原因），不抛异常到 UI。
    /// </summary>
    public PickResult PickText(string? raw, string? sourceTitle)
    {
        var text = NormalizeText(raw);
        if (string.IsNullOrEmpty(text))
            return new PickResult(false, "没有可拾取的文字", null);

        var lines = text.Split('\n');
        var (lastLine, inlineSource) = SplitSource(lines[^1]);
        var body = lines.Length == 1 ? lastLine : string.Join("\n", lines[..^1].Append(lastLine));
        var source = inlineSource.Length > 0
            ? inlineSource
            : SourceFromWindowTitle(sourceTitle);

        if (!Add(body, source, out var error))
            return new PickResult(false, error, null);

        return new PickResult(true, "已收进「我的拾句」",
            new Quote { Id = "", Text = body, Source = source, Category = Category });
    }

    // ———————— 前台窗口标题（user32） ————————

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    /// <summary>前台窗口标题；取不到时返回空串。</summary>
    private static string GetForegroundWindowTitle()
    {
        try
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero) return "";
            var sb = new StringBuilder(512);
            return GetWindowText(handle, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }
        catch
        {
            return "";
        }
    }
}
