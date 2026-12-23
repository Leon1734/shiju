using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QuoteWidget.Models;

namespace QuoteWidget.Services;

/// <summary>收藏夹：内存列表 + JSON 文件持久化（默认 %APPDATA%，可注入路径），任何增删改自动落盘。</summary>
public class FavoritesStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly string _filePath;

    /// <summary>默认构造：文件 = SettingsStore.DataDir\favorites.json。</summary>
    public FavoritesStore() : this(Path.Combine(SettingsStore.DataDir, "favorites.json")) { }

    /// <summary>注入文件路径的构造（单元测试用临时目录，避免读写真实用户收藏）。</summary>
    public FavoritesStore(string filePath) => _filePath = filePath;

    public ObservableCollection<FavoriteItem> Items { get; } = new();

    /// <summary>任何增删后触发，用于界面刷新计数等。</summary>
    public event Action? Changed;

    public void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var list = JsonSerializer.Deserialize<List<FavoriteItem>>(File.ReadAllText(_filePath));
            if (list == null) return;
            Items.Clear();
            foreach (var item in list) Items.Add(item);
        }
        catch (Exception ex)
        {
            // 文件损坏：记日志、留备份，然后当作空收藏夹（不删原文件，便于人工找回）
            Log.Warn("收藏夹文件损坏，已按空收藏夹处理：" + _filePath + "（" + ex.Message + "）");
            BackupCorruptFile(_filePath);
            Items.Clear();
        }
    }

    /// <summary>
    /// 把损坏的文件复制为「文件名.损坏备份-yyyyMMdd-HHmmss.扩展名」（同目录，不删原文件）。
    /// 供 FavoritesStore 与 SettingsStore 的损坏处理共用；复制失败静默返回 null。
    /// </summary>
    public static string? BackupCorruptFile(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath) ?? "";
            var backup = Path.Combine(dir,
                $"{Path.GetFileNameWithoutExtension(filePath)}.损坏备份-{DateTime.Now:yyyyMMdd-HHmmss}{Path.GetExtension(filePath)}");
            File.Copy(filePath, backup, overwrite: true);
            return backup;
        }
        catch
        {
            return null;
        }
    }

    public bool Contains(string text) => Items.Any(i => i.Text == text);

    /// <summary>切换收藏状态，返回切换后是否为已收藏。</summary>
    public bool Toggle(Quote quote)
    {
        var existing = Items.FirstOrDefault(i => i.Text == quote.Text);
        if (existing != null)
        {
            Items.Remove(existing);
            Save();
            Changed?.Invoke();
            return false;
        }

        Items.Insert(0, new FavoriteItem
        {
            Text = quote.Text,
            Source = quote.Source,
            Category = quote.Category,
            SavedAt = DateTime.Now
        });
        Save();
        Changed?.Invoke();
        return true;
    }

    public void Remove(FavoriteItem item)
    {
        Items.Remove(item);
        Save();
        Changed?.Invoke();
    }

    /// <summary>更新一条收藏的正文/出处/标签/备注。正文改成与其它收藏重复 → 返回 false 且不做任何修改；正文空白 → false。成功后落盘并触发 Changed。</summary>
    public bool Update(FavoriteItem item, string text, string source, IEnumerable<string> tags, string note)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0) return false; // 正文空白：拒绝

        // 正文与其它收藏重复（不含自身）→ 拒绝，保持原值
        if (Items.Any(i => !ReferenceEquals(i, item) && i.Text == text)) return false;

        item.Text = text;
        item.Source = source ?? "";
        item.Tags = TagList.Parse(string.Join(" ", tags)); // 规范化：拆分、去空白、去重保序
        item.Note = note ?? "";
        Save();
        Changed?.Invoke();
        return true;
    }

    public int Export(string path, bool markdown)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (markdown)
        {
            File.WriteAllLines(path, Items.Select(i =>
                $"- 「{i.Text}」"
                + (string.IsNullOrEmpty(i.Source) ? "" : $" —— {i.Source}")
                + $"（{i.CategoryName} · 收藏于 {i.SavedAtText}）"
                + (i.Tags.Count == 0 ? "" : $" 标签：{i.TagsText}")
                + (string.IsNullOrWhiteSpace(i.Note) ? "" : $" 备注：{i.Note.Trim()}"))); // 有备注才追加
        }
        else
        {
            File.WriteAllLines(path, Items.Select(i =>
                i.Text
                + (string.IsNullOrEmpty(i.Source) ? "" : $"\n—— {i.Source}")
                + $"\n（{i.CategoryName} · 收藏于 {i.SavedAtText}）"
                + (i.Tags.Count == 0 ? "" : $"\n标签：{i.TagsText}")
                + (string.IsNullOrWhiteSpace(i.Note) ? "" : $"\n备注：{i.Note.Trim()}") + "\n")); // 备注另起一行
        }
        return Items.Count;
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 原子写：先写临时文件再 File.Move 覆盖，断电/崩溃不会留下半截 JSON
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Items.ToList(), Options), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>供收藏夹窗口编辑标签后手动落盘。</summary>
    public void SaveNow() => Save();
}
