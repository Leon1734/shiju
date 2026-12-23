using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QuoteWidget.Models;
using QuoteWidget.Services;

namespace QuoteWidget.Views;

/// <summary>
/// 「我的拾句」管理窗口：查看/搜索/增删改通过拾取功能收集的句子。
/// 窗口自包含：不调用 App.Current 的任何方法，也不 new 其它窗口；
/// 要把某句显示到挂件上时只通过 QuoteRequested 事件通知外部。
/// </summary>
public partial class MyQuotesWindow : Window
{
    /// <summary>用户想把这句显示到挂件上（双击列表行或点「显示到挂件」）。</summary>
    public event Action<Quote>? QuoteRequested;

    /// <summary>编辑面板当前正在改哪一句的原文；null = 新增模式。</summary>
    private string? _editingText;

    /// <summary>「我的拾句」内存缓存：只在窗口 Loaded 与 PickService.Changed 时重读磁盘，搜索过滤走内存。</summary>
    private List<Quote> _allQuotes = new();

    public MyQuotesWindow()
    {
        InitializeComponent();
        PickService.Instance.Changed += OnPickServiceChanged; // 外部拾取/增删改后重新读盘
        Loaded += (_, _) => ReloadFromDisk();
        RefreshList(); // Loaded 前先按空缓存渲染一次界面
    }

    private string SearchKey => (SearchBox.Text ?? "").Trim();

    /// <summary>按搜索关键词过滤后的可见列表（关键词命中句子或出处）。</summary>
    private List<Quote> Filtered(List<Quote> all)
    {
        var key = SearchKey;
        if (key.Length == 0) return all;
        return all.Where(q => q.Text.Contains(key, StringComparison.OrdinalIgnoreCase)
                           || q.Source.Contains(key, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>重新读盘并刷新（仅 Loaded / PickService.Changed 时调用，搜索逐键不读盘）。</summary>
    private void ReloadFromDisk()
    {
        _allQuotes = PickService.Instance.Load();
        RefreshList();
    }

    private void OnPickServiceChanged() => ReloadFromDisk();

    private void RefreshList()
    {
        var all = _allQuotes;
        var items = Filtered(all);
        List.ItemsSource = items;
        CountText.Text = SearchKey.Length == 0
            ? $"共 {all.Count} 句"
            : $"匹配 {items.Count} 句 / 共 {all.Count} 句";

        bool empty = all.Count == 0;
        bool noMatch = !empty && items.Count == 0;
        EmptyText.Visibility = empty || noMatch ? Visibility.Visible : Visibility.Collapsed;
        if (empty) EmptyText.Text = "还没有拾句。在任意应用里复制一句话，按拾取快捷键，第一句就会出现在这里。";
        else if (noMatch) EmptyText.Text = "没有匹配的句子。";
        List.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ———————— 搜索 ————————

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshList(); // 纯内存过滤

    // ———————— 增删改 ————————

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        _editingText = null;
        EditTextBox.Text = "";
        EditSourceBox.Text = "";
        EditPanel.Visibility = Visibility.Visible;
        StatusText.Text = "新增：填写句子和出处，点「保存」。";
        EditTextBox.Focus();
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Quote quote)
        {
            StatusText.Text = "请先在列表里选中一句。";
            return;
        }
        _editingText = quote.Text;
        EditTextBox.Text = quote.Text;
        EditSourceBox.Text = quote.Source;
        EditPanel.Visibility = Visibility.Visible;
        StatusText.Text = "编辑选中的句子，改完点「保存」。";
        EditTextBox.Focus();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var text = EditTextBox.Text.Trim();
        if (text.Length == 0)
        {
            StatusText.Text = "句子不能为空"; // 面板保持打开
            return;
        }
        var source = EditSourceBox.Text.Trim();
        string error;
        bool ok;
        if (_editingText == null)
            ok = PickService.Instance.Add(text, source, out error);
        else
            ok = PickService.Instance.Update(_editingText, text, source, out error);
        if (!ok)
        {
            StatusText.Text = error; // 失败（如重复）显示原因，面板保持打开
            return;
        }
        bool adding = _editingText == null;
        _editingText = null;
        EditPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = adding ? "已新增一句。" : "已保存修改。";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _editingText = null;
        EditPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = "";
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Quote quote)
        {
            StatusText.Text = "请先在列表里选中一句。";
            return;
        }
        var result = MessageBox.Show(this, "确定删除这句拾句？此操作不可恢复。", "拾句",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        StatusText.Text = PickService.Instance.Remove(quote.Text, out var error) ? "已删除。" : error;
    }

    // ———————— 显示 / 收藏 ————————

    private void OnShowClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Quote quote)
        {
            StatusText.Text = "请先在列表里选中一句。";
            return;
        }
        QuoteRequested?.Invoke(quote);
        StatusText.Text = "已请求显示到挂件。";
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Quote quote)
        {
            StatusText.Text = "请先在列表里选中一句。";
            return;
        }
        bool added = AppServices.Favorites.Toggle(quote);
        StatusText.Text = added ? "已加入收藏夹。" : "已取消收藏。";
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader) return; // 双击列头不算选行（与 HistoryWindow 一致）
        if (List.SelectedItem is Quote quote)
            QuoteRequested?.Invoke(quote);
    }

    // ———————— 打开文件位置 ————————

    private void OnOpenFileLocationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = PickService.Instance.FilePath;
            if (File.Exists(path))
            {
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            else
            {
                // 还没拾过第一句时只打开词库文件夹
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    Process.Start("explorer.exe", dir);
                }
            }
        }
        catch
        {
            // 打不开就静默
        }
    }

    // ———————— 列表布局 ————————

    /// <summary>让「句子」列随窗口宽度伸展（GridView 不支持 * 列宽，手动调整）。</summary>
    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (List.View is GridView grid && grid.Columns.Count > 0)
            grid.Columns[0].Width = Math.Max(220, List.ActualWidth - 240);
    }

    protected override void OnClosed(EventArgs e)
    {
        PickService.Instance.Changed -= RefreshList;
        base.OnClosed(e);
    }
}
