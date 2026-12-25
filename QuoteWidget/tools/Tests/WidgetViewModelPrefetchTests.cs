using QuoteWidget.Models;
using QuoteWidget.Services;
using QuoteWidget.ViewModels;
using Xunit;

namespace QuoteWidget.Tests;

/// <summary>
/// 一言后台预取测试：用可控制的 TaskCompletionSource 模拟在线请求，逐个补完结果，
/// 验证"选定句子后恰好预取一次、消费后置空、超时保留在途、异常按无在线句处理"。
/// 不触碰真实网络：测试环境下 AppServices.Quotes 未加载词库，本地回退固定出占位句。
/// 目前是唯一读写全局单例 AppServices.Settings 的测试类，涉及到的属性在 Dispose 里还原，
/// 这样以后别的测试类读到的仍是默认值。
/// </summary>
public class WidgetViewModelPrefetchTests : IDisposable
{
    private readonly List<TaskCompletionSource<Quote?>> _pending = new();
    private int _fetchCount;
    private readonly bool _useHitokoto;
    private readonly bool _favoriteOnlyMode;
    private readonly bool _holidayEgg;
    private readonly string _lastQuoteText;

    public WidgetViewModelPrefetchTests()
    {
        // AppServices.Settings 是全局单例：把本组测试涉及的设置固定下来，不依赖真实配置
        var settings = AppServices.Settings;
        _useHitokoto = settings.UseHitokoto;
        _favoriteOnlyMode = settings.FavoriteOnlyMode;
        _holidayEgg = settings.HolidayEgg;
        _lastQuoteText = settings.LastQuoteText;
        settings.UseHitokoto = true;
        settings.FavoriteOnlyMode = false;
        settings.HolidayEgg = false;
        settings.LastQuoteText = "";
    }

    public void Dispose()
    {
        var settings = AppServices.Settings;
        settings.UseHitokoto = _useHitokoto;
        settings.FavoriteOnlyMode = _favoriteOnlyMode;
        settings.HolidayEgg = _holidayEgg;
        settings.LastQuoteText = _lastQuoteText;
    }

    /// <summary>创建注入了替身取句委托的 ViewModel：每次调用登记一个新的未完成任务。</summary>
    private WidgetViewModel CreateVm() => new(() =>
    {
        Interlocked.Increment(ref _fetchCount);
        var tcs = new TaskCompletionSource<Quote?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(tcs);
        return tcs.Task;
    });

    /// <summary>让第 n 次请求（n 从 1 起）成功返回 q（q 可为 null，模拟一言服务失败）。</summary>
    private void Complete(int n, Quote? q) => _pending[n - 1].SetResult(q);

    /// <summary>让第 n 次请求以异常收场。</summary>
    private void Fail(int n, Exception error) => _pending[n - 1].SetException(error);

    private static Quote Online(int n) => new()
    {
        Id = "hitokoto-" + n,
        Text = "在线句" + n,
        Source = "测试「一言」",
        Category = "hitokoto"
    };

    private int FetchCount => Volatile.Read(ref _fetchCount);

    [Fact]
    public async Task 首次调用_不等网络立即回退本地并留下在途预取()
    {
        var vm = CreateVm();

        var first = await vm.FetchNewAsync();

        Assert.Equal(1, FetchCount);               // 预取已在后台发起
        Assert.False(_pending[0].Task.IsCompleted); // 在途任务没有被等待
        Assert.NotNull(first);
        Assert.NotEqual(Online(1).Text, first.Text);  // 本次直接回退了本地句
        Assert.NotEqual("hitokoto", first.Category);

        // 在途预取留给下次：这次请求是在首句返回之后才补完的，第二句却正好是它——
        // 说明首句没有等网络（若退化成"等满 500ms 再回退"，这里拿到的会是另一次请求的结果）
        Complete(1, Online(1));
        var second = await vm.FetchNewAsync();
        Assert.NotNull(second);
        Assert.Equal(Online(1).Text, second.Text);
    }

    [Fact]
    public async Task 委托同步抛异常时回退本地_且一次取句只调用委托一次()
    {
        var calls = 0;
        var vm = new WidgetViewModel(() =>
        {
            calls++;
            throw new InvalidOperationException("在线取句同步失败");
        });

        var first = await vm.FetchNewAsync();
        Assert.Equal(1, calls); // 没有在途任务 → 回退；末尾补发一次预取，失败后不再重试
        Assert.NotNull(first);
        Assert.NotEqual("hitokoto", first.Category);

        var second = await vm.FetchNewAsync();
        Assert.Equal(2, calls); // 下一次取句重新尝试，仍然只调用一次
        Assert.NotNull(second);
        Assert.NotEqual("hitokoto", second.Category);
    }

    [Fact]
    public async Task 第二次调用拿到预取的在线句_且每次选定后恰好预取一次()
    {
        var vm = CreateVm();
        await vm.FetchNewAsync(); // 首句本地，顺带发起第 1 次预取

        Complete(1, Online(1));
        var second = await vm.FetchNewAsync();
        Assert.NotNull(second);
        Assert.Equal(Online(1).Text, second.Text);
        Assert.Equal("hitokoto", second.Category);
        Assert.Equal(2, FetchCount); // 消费后选定句子即补预取（第 2 次请求在途），不重复

        Complete(2, Online(2));
        var third = await vm.FetchNewAsync();
        Assert.NotNull(third);
        Assert.Equal(Online(2).Text, third.Text);
        Assert.Equal(3, FetchCount); // 不漏：每次选定句子后恰好又预取一次
    }

    [Fact]
    public async Task 预取超时回退本地_在途任务保留且无第二个并发请求()
    {
        var vm = CreateVm();
        await vm.FetchNewAsync(); // 第 1 次预取在途

        Complete(1, Online(1));
        var second = await vm.FetchNewAsync();
        Assert.NotNull(second);
        Assert.Equal(Online(1).Text, second.Text); // 第 2 次预取在途（一直不完成）

        var third = await vm.FetchNewAsync(); // 等满 500ms 超时 → 回退本地
        Assert.Equal(2, FetchCount);          // 超时不丢弃也不补发：没有并发发起新请求
        Assert.NotNull(third);
        Assert.NotEqual(Online(2).Text, third.Text);

        Complete(2, Online(2));
        var fourth = await vm.FetchNewAsync(); // 下次仍能拿到留存的在途任务
        Assert.NotNull(fourth);
        Assert.Equal(Online(2).Text, fourth.Text);
        Assert.Equal(3, FetchCount);           // 消费后才补预取：全程没有并发请求
    }

    [Fact]
    public async Task 预取抛异常时回退本地且不外泄_下一次重新发起预取()
    {
        var vm = CreateVm();
        await vm.FetchNewAsync(); // 第 1 次预取在途

        Fail(1, new InvalidOperationException("一言网络故障"));
        var second = await vm.FetchNewAsync(); // 异常不能抛到调用方
        Assert.Equal(2, FetchCount);           // 失败视为已消费，选定句子后重新预取
        Assert.NotNull(second);
        Assert.NotEqual(Online(1).Text, second.Text);

        Complete(2, Online(2));
        var third = await vm.FetchNewAsync();
        Assert.NotNull(third);
        Assert.Equal(Online(2).Text, third.Text);
    }

    [Fact]
    public async Task 预取返回null时回退本地_下一次重新发起预取()
    {
        var vm = CreateVm();
        await vm.FetchNewAsync(); // 第 1 次预取在途

        Complete(1, null); // 一言服务失败返回 null：同样算已消费
        var second = await vm.FetchNewAsync();
        Assert.Equal(2, FetchCount);
        Assert.NotNull(second);
        Assert.NotEqual("hitokoto", second.Category);

        Complete(2, Online(2));
        var third = await vm.FetchNewAsync();
        Assert.NotNull(third);
        Assert.Equal(Online(2).Text, third.Text);
    }

    [Fact]
    public async Task 关闭一言后不再发起请求()
    {
        AppServices.Settings.UseHitokoto = false;
        var vm = CreateVm();
        var first = await vm.FetchNewAsync();
        Assert.Equal(0, FetchCount); // 一言关闭：完全不发请求
        Assert.NotNull(first);
        Assert.NotEqual("hitokoto", first.Category);

        // 中途再关掉：在途预取被忽略清掉，不消费也不补发
        AppServices.Settings.UseHitokoto = true;
        await vm.FetchNewAsync();
        Assert.Equal(1, FetchCount);
        AppServices.Settings.UseHitokoto = false;
        var middle = await vm.FetchNewAsync();
        Assert.Equal(1, FetchCount); // 没有发新请求
        Assert.NotNull(middle);
        Assert.NotEqual("hitokoto", middle.Category);

        Complete(1, Online(1)); // 被丢弃的任务即使补完也用不上
        AppServices.Settings.UseHitokoto = true;
        await vm.FetchNewAsync();   // 重新开启：发起全新预取
        Assert.Equal(2, FetchCount);
        Complete(2, Online(2));
        var last = await vm.FetchNewAsync();
        Assert.NotNull(last);
        Assert.Equal(Online(2).Text, last.Text);
    }

    [Fact]
    public async Task 预取到的句子最近见过时弃用回退本地()
    {
        var vm = CreateVm();
        await vm.FetchNewAsync(); // 首句本地（占位句进入"最近 50 句"）

        Complete(1, Online(1));
        var second = await vm.FetchNewAsync();
        Assert.NotNull(second);
        Assert.Equal(Online(1).Text, second.Text); // 在线句 1 已被记住

        Complete(2, Online(1)); // 一言服务端又吐了同一句
        var third = await vm.FetchNewAsync();
        Assert.Equal(3, FetchCount);                 // 弃用的结果不重复请求；选定句子后照常补预取
        Assert.NotNull(third);
        Assert.NotEqual(Online(1).Text, third.Text); // 最近见过：弃用回退本地

        Complete(3, Online(3)); // 弃用后照样选定句子并补预取
        var fourth = await vm.FetchNewAsync();
        Assert.NotNull(fourth);
        Assert.Equal(Online(3).Text, fourth.Text);
        Assert.Equal(4, FetchCount);
    }
}
