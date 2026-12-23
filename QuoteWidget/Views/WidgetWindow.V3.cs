using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using QuoteWidget.Models;
using QuoteWidget.Services;

namespace QuoteWidget.Views;

/// <summary>
/// 挂件的 v3.0 扩展：朗读、遇见历史记录、拾取（快捷键 / 拖拽）、优雅关闭、空闲瘦身。
/// 与主文件分开，避免 WidgetWindow.xaml.cs 继续膨胀；用到的私有成员都在主文件里。
/// </summary>
public partial class WidgetWindow
{
    // ———————— 生命周期 ————————

    /// <summary>主构造函数末尾调用：订阅朗读状态、挂关闭消息钩子。</summary>
    private void InitV3()
    {
        SpeechService.Instance.StateChanged += OnSpeechStateChanged;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            source?.AddHook(WmCloseHook);
        };
    }

    /// <summary>窗口关闭时解除订阅并停止朗读。</summary>
    private void DisposeV3()
    {
        try
        {
            SpeechService.Instance.StateChanged -= OnSpeechStateChanged;
            SpeechService.Instance.Stop();
        }
        catch { }
    }

    private bool _permitClose;

    /// <summary>允许窗口被直接关闭（App 重建挂件窗口时调用，保险起见）。</summary>
    public void PermitClose() => _permitClose = true;

    /// <summary>
    /// 外部发来的 WM_CLOSE 视为"退出程序"（托盘右键退出、taskkill 不加 /F、脚本关闭都走这里）。
    /// 挂件没有标题栏，Window.Close 不会经过这条消息，所以不影响窗口重建。
    /// </summary>
    private IntPtr WmCloseHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmClose = 0x0010;
        if (msg == WmClose && !_permitClose)
        {
            handled = true;
            _permitClose = true;
            Log.Info("widget: 收到关闭请求，退出程序");
            System.Windows.Application.Current?.Shutdown();
        }
        return IntPtr.Zero;
    }

    /// <summary>启动稳定后做一次瘦身：回收启动期垃圾并把工作集交还系统（之后不再周期性执行）。</summary>
    private async Task TrimAfterStartupAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (_trimAfterStartupDone) return;
        _trimAfterStartupDone = true;
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            MemoryTrimmer.Trim();
        }
        catch { }
    }

    private bool _trimAfterStartupDone;

    // ———————— 朗读 ————————

    /// <summary>朗读 / 停止朗读当前句（悬停按钮、右键菜单、托盘、快捷键共用）。</summary>
    public void ToggleSpeech()
    {
        var speech = SpeechService.Instance;
        if (speech.IsSpeaking)
        {
            speech.Stop();
            ShowToast("已停止朗读");
            return;
        }
        SpeakCurrent();
    }

    /// <summary>朗读当前句；silent=true 时失败不提示（自动朗读用）。</summary>
    private void SpeakCurrent(bool silent = false)
    {
        var s = AppServices.Settings;
        var speech = SpeechService.Instance;
        var quote = _vm.CurrentQuote;

        if (!s.SpeechEnabled)
        {
            if (!silent) ShowToast("朗读已在设置中关闭");
            return;
        }
        if (!speech.IsAvailable)
        {
            if (!silent) ShowToast("本机没有可用的语音引擎");
            return;
        }
        if (quote == null || string.IsNullOrWhiteSpace(quote.Text)) return;
        _speechUserInitiated = !silent;
        if (!speech.Speak(quote.Text, s.SpeechRate, s.SpeechVolume, s.SpeechVoice))
        {
            _speechUserInitiated = false;
            if (!silent) ShowToast("朗读失败");
        }
    }

    /// <summary>当前这次朗读是不是用户主动点的（是的话，没读完要说明原因）。</summary>
    private bool _speechUserInitiated;

    /// <summary>换句后自动朗读：挂件可见且不在勿扰时段才读（夜间不念书，隐藏时不念）。</summary>
    private void MaybeAutoRead()
    {
        var s = AppServices.Settings;
        if (!s.SpeechAutoRead || !IsVisible || InDoNotDisturb()) return;
        SpeakCurrent(silent: true);
    }

    private void OnSpeechStateChanged(bool speaking)
    {
        ApplySpeechUi();
        if (speaking || !_speechUserInitiated) return;
        _speechUserInitiated = false;
        switch (SpeechService.Instance.LastOutcome)
        {
            case SpeechService.Outcome.Failed:
                ShowToast("朗读失败：音频设备不可用");
                break;
            case SpeechService.Outcome.TimedOut:
                ShowToast("朗读超时已停止：音频设备可能被占用或已休眠");
                break;
        }
    }

    /// <summary>按设置与朗读状态刷新朗读入口（关闭朗读时隐藏入口；朗读中变为"停止"）。</summary>
    private void ApplySpeechUi()
    {
        bool enabled = AppServices.Settings.SpeechEnabled;
        bool speaking = SpeechService.Instance.IsSpeaking;
        SpeechButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SpeechButton.Content = speaking ? "停止朗读" : "朗读";
        SpeechButton.ToolTip = speaking ? "停止朗读" : "朗读当前句（Windows 内置语音）";
        MenuSpeechItem.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        MenuSpeechItem.Header = speaking ? "停止朗读" : "朗读当前句";
    }

    private void OnSpeechClick(object sender, RoutedEventArgs e) => ToggleSpeech();

    private void OnMenuSpeechClick(object sender, RoutedEventArgs e) => ToggleSpeech();

    private void OnMenuHistory(object sender, RoutedEventArgs e) => App.Current.ShowHistory();

    private void OnMenuMyQuotes(object sender, RoutedEventArgs e) => App.Current.ShowMyQuotes();

    // ———————— 遇见历史 ————————

    /// <summary>记录一次"遇见"：占位句不记；从收藏夹/历史窗口主动定位显示的不算遇见（record=false）。</summary>
    private void RecordEncounter(Quote quote, bool record)
    {
        if (!record || !AppServices.Settings.EncounterLogEnabled) return;
        if (quote.Id == "empty" || string.IsNullOrWhiteSpace(quote.Text)) return;
        EncounterLog.Instance.Record(quote.Text, quote.Source, quote.Category);
    }

    // ———————— 拾取 ————————

    /// <summary>拾取剪贴板文字（全局快捷键 / 右键菜单 / 托盘调用）。</summary>
    public void PickFromClipboard() => FinishPick(PickService.Instance.PickFromClipboard());

    private void OnMenuPickClick(object sender, RoutedEventArgs e) => PickFromClipboard();

    /// <summary>拖拽经过：有文字就显示"复制"光标。</summary>
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasText(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>把文字拖到挂件上 = 拾取（拖拽来源的出处无从得知，留空）。</summary>
    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var raw = e.Data.GetData(DataFormats.UnicodeText) as string
                  ?? e.Data.GetData(DataFormats.Text) as string;
        FinishPick(PickService.Instance.PickText(raw, ""));
    }

    private static bool HasText(IDataObject data) =>
        data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text);

    /// <summary>拾取成功后：重载词库、按设置立即显示、气泡告知。</summary>
    private void FinishPick(PickService.PickResult result)
    {
        if (!result.Success || result.Quote == null)
        {
            ShowToast(result.Message);
            return;
        }
        // 词库重载由 App 订阅 PickService.Changed 统一处理，这里只管显示与提示
        if (AppServices.Settings.PickShowImmediately) DisplayQuote(result.Quote);
        ShowToast(string.IsNullOrEmpty(result.Quote.Source)
            ? result.Message
            : $"{result.Message}，出处：{result.Quote.Source}");
        Log.Info("pick: 已拾取「" + Truncate(result.Quote.Text, 30) + "」");
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ———————— 自检 ————————

    /// <summary>自检用：把悬停控制条临时设为可见，渲染挂件内容为 PNG（透明底），然后还原。
    /// 同时带回截图那一刻控制条的状态（透明度、尺寸、首个按钮的文字颜色），供排查"悬停按钮看不见"类问题——
    /// 必须在这里取，返回时透明度已经还原成 0。</summary>
    internal async Task<(byte[]? Png, string Detail)> CaptureForSelfTestAsync()
    {
        double savedOpacity = ControlBar.Opacity;
        bool savedHitTest = ControlBar.IsHitTestVisible;
        var savedTip = OnboardingTip.Visibility;
        try
        {
            ControlBar.BeginAnimation(OpacityProperty, null);
            ControlBar.Opacity = 1;
            ControlBar.IsHitTestVisible = false;
            // 首次运行时欢迎提示盖在控制条中间几个按钮上面，截图看不到它们
            OnboardingTip.Visibility = Visibility.Collapsed;
            await Task.Delay(250); // 让控制条真正走一帧渲染
            var first = ControlBar.Children.OfType<System.Windows.Controls.Button>().FirstOrDefault();
            string color = first?.Foreground is System.Windows.Media.SolidColorBrush brush ? brush.Color.ToString() : "?";
            string detail = $"控制条 opacity={ControlBar.Opacity} 尺寸={ControlBar.ActualWidth:0}x{ControlBar.ActualHeight:0} 首按钮前景={color} 可见={first?.Visibility}";
            return (SelfTest.RenderToPng(Root, null), detail);
        }
        finally
        {
            OnboardingTip.Visibility = savedTip;
            ControlBar.Opacity = savedOpacity;
            ControlBar.IsHitTestVisible = savedHitTest;
        }
    }

    // ———————— 卡片流光动画 ————————

    /// <summary>挂件隐藏时停掉卡片流光动画（看不见就没有必要渲染），恢复显示时再续上。</summary>
    private void SetCardFlowAnimation(bool on)
    {
        if (_flowRotate == null || _flowAnim == null) return;
        _flowRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
            on ? _flowAnim : null);
    }
}
