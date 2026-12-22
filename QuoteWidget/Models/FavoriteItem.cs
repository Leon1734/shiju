using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace QuoteWidget.Models;

/// <summary>一条收藏：正文 + 出处 + 分类 + 收藏时间 + 标签 + 备注，属性变化实时通知界面（INPC）。</summary>
public class FavoriteItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _text = "";
    private string _source = "";
    private string _category = "";
    private DateTime _savedAt = DateTime.Now;
    private List<string> _tags = new();
    private string _note = "";

    public string Text
    {
        get => _text;
        set { _text = value ?? ""; Raise(nameof(Text)); }
    }

    public string Source
    {
        get => _source;
        set { _source = value ?? ""; Raise(nameof(Source)); }
    }

    public string Category
    {
        get => _category;
        set { _category = value ?? ""; Raise(nameof(Category), nameof(CategoryName)); }
    }

    public DateTime SavedAt
    {
        get => _savedAt;
        set { _savedAt = value; Raise(nameof(SavedAt), nameof(SavedAtText)); }
    }

    public List<string> Tags
    {
        get => _tags;
        set
        {
            _tags = value ?? new List<string>();
            Raise(nameof(Tags), nameof(TagsText), nameof(TagsDisplay));
        }
    }

    /// <summary>备注。旧版 favorites.json 没有此字段，反序列化后保持空字符串。</summary>
    public string Note
    {
        get => _note;
        set { _note = value ?? ""; Raise(nameof(Note), nameof(NoteDisplay)); }
    }

    public string CategoryName => Categories.NameOf(Category);
    public string SavedAtText => SavedAt.ToString("yyyy-MM-dd HH:mm");
    public string TagsText => TagList.Format(Tags);
    public string TagsDisplay => Tags.Count == 0 ? "" : "🏷 " + TagsText;

    /// <summary>备注显示文本：无备注时为空（列表模板据此隐藏备注行）。</summary>
    public string NoteDisplay => string.IsNullOrWhiteSpace(Note) ? "" : "📝 " + Note;

    /// <summary>批量触发属性变化通知：字段变化时连同依赖它的计算属性一起通知。</summary>
    private void Raise(params string[] names)
    {
        if (PropertyChanged == null) return;
        foreach (var name in names)
            PropertyChanged.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>收藏夹窗口与编辑对话框共用的标签解析 / 格式化工具。</summary>
public static class TagList
{
    /// <summary>允许的分隔符：空格（含制表/换行）、中英文逗号、中英文分号、斜杠。</summary>
    private static readonly char[] Separators = { ' ', '\t', '\r', '\n', ',', '，', ';', '；', '/' };

    /// <summary>把用户输入拆成标签：按空格、中英文逗号、中英文分号、斜杠 / 分隔，去空白、去空项、去重（忽略大小写）、保序。</summary>
    public static List<string> Parse(string? text)
    {
        var tags = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return tags;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var tag = part.Trim();
            if (tag.Length > 0 && seen.Add(tag)) tags.Add(tag); // 去重保序：重复（忽略大小写）的标签只保留第一个
        }
        return tags;
    }

    /// <summary>标签 → 显示文本，用 " / " 连接（与原 TagsText 一致）。</summary>
    public static string Format(IEnumerable<string> tags) => string.Join(" / ", tags);
}
