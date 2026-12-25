using System.ComponentModel;
using System.Runtime.CompilerServices;
using QuoteWidget.Models;
using QuoteWidget.Services;

namespace QuoteWidget.ViewModels;

/// <summary>
/// 挂件的句子状态与浏览历史。
/// 「取新句」与「显示」分离：窗口先淡出，再 SetCurrent，然后淡入。
/// </summary>
public class WidgetViewModel : INotifyPropertyChanged
{
    private readonly List<Quote> _history = new();
    private int _position = -1;
    private Quote? _current;

    private string _text = "正在为你准备第一句话…";
    private string _sourceDisplay = "";
    private bool _isFavorite;
    private string _translation = "";
    private string _holidayBadge = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>需要向用户提示的信息（由挂件窗口以气泡展示）。</summary>
    public event Action<string>? Notice;

    private void RaiseNotice(string message) => Notice?.Invoke(message);

    public string Text { get => _text; private set => Set(ref _text, value); }
    public string SourceDisplay { get => _sourceDisplay; private set => Set(ref _sourceDisplay, value); }
    public bool IsFavorite { get => _isFavorite; private set => Set(ref _isFavorite, value); }

    /// <summary>当前句子的译文（右键"翻译当前句"后显示，换句即清空）。</summary>
    public string Translation { get => _translation; private set => Set(ref _translation, value); }
    public bool HasTranslation => Translation.Length > 0;

    /// <summary>节日角标文字（如 "🏮 春节"），非节日为空。</summary>
    public string HolidayBadge { get => _holidayBadge; private set => Set(ref _holidayBadge, value); }

    public string FavoriteLabel => IsFavorite ? "♥ 已收藏" : "♡ 收藏";
    public bool CanBack => _position > 0;
    public bool CanForward => _position < _history.Count - 1;

    public Quote? CurrentQuote => _current;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void RaiseNavigation()
    {
        Raise(nameof(CanBack));
        Raise(nameof(CanForward));
    }

    /// <summary>把句子设为当前显示（含收藏状态刷新），并记住它是"本次运行最后一句"。</summary>
    public void SetCurrent(Quote quote)
    {
        _current = quote;
        Text = quote.Text;
        SourceDisplay = string.IsNullOrEmpty(quote.Source) ? "" : "—— " + quote.Source;
        AppServices.Settings.LastQuoteText = quote.Text;
        RefreshFavorite();
    }

    public void RefreshFavorite()
    {
        IsFavorite = _current != null && AppServices.Favorites.Contains(_current.Text);
        Raise(nameof(FavoriteLabel));
    }

    /// <summary>打字机逐字显示时由窗口逐步写入预览文本。</summary>
    public void SetPreviewText(string text) => Text = text;

    /// <summary>显示译文；传 null 清除。</summary>
    public void SetTranslation(string? text)
    {
        Translation = text ?? "";
        Raise(nameof(HasTranslation));
    }

    /// <summary>刷新节日角标（设置或日期变化时调用）。</summary>
    public void RefreshHolidayBadge()
    {
        HolidayBadge = AppServices.Settings.HolidayEgg
            ? HolidayService.GetToday() ?? ""
            : "";
    }

    /// <summary>
    /// 取一句新话（开启一言则先取后台预取的在线句，失败回退内置词库），
    /// 写入浏览历史并返回；显示仍由窗口控制动画时序。
    /// 一言用后台预取：换句时等在途请求最多 500ms（热连接约 95ms 就到）；
    /// 没有在途任务（启动首句）不等网络，让请求在后台完成握手、留给下次。
    /// 会话内最近 50 句去重，开局避开上次最后一句。
    /// 节日彩蛋开启且当天是节日时，优先出节日祝福包的句子。
    /// </summary>
    public async Task<Quote?> FetchNewAsync()
    {
        // 收藏模式：只从收藏夹出句（空收藏时自动回退并提示）
        if (AppServices.Settings.FavoriteOnlyMode)
        {
            var favorites = AppServices.Favorites.Items
                .Select(f => new Quote { Id = "fav", Text = f.Text, Source = f.Source, Category = f.Category })
                .ToList();
            if (favorites.Count == 0)
            {
                RaiseNotice("收藏夹为空，已暂时回退到全部词库");
            }
            else
            {
                var pool = favorites.Where(q => q.Text != _current?.Text && !RecentlySeen(q.Text)).ToList();
                if (pool.Count == 0) pool = favorites.Where(q => q.Text != _current?.Text).ToList();
                if (pool.Count == 0) pool = favorites;
                var picked = pool[Random.Shared.Next(pool.Count)];
                Remember(picked.Text);
                _history.Add(picked);
                _position = _history.Count - 1;
                RaiseNavigation();
                return picked;
            }
        }

        Quote? online = null;
        if (AppServices.Settings.UseHitokoto)
        {
            online = await TakePrefetchedAsync();
        }
        else
        {
            DiscardPrefetch(); // 关掉一言：忽略并清掉在途预取
        }

        Quote? quote = online;
        if (quote != null && RecentlySeen(quote.Text))
            quote = null; // 一言服务端可能连续吐重复句：弃用，回退本地

        if (quote == null)
        {
            quote = AppServices.Quotes.Next(AppServices.Settings.RandomMode);
            if (RecentlySeen(quote.Text))
                quote = AppServices.Quotes.Next(AppServices.Settings.RandomMode);
        }

        if (quote.Text == _current?.Text)
            quote = AppServices.Quotes.Next(AppServices.Settings.RandomMode);

        // 节日彩蛋：当天开场第一句优先出节日祝福包的应景句
        if (_current == null && AppServices.Settings.HolidayEgg && HolidayService.GetToday() != null)
        {
            var holidayQuote = AppServices.Quotes.HolidayQuotes()
                .FirstOrDefault(q => q.Text != _current?.Text && !RecentlySeen(q.Text));
            if (holidayQuote != null) quote = holidayQuote;
        }

        // 新会话第一句别和上次关闭前的撞车
        if (_current == null && quote.Text == AppServices.Settings.LastQuoteText)
        {
            var another = AppServices.Quotes.Next(AppServices.Settings.RandomMode);
            if (another.Text != quote.Text) quote = another;
        }

        Remember(quote.Text);
        _history.Add(quote);
        if (_history.Count > 200)
        {
            _history.RemoveAt(0);
            _position--;
        }
        _position = _history.Count - 1;
        RaiseNavigation();

        // 本句已选定：立刻在后台预取下一句在线句（超时的在途任务不算已消费，不重复发起）
        if (AppServices.Settings.UseHitokoto && _prefetch == null)
            StartPrefetch();

        return quote;
    }

    // —— 一言后台预取 ——
    // 实测冷启动首个请求要 0.7~2s（TLS 握手），连接闲置约 1 分钟后复用又要重握手：
    // 每次选定句子后就提前发起下一次请求，换句时多半已有热请求可等。

    /// <summary>在途的预取请求；null = 没有在途任务。</summary>
    private Task<Quote?>? _prefetch;

    /// <summary>发起在线请求的委托（默认取一言服务，测试可经 internal 构造函数注入替身）。</summary>
    private Func<Task<Quote?>> _fetchOnline = AppServices.Hitokoto.FetchAsync;

    public WidgetViewModel() { }

    /// <summary>测试注入用：替换在线取句委托。</summary>
    internal WidgetViewModel(Func<Task<Quote?>> fetchOnline) => _fetchOnline = fetchOnline;

    /// <summary>
    /// 取用预取的在线句：有在途任务就最多等 500ms，超时不丢弃（留给下次接着等）；
    /// 没有在途任务（启动首句）则只发起预取、本次不等网络，让握手在后台完成。
    /// 任务完成即视为已消费（成功 / 返回 null / 失败都置空，选定句子后会再预取下一次），
    /// 失败或取消按"没有在线句"处理，异常不外泄。
    /// </summary>
    private async Task<Quote?> TakePrefetchedAsync()
    {
        if (_prefetch == null)
        {
            StartPrefetch();
            return null;
        }

        var pending = _prefetch;
        if (!pending.IsCompleted)
        {
            var finished = await Task.WhenAny(pending, Task.Delay(500));
            if (finished != pending) return null; // 超时：在途任务保留，下次继续等
        }

        _prefetch = null; // 已消费
        return pending.Status == TaskStatus.RanToCompletion ? pending.Result : null;
    }

    /// <summary>在后台发起下一次在线请求，存进 _prefetch；委托同步抛异常时按"没有在途任务"处理。</summary>
    private void StartPrefetch()
    {
        try
        {
            var task = _fetchOnline();
            ObserveErrors(task);
            _prefetch = task;
        }
        catch
        {
            _prefetch = null;
        }
    }

    /// <summary>丢弃在途预取（设置里关掉一言时），异常同样只观察不外泄。</summary>
    private void DiscardPrefetch()
    {
        var task = _prefetch;
        _prefetch = null;
        if (task != null) ObserveErrors(task);
    }

    /// <summary>只观察任务异常，避免后台预取的失败变成未观察异常。</summary>
    private static void ObserveErrors(Task task)
    {
        task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private readonly List<string> _recentTexts = new();

    private bool RecentlySeen(string text) => _recentTexts.Contains(text);

    private void Remember(string text)
    {
        _recentTexts.Remove(text);
        _recentTexts.Add(text);
        if (_recentTexts.Count > 50) _recentTexts.RemoveAt(0);
    }

    /// <summary>
    /// 取今日一句（确定性：同一天重启多次都是同一句）。
    /// 若当前显示的已经是今日一句则返回 null，由窗口保持原样。
    /// </summary>
    public Quote? FetchDaily()
    {
        var quote = AppServices.Quotes.DailyQuote(DateTime.Now.Date, AppServices.Settings.HolidayEgg);
        if (quote == null || quote.Text == _current?.Text) return null;
        Remember(quote.Text);
        _history.Add(quote);
        _position = _history.Count - 1;
        RaiseNavigation();
        return quote;
    }

    /// <summary>后退到上一条历史并返回它（显示由窗口控制）。</summary>
    public Quote? MoveBack()
    {
        if (!CanBack) return null;
        _position--;
        RaiseNavigation();
        return _history[_position];
    }

    /// <summary>前进到下一条历史并返回它（显示由窗口控制）。</summary>
    public Quote? MoveForward()
    {
        if (!CanForward) return null;
        _position++;
        RaiseNavigation();
        return _history[_position];
    }
}
