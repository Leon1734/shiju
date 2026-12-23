using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QuoteWidget.Models;

namespace QuoteWidget.Services;

/// <summary>
/// 遇见历史：自动记录挂件展示过的每一句，持久化到 encounters.json。
/// 内存列表按"新→旧"维护；增删只标脏，由一次性计时器在 2 秒后防抖落盘
/// （临时文件 + File.Move 原子替换）。纯逻辑服务，不含任何 UI 类型，可在非 STA 线程测试。
/// </summary>
public sealed class EncounterLog : IDisposable
{
    /// <summary>防抖落盘延迟（毫秒）：连续操作只落最后一次。</summary>
    private const int DebounceMs = 2000;

    // 与 FavoritesStore 相同的序列化选项：缩进 JSON，中文不转义
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>全局单例：文件 = SettingsStore.DataDir\encounters.json，上限实时读取 AppServices.Settings.EncounterLogMax（100~5000）。</summary>
    public static EncounterLog Instance { get; } = new(
        Path.Combine(SettingsStore.DataDir, "encounters.json"));

    private readonly object _lock = new();     // 保护内存列表、懒加载标记与计时器
    private readonly object _saveLock = new(); // 串行化落盘：保证新旧快照不乱序写文件

    private readonly string _filePath;
    private readonly int _fixedMax;            // >0 = 测试注入的固定上限；<=0 = 跟随设置实时读取

    private List<EncounterEntry> _entries = new();
    private bool _loaded;                      // 是否已尝试读取过文件（懒加载）
    private bool _dirty;                       // 有未落盘的改动
    private Timer? _timer;                     // 一次性防抖计时器

    /// <summary>供测试注入路径与固定上限。maxEntries &gt; 0 = 固定上限；&lt;= 0 = 跟随设置（AppServices.Settings.EncounterLogMax）实时读取。</summary>
    public EncounterLog(string filePath, int maxEntries = 0)
    {
        _filePath = filePath;
        _fixedMax = maxEntries;
    }

    /// <summary>任何增删/清空后触发（UI 线程或计时器线程，订阅方自行切回 UI 线程）。</summary>
    public event Action? Changed;

    public int Count
    {
        get { lock (_lock) { EnsureLoaded(); return _entries.Count; } }
    }

    /// <summary>
    /// 记录一次遇见。text 为空白则忽略；若最新一条与本次 text 相同，
    /// 只把它的 At 更新为 at，不新增（避免来回翻页刷屏）。
    /// </summary>
    public void Record(string text, string source, string category, DateTime? at = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var time = at ?? DateTime.Now;

        lock (_lock)
        {
            EnsureLoaded();
            if (_entries.Count > 0 && _entries[0].Text == text)
            {
                _entries[0].At = time; // 相邻重复：只刷新时间，不新增
            }
            else
            {
                _entries.Insert(0, new EncounterEntry
                {
                    Text = text,
                    Source = source,
                    Category = category,
                    At = time
                });
                TrimToMaxLocked(); // 环形上限：超出就丢最旧的
            }
            MarkDirtyLocked();
        }
        Changed?.Invoke(); // 锁外触发
    }

    /// <summary>最近的记录，新→旧，最多 count 条。返回副本，避免外部改动影响内部状态。</summary>
    public List<EncounterEntry> Recent(int count)
    {
        lock (_lock)
        {
            EnsureLoaded();
            int take = Math.Min(Math.Max(count, 0), _entries.Count);
            return _entries.Take(take).Select(Copy).ToList();
        }
    }

    /// <summary>Text 或 Source 含关键词（忽略大小写）的记录，新→旧；关键词空白 → 空列表。</summary>
    public List<EncounterEntry> Search(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return new List<EncounterEntry>();
        var key = keyword.Trim();

        lock (_lock)
        {
            EnsureLoaded();
            return _entries
                .Where(e => e.Text.Contains(key, StringComparison.OrdinalIgnoreCase)
                         || e.Source.Contains(key, StringComparison.OrdinalIgnoreCase))
                .Select(Copy)
                .ToList();
        }
    }

    /// <summary>删除指定记录（按 Text 与 At 都相同的第一个匹配）。成功返回 true。</summary>
    public bool Remove(EncounterEntry entry)
    {
        if (entry == null) return false;

        lock (_lock)
        {
            EnsureLoaded();
            int index = _entries.FindIndex(e => e.Text == entry.Text && e.At == entry.At);
            if (index < 0) return false;
            _entries.RemoveAt(index);
            MarkDirtyLocked();
        }
        Changed?.Invoke(); // 锁外触发
        return true;
    }

    /// <summary>清空全部记录，返回清掉的条数。</summary>
    public int Clear()
    {
        int removed;
        lock (_lock)
        {
            EnsureLoaded();
            removed = _entries.Count;
            if (removed == 0) return 0;
            _entries.Clear();
            MarkDirtyLocked();
        }
        Changed?.Invoke(); // 锁外触发
        return removed;
    }

    /// <summary>立即落盘（程序退出时由主开发调用），并取消挂起的防抖计时器。</summary>
    public void Flush()
    {
        lock (_saveLock)
        {
            List<EncounterEntry>? snapshot = null;
            lock (_lock)
            {
                _timer?.Change(Timeout.Infinite, Timeout.Infinite); // 取消挂起的防抖落盘
                if (_dirty)
                {
                    _dirty = false;
                    snapshot = _entries.ToList();
                }
            }
            // 从未加载也从未改动时不写文件，避免凭空创建 encounters.json
            if (snapshot != null && !WriteFile(snapshot))
                lock (_lock) { _dirty = true; } // 写失败：标脏，等下次防抖重试
        }
    }

    public void Dispose()
    {
        Flush();
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    // ———— 内部实现 ————

    /// <summary>懒加载：首次访问数据时才读文件。文件不存在/损坏 → 当作空（损坏不抛异常，记一条 Warn）。</summary>
    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(_filePath)) return;
            var list = JsonSerializer.Deserialize<List<EncounterEntry>>(File.ReadAllText(_filePath), Options);
            if (list != null) _entries = list;
        }
        catch (Exception ex)
        {
            Log.Warn($"遇见历史文件损坏，已按空记录处理：{_filePath}（{ex.Message}）");
            _entries = new List<EncounterEntry>();
        }
    }

    /// <summary>环形上限：单例模式每次 Record 实时读设置；注入了固定上限则用固定值。须在 _lock 内调用。</summary>
    private void TrimToMaxLocked()
    {
        int max = _fixedMax > 0 ? _fixedMax : AppServices.Settings.EncounterLogMax;
        while (max > 0 && _entries.Count > max)
            _entries.RemoveAt(_entries.Count - 1); // 丢最旧的（列表尾部）
    }

    /// <summary>标脏并重启防抖计时器（连续操作只落最后一次）。须在 _lock 内调用。</summary>
    private void MarkDirtyLocked()
    {
        _dirty = true;
        if (_timer == null)
            _timer = new Timer(OnDebounceTick, null, DebounceMs, Timeout.Infinite);
        else
            _timer.Change(DebounceMs, Timeout.Infinite); // 重置计时：连续操作只落最后一次
    }

    private void OnDebounceTick(object? state) => SaveNow();

    /// <summary>立即把脏数据落盘（防抖计时器与 Flush 共用），串行化以避免新旧快照乱序写入。</summary>
    private void SaveNow()
    {
        lock (_saveLock)
        {
            List<EncounterEntry>? snapshot = null;
            lock (_lock)
            {
                if (_dirty)
                {
                    _dirty = false;
                    snapshot = _entries.ToList();
                }
            }
            if (snapshot != null && !WriteFile(snapshot))
                lock (_lock) { _dirty = true; } // 写失败：标脏，等下次防抖重试
        }
    }

    /// <summary>原子落盘：先写临时文件再 File.Move 覆盖，UTF-8 无 BOM、缩进 JSON。</summary>
    private bool WriteFile(List<EncounterEntry> entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(entries, Options),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"遇见历史落盘失败：{ex.Message}");
            return false;
        }
    }

    private static EncounterEntry Copy(EncounterEntry e) => new()
    {
        Text = e.Text,
        Source = e.Source,
        Category = e.Category,
        At = e.At
    };
}
