using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QuoteWidget.Models;
using QuoteWidget.Services;

namespace QuoteWidget.Views;

/// <summary>
/// 遇见历史窗口："最近遇见"（挂件展示过的句子，可按关键词与时间范围找回）
/// + "找一句"（全库搜索）。
/// 自包含窗口：不调用 App.Current 的任何方法、不 new 其它窗口；
/// 要把某句显示到挂件时通过 QuoteRequested 事件通知宿主（由主开发订阅）。
/// </summary>
public partial class HistoryWindow : Window
{
    /// <summary>用户想把某句显示到挂件上（双击行或点"显示到挂件"）。由主开发订阅并接到挂件。</summary>
    public event Action<Quote>? QuoteRequested;

    /// <summary>时间范围选项。WPF 下拉框 ItemsSource 一律用 record（绑元组会显示空白，踩坑 1）。</summary>
    private sealed record RangeOption(string Name, int Days); // Days：-1=全部 0=今天 1=昨天 7=近7天

    /// <summary>列表行封装，属性供绑定：Time、Text、Source、Entry。</summary>
    private sealed class Row
    {
        public string Time { get; init; } = "";
        public string Text { get; init; } = "";
        public string Source { get; init; } = "";
        public EncounterEntry Entry { get; init; } = new();

        public static Row From(EncounterEntry e) => new()
        {
            Time = FormatTime(e.At),
            Text = e.Text,
            Source = e.Source,
            Entry = e
        };

        private static string FormatTime(DateTime at)
        {
            var today = DateTime.Today;
            if (at.Date == today) return $"今天 {at:HH:mm}";
            if (at.Date == today.AddDays(-1)) return $"昨天 {at:HH:mm}";
            if (at.Year != today.Year) return $"{at:yyyy-MM-dd HH:mm}"; // 跨年记录带年份，避免歧义
            return $"{at.Month}月{at.Day}日 {at:HH:mm}";
        }
    }

    public HistoryWindow()
    {
        InitializeComponent();

        // 时间范围下拉：record + nameof，属性名必须对上（踩坑 1）
        RangeCombo.DisplayMemberPath = nameof(RangeOption.Name);
        RangeCombo.ItemsSource = new[]
        {
            new RangeOption("全部", -1),
            new RangeOption("今天", 0),
            new RangeOption("昨天", 1),
            new RangeOption("近 7 天", 7),
        };
        RangeCombo.SelectedIndex = 0;

        // GridViewColumn 不支持 * 号：窗口尺寸变化时把"句子"列撑满剩余宽度（含竖向滚动条余量）
        List.SizeChanged += (_, _) =>
            TextColumn.Width = Math.Max(220, List.ActualWidth - 110 - 180 - 26);
        FindList.SizeChanged += (_, _) =>
            FindTextColumn.Width = Math.Max(200, FindList.ActualWidth - 150 - 90 - 26);

        // 遇见记录可能由其它线程改动：切回 UI 线程再刷新
        EncounterLog.Instance.Changed += OnEncounterChanged;
        RefreshList();
    }

    // ———— 标签页 1：最近遇见 ————

    private void OnEncounterChanged()
    {
        if (Dispatcher.CheckAccess()) RefreshList();
        else Dispatcher.Invoke(RefreshList);
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RefreshList();

    private void OnRangeChanged(object sender, SelectionChangedEventArgs e) => RefreshList();

    /// <summary>按关键词与时间范围过滤后刷新列表、计数与空提示。</summary>
    private void RefreshList()
    {
        // 功能开关提示：按设置显隐
        DisabledHint.Visibility = AppServices.Settings.EncounterLogEnabled
            ? Visibility.Collapsed : Visibility.Visible;

        int total = EncounterLog.Instance.Count;
        var keyword = SearchBox.Text.Trim();
        int days = (RangeCombo.SelectedItem as RangeOption)?.Days ?? -1;
        var today = DateTime.Today;
        var cutoff = DateTime.Now.AddDays(-7);

        IEnumerable<EncounterEntry> query = EncounterLog.Instance.Recent(total);
        if (keyword.Length > 0)
            query = query.Where(e => e.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                  || e.Source.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        switch (days)
        {
            case 0: query = query.Where(e => e.At.Date == today); break;
            case 1: query = query.Where(e => e.At.Date == today.AddDays(-1)); break;
            case 7: query = query.Where(e => e.At >= cutoff); break;
        }
        var rows = query.Select(Row.From).ToList();

        List.ItemsSource = rows;
        CountText.Text = days < 0 && keyword.Length == 0
            ? $"共 {total} 条"
            : $"符合 {rows.Count} 条 / 共 {total} 条";

        EmptyText.Text = total == 0 ? "还没有记录" : "没有符合筛选条件的记录";
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Quote ToQuote(EncounterEntry e) => new()
    {
        Text = e.Text,
        Source = e.Source,
        Category = e.Category
    };

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader) return; // 双击列头不算选行
        ShowSelected();
    }

    private void OnShowToWidget(object sender, RoutedEventArgs e) => ShowSelected();

    private void ShowSelected()
    {
        if (List.SelectedItem is not Row row) return; // 没选中行：不做事
        QuoteRequested?.Invoke(ToQuote(row.Entry));
        StatusText.Text = "已发送到挂件";
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Row row) return;
        bool added = AppServices.Favorites.Toggle(ToQuote(row.Entry));
        StatusText.Text = added ? "已加入收藏" : "已取消收藏";
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Row row) return;
        try
        {
            Clipboard.SetText(ToQuote(row.Entry).Display); // "文本\n—— 出处"
            StatusText.Text = "已复制到剪贴板";
        }
        catch
        {
            StatusText.Text = "复制失败，请重试";
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not Row row) return;
        StatusText.Text = EncounterLog.Instance.Remove(row.Entry)
            ? "已删除该条记录"
            : "该条记录已不存在";
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(this, "确定清空全部遇见历史？此操作不可恢复。", "拾句",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        int removed = EncounterLog.Instance.Clear();
        StatusText.Text = removed > 0 ? $"已清空 {removed} 条记录" : "没有记录可清空";
    }

    // ———— 标签页 2：找一句 ————

    private void OnFindClick(object sender, RoutedEventArgs e)
    {
        var keyword = FindBox.Text.Trim();
        if (keyword.Length == 0)
        {
            FindList.ItemsSource = null;
            FindHint.Text = "输入关键词后回车搜索整个词库";
            return;
        }
        var results = AppServices.Quotes.SearchAll(keyword);
        FindList.ItemsSource = results;
        FindHint.Text = results.Count == 0
            ? $"没有找到包含「{keyword}」的句子"
            : $"找到 {results.Count} 句";
    }

    private void OnFindShowToWidget(object sender, RoutedEventArgs e)
    {
        if (FindList.SelectedItem is not Quote quote) return; // 没选中行：不做事
        QuoteRequested?.Invoke(quote);
        StatusText.Text = "已发送到挂件";
    }

    protected override void OnClosed(EventArgs e)
    {
        EncounterLog.Instance.Changed -= OnEncounterChanged;
        base.OnClosed(e);
    }
}
