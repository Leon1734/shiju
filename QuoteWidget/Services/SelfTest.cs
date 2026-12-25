using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuoteWidget.Models;
using QuoteWidget.Views;

namespace QuoteWidget.Services;

/// <summary>
/// 自检（冒烟测试）：
///   QuoteWidget.exe --self-test --data-dir 临时目录
/// 进程内依次：把挂件（含悬停控制条）和全部窗口在屏幕外渲染并截图、静音朗读一句、
/// 在自检目录里演练拾取与遇见记录。结果以 "selftest: PASS/FAIL" 写入日志，
/// 截图输出到 数据目录\selftest\，退出码 0 = 全部通过，2 = 有失败项。
/// 必须配合独立的 --data-dir 运行，这样不触碰真实配置与「我的拾句」。
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var outputDir = Path.Combine(SettingsStore.DataDir, "selftest");
        Directory.CreateDirectory(outputDir);
        int failures = 0;

        void Report(bool ok, string name, string detail)
        {
            if (!ok) failures++;
            Log.Info($"selftest: {(ok ? "PASS" : "FAIL")} {name} {detail}".TrimEnd());
        }

        async Task CaptureWindowAsync(string name, Func<Window> create, Action<Window>? beforeCapture = null)
        {
            try
            {
                var png = await RenderOffScreenAsync(create(), beforeCapture);
                File.WriteAllBytes(Path.Combine(outputDir, name + ".png"), png);
                Report(true, "window:" + name, $"{png.Length / 1024} KB");
            }
            catch (Exception ex)
            {
                Report(false, "window:" + name, ex.GetType().Name + ": " + ex.Message);
            }
        }

        // 1. 挂件（含悬停控制条）
        try
        {
            var widget = App.Current.Widget;
            // 控制条状态由截图函数在截图那一刻取样带回（它返回时透明度已还原）
            var captured = widget == null ? default : await widget.CaptureForSelfTestAsync();
            if (captured.Png != null) File.WriteAllBytes(Path.Combine(outputDir, "widget.png"), captured.Png);
            Report(captured.Png != null, "window:widget", widget == null ? "挂件不可用" : captured.Detail);
        }
        catch (Exception ex)
        {
            Report(false, "window:widget", ex.Message);
        }

        // 2. 各窗口（屏幕外渲染，不在用户桌面上闪现）
        await CaptureWindowAsync("settings", () => new SettingsWindow());
        // 设置页新分组在折叠区下方：借"设置搜索"过滤后再截一张，同时验证搜索本身
        await CaptureWindowAsync("settings-speech", () => new SettingsWindow(),
            w => ((TextBox)w.FindName("SearchBox")).Text = "朗读");
        await CaptureWindowAsync("settings-pick", () => new SettingsWindow(),
            w => ((TextBox)w.FindName("SearchBox")).Text = "拾取");
        await CaptureWindowAsync("favorites", () => new FavoritesWindow());
        await CaptureWindowAsync("translate", () => new TranslateWindow());
        await CaptureWindowAsync("history", () => new HistoryWindow());
        // 「找一句」标签页 + 一次真实搜索
        await CaptureWindowAsync("history-find", () => new HistoryWindow(), w =>
        {
            var tabs = FindDescendants<TabControl>(w).First();
            tabs.SelectedIndex = 1;
            w.UpdateLayout(); // 标签页内容在下一次布局才生成，先强制布局再找里面的控件
            ((TextBox)w.FindName("FindBox")).Text = "人生";
            var search = FindDescendants<Button>(tabs).First(b => b.Content as string == "搜索");
            search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        await CaptureWindowAsync("myquotes", () => new MyQuotesWindow());
        await CaptureWindowAsync("favedit", () => new FavoriteEditDialog(
            new FavoriteItem { Text = "自检句子", Source = "自检", Note = "这是一条备注" }));
        await CaptureWindowAsync("bankhealth", () => new BankHealthWindow());

        // 3. 朗读（音量 0，不发声）：验证 SAPI 可用、能开始、能在安全阀内"自然读完"
        //    音频端点被占用/休眠时 SAPI 会一直报"朗读中"，这里会以 outcome=TimedOut 失败——属环境问题，不是程序缺陷
        try
        {
            var speech = SpeechService.Instance;
            bool available = speech.IsAvailable;
            var finished = new TaskCompletionSource<bool>();
            void OnStateChanged(bool speaking)
            {
                if (!speaking) finished.TrySetResult(true);
            }
            speech.StateChanged += OnStateChanged;
            bool started = false, done = false;
            int voices = speech.GetVoices().Count;
            SpeechService.Outcome outcome;
            try
            {
                started = speech.Speak("拾句自检。Self test.", volume: 0);
                done = started && await Task.WhenAny(finished.Task, Task.Delay(20000)) == finished.Task;
                outcome = speech.LastOutcome;
            }
            finally
            {
                speech.Stop();
                speech.StateChanged -= OnStateChanged;
            }
            // 朗读必须"自然读完"才算通过。设备不可用(SAPI RunningState=3)说明当前没有可用的音频输出
            // (如默认输出是已断开的蓝牙耳机/虚拟声卡)：这是环境问题，不是程序缺陷，但在结果里如实记为失败并注明原因。
            bool noAudioDevice = speech.LastRunningState == 3;
            Report(available && started && done && outcome == SpeechService.Outcome.Completed, "speech",
                $"available={available} started={started} finished={done} outcome={outcome} lastState={speech.LastRunningState} voices={voices}"
                + (noAudioDevice ? "（音频设备不可用：请接上/启用一个输出设备后重试；属环境问题，不是程序缺陷）" : ""));
        }
        catch (Exception ex)
        {
            Report(false, "speech", ex.GetType().Name + ": " + ex.Message);
        }

        // 4. 拾取：在自检目录里演练（不碰程序目录的真实「我的拾句」）
        try
        {
            var picker = new PickService(Path.Combine(outputDir, PickService.BankFileName));
            var first = picker.PickText("  自检拾取的句子\n第二行——出自自检  ", "某个网页 - 某站点 - Google Chrome");
            var loaded = picker.Load();
            string text = loaded.FirstOrDefault()?.Text ?? "";
            string source = loaded.FirstOrDefault()?.Source ?? "";
            var duplicate = picker.PickText("自检拾取的句子\n第二行——出自自检", "");
            Report(first.Success && loaded.Count == 1 && text == "自检拾取的句子\n第二行"
                   && source.StartsWith("出自自检") && !duplicate.Success,
                "pick", $"count={loaded.Count} duplicateRejected={!duplicate.Success}");
        }
        catch (Exception ex)
        {
            Report(false, "pick", ex.GetType().Name + ": " + ex.Message);
        }

        // 5. 遇见历史：记录、相邻去重、落盘、重新加载
        try
        {
            string path = Path.Combine(outputDir, "encounters.json");
            var log = new EncounterLog(path, 100);
            log.Record("自检一", "", "test");
            log.Record("自检二", "", "test");
            log.Record("自检二", "", "test");
            log.Flush();
            log.Dispose();
            var reloaded = new EncounterLog(path, 100);
            Report(reloaded.Count == 2 && reloaded.Recent(1)[0].Text == "自检二",
                "encounter", $"count={reloaded.Count}");
            reloaded.Dispose();
        }
        catch (Exception ex)
        {
            Report(false, "encounter", ex.GetType().Name + ": " + ex.Message);
        }

        // 6. 优雅退出通道（--exit 事件存在即可）
        try
        {
            using var handle = EventWaitHandle.OpenExisting(@"Local\QuoteWidget_Exit");
            Report(true, "exit-event", "ok");
        }
        catch (Exception ex)
        {
            Report(false, "exit-event", ex.GetType().Name + ": " + ex.Message);
        }

        Log.Info($"selftest: {(failures == 0 ? "PASS" : "FAIL")} 全部完成，失败 {failures} 项；截图目录 {outputDir}");
        return failures;
    }

    /// <summary>把窗口挪到屏幕外显示，等首帧渲染完成后截图为 PNG（2 倍采样，便于看清细节），然后关闭。
    /// beforeCapture 在首帧之后、截图之前执行，用来切换标签页 / 输入搜索词等。</summary>
    private static async Task<byte[]> RenderOffScreenAsync(Window window, Action<Window>? beforeCapture = null)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -30000;
        window.Top = -30000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;

        var rendered = new TaskCompletionSource();
        void OnRendered(object? sender, EventArgs e) => rendered.TrySetResult();
        window.ContentRendered += OnRendered;
        try
        {
            window.Show();
            await Task.WhenAny(rendered.Task, Task.Delay(8000));
            await Task.Delay(400); // 等数据绑定与异步刷新稳定
            if (beforeCapture != null)
            {
                beforeCapture(window);
                await Task.Delay(500); // 等过滤/切换后的界面稳定
            }
            if (window.Content is not FrameworkElement element)
                throw new InvalidOperationException("窗口没有可渲染的内容");
            return RenderToPng(element, new SolidColorBrush(Color.FromRgb(0xFA, 0xFA, 0xFC)));
        }
        finally
        {
            window.ContentRendered -= OnRendered;
            window.Close();
        }
    }

    /// <summary>在可视树里找指定类型的后代。</summary>
    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched) yield return matched;
            foreach (var sub in FindDescendants<T>(child)) yield return sub;
        }
    }

    /// <summary>把已布局完成的元素渲染成 PNG；background 为 null 时保留透明底。
    /// 直接对元素本身 Render（不经 VisualBrush），这样截图前刚改的属性（如控制条透明度）也能反映出来。</summary>
    internal static byte[] RenderToPng(FrameworkElement element, Brush? background)
    {
        element.UpdateLayout();
        int width = (int)Math.Ceiling(element.ActualWidth);
        int height = (int)Math.Ceiling(element.ActualHeight);
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("元素尺寸为 0，尚未完成布局");

        // Render(visual) 会把元素相对父级的布局偏移一起画进去（如窗口根节点的 Margin），
        // 直接按元素尺寸出图会整体右移下移、右/下两侧被裁掉同样的宽度。所以先按偏移留白，画完再裁回来。
        var offset = VisualTreeHelper.GetOffset(element);
        int padX = (int)Math.Ceiling(Math.Max(0, offset.X));
        int padY = (int)Math.Ceiling(Math.Max(0, offset.Y));
        const int scale = 2;
        var bitmap = new RenderTargetBitmap((width + padX) * scale, (height + padY) * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        if (background != null)
        {
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen())
                dc.DrawRectangle(background, null, new Rect(padX, padY, width, height));
            bitmap.Render(backdrop);
        }
        bitmap.Render(element);
        BitmapSource frame = padX + padY == 0
            ? bitmap
            : new CroppedBitmap(bitmap, new Int32Rect(padX * scale, padY * scale, width * scale, height * scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
