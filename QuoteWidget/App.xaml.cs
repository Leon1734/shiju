using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using QuoteWidget.Models;
using QuoteWidget.Services;
using QuoteWidget.Views;
using WinForms = System.Windows.Forms;

namespace QuoteWidget;

public partial class App : Application
{
    private const string MutexName = @"Local\QuoteWidget_SingleInstance";
    private const string WakeName = @"Local\QuoteWidget_Wake";
    private const string ExitName = @"Local\QuoteWidget_Exit";

    private Mutex? _mutex;
    private EventWaitHandle? _wake;
    private EventWaitHandle? _exit;
    private WinForms.NotifyIcon? _tray;
    private WidgetWindow? _widget;
    private SettingsWindow? _settingsWindow;
    private FavoritesWindow? _favoritesWindow;
    private TranslateWindow? _translateWindow;
    private HistoryWindow? _historyWindow;
    private MyQuotesWindow? _myQuotesWindow;
    private HotkeyService? _hotkeys;

    /// <summary>新的 App 实例，用于在窗口/页面中直接访问应用级操作。</summary>
    public static new App Current => (App)System.Windows.Application.Current;

    public WidgetWindow? Widget => _widget;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherException;
        StartupTrace.Mark("入口");

        // 开机自启延迟：--autostart-delay=30（错开开机高峰；此期间已占单实例位）
        int delaySeconds = 0;
        foreach (var arg in e.Args)
        {
            var m = System.Text.RegularExpressions.Regex.Match(arg, @"^--autostart-delay=(\d+)$");
            if (m.Success) delaySeconds = int.Parse(m.Groups[1].Value);
        }

        if (e.Args.Contains("--exit"))
        {
            // 命令行优雅退出：通知已在运行的实例（由它正常走退出流程）；没有实例时静默退出
            try { EventWaitHandle.OpenExisting(ExitName).Set(); } catch { }
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            // 已有实例在运行：唤出它的挂件后自己退出
            try { EventWaitHandle.OpenExisting(WakeName).Set(); } catch { /* 首实例可能还没就绪 */ }
            Shutdown();
            return;
        }

        if (delaySeconds > 0)
        {
            Log.Info($"开机延迟启动：等待 {delaySeconds} 秒");
            Thread.Sleep(delaySeconds * 1000);
        }

        CleanUpdateCache();
        AppServices.Initialize();
        Log.Cleanup();
        Log.Info("拾句启动" + (delaySeconds > 0 ? $"（延迟 {delaySeconds}s）" : ""));
        StartupTrace.Mark("服务就绪");
        if (AppServices.Settings.AutoStart)
            AutoStartService.Set(true, AppServices.Settings.AutostartDelaySeconds);

        WallpaperService.Initialize();

        _wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName);
        Task.Run(() =>
        {
            while (_wake.WaitOne())
            {
                try
                {
                    // 重复启动时唤出已有挂件，并顺手换一句新的
                    Dispatcher.Invoke(() =>
                    {
                        ShowWidget();
                        _widget?.NextQuote(forceNew: true);
                    });
                }
                catch { }
            }
        });

        // 另一实例执行 QuoteWidget.exe --exit 时优雅退出（脚本 / 测量用）
        _exit = new EventWaitHandle(false, EventResetMode.AutoReset, ExitName);
        Task.Run(() =>
        {
            while (_exit.WaitOne())
            {
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        Log.Info("收到 --exit，退出程序");
                        Shutdown();
                    });
                }
                catch { }
            }
        });

        // 「我的拾句」文件变化后重新加载词库（拾取 / 管理窗口增删改）
        PickService.Instance.Changed += () => Dispatcher.Invoke(() => AppServices.Quotes.Reload(AppServices.Settings));

        HookSettingsSideEffects();

        _widget = new WidgetWindow();
        MainWindow = _widget;
        _widget.Show();
        StartupTrace.Mark("挂件已显示");

        InitTray();
        InitHotkeys();
        StartupTrace.Mark("托盘与快捷键就绪");
        ScheduleUpdateCheck();
        ShutdownService.Initialize();
        ShutdownService.Warning += OnShutdownWarning;

        // 文档/调试用：启动时直接打开指定窗口
        if (e.Args.Contains("--open-settings")) ShowSettings();
        if (e.Args.Contains("--open-translate")) ShowTranslate();
        if (e.Args.Contains("--open-favorites")) ShowFavorites();
        if (e.Args.Contains("--open-history")) ShowHistory();
        if (e.Args.Contains("--open-myquotes")) ShowMyQuotes();
        if (e.Args.Contains("--open-shutdown")) ShowShutdownDialog();
        if (e.Args.Contains("--self-test")) _ = RunSelfTestAsync();
    }

    /// <summary>自检模式：等挂件首句就绪后跑一遍冒烟测试，按结果设置退出码后退出。</summary>
    private async Task RunSelfTestAsync()
    {
        await Task.Delay(2500);
        int failures;
        try
        {
            failures = await SelfTest.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("selftest: 未捕获异常", ex);
            failures = 1;
        }
        Shutdown(failures == 0 ? 0 : 2);
    }

    /// <summary>清理上次升级留下的缓存文件（下载包/替换脚本）。</summary>
    private static void CleanUpdateCache()
    {
        try
        {
            if (!Directory.Exists(UpdateService.UpdateDir)) return;
            foreach (var file in Directory.GetFiles(UpdateService.UpdateDir))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    /// <summary>启动 15 秒后后台静默检查更新：GitHub Release > 自定义清单 > GitHub 新提交。</summary>
    private void ScheduleUpdateCheck()
    {
        var s = AppServices.Settings;
        if (!s.GitHubUpdateCheck && string.IsNullOrWhiteSpace(s.UpdateUrl)) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(15));

            // 节流：静默检查每 6 小时一次（GitHub 匿名 API 每小时每 IP 仅 60 次，403 会静默失败）
            if (s.LastUpdateCheckAt is { } last && DateTime.Now - last < TimeSpan.FromHours(6))
            {
                Log.Info($"update: 距上次检查不足 6 小时，跳过本次静默检查");
                return;
            }
            s.LastUpdateCheckAt = DateTime.Now;
            SettingsStore.Save(s);

            UpdateChecker.UpdateInfo? info = null;
            if (s.GitHubUpdateCheck) info = await UpdateChecker.CheckGitHubReleaseAsync(s.GitHubRepo);
            if (info == null && !string.IsNullOrWhiteSpace(s.UpdateUrl))
                info = await UpdateChecker.CheckAsync(s.UpdateUrl);
            if (info != null)
            {
                Dispatcher.Invoke(() => ShowUpdateBalloon(info));
                return;
            }

            // 没有新版本时，看看仓库有没有新提交
            if (!s.GitHubUpdateCheck) return;
            var commit = await UpdateChecker.GetLatestCommitAsync(s.GitHubRepo);
            if (commit == null || commit.Sha == s.LastSeenCommitSha) return;
            bool firstBaseline = string.IsNullOrEmpty(s.LastSeenCommitSha);
            s.LastSeenCommitSha = commit.Sha;
            SettingsStore.Save(s);
            if (firstBaseline) return; // 首次启用只记录基线，不打扰
            Log.Info($"update: 仓库有新提交 {commit.ShortSha} {commit.Message}");
            Dispatcher.Invoke(() => ShowCommitBalloon(commit));
        });
    }

    private UpdateChecker.CommitInfo? _pendingCommit;

    /// <summary>托盘气泡提示仓库有新提交；点击打开提交页。</summary>
    private void ShowCommitBalloon(UpdateChecker.CommitInfo commit)
    {
        if (_tray == null) return;
        _pendingCommit = commit;
        _pendingUpdate = null;
        _tray.BalloonTipTitle = "拾句仓库有新提交";
        _tray.BalloonTipText = $"{commit.ShortSha}：{commit.Message}（点击查看）";
        _tray.ShowBalloonTip(10000);
    }

    private UpdateChecker.UpdateInfo? _pendingUpdate;

    /// <summary>托盘气泡提示有新版；点击后打开下载页（修复：以前误开清单地址）。</summary>
    private void ShowUpdateBalloon(UpdateChecker.UpdateInfo info)
    {
        if (_tray == null) return;
        _pendingUpdate = info;
        _tray.BalloonTipTitle = $"拾句有新版本 v{info.LatestVersion}（当前 v{UpdateChecker.CurrentVersion().ToString(3)}）";
        _tray.BalloonTipText = string.IsNullOrWhiteSpace(info.Notes) ? "点击打开下载页" : info.Notes;
        _tray.ShowBalloonTip(10000);
    }

    /// <summary>重启程序（导入配置后生效用）。</summary>
    public void RestartApp()
    {
        try
        {
            if (Environment.ProcessPath is { } exe)
                Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
        }
        catch { }
        Shutdown();
    }

    /// <summary>按需重建挂件窗口（亚克力/背景模式切换会影响窗口分层，无法热切换）。</summary>
    public void RecreateWidget()
    {
        try
        {
            var old = _widget;
            var wasVisible = old?.IsVisible ?? true;
            old?.SavePositionNow();
            var fresh = new WidgetWindow();
            _widget = fresh;
            MainWindow = fresh;
            old?.PermitClose();
            old?.Close();
            if (wasVisible) fresh.Show();
            _hotkeys?.Attach(fresh);
            _hotkeys?.Apply(AppServices.Settings);
            Log.Info("widget: 已重建窗口（亚克力/背景模式切换）");
        }
        catch (Exception ex)
        {
            Log.Error("widget: 重建失败", ex);
        }
    }

    /// <summary>快捷设置定时关机/重启。</summary>
    private void ScheduleShutdown(int minutes, ShutdownAction action)
    {
        ShutdownService.Schedule(DateTime.Now.AddMinutes(minutes), action);
    }

    /// <summary>打开定时关机设置窗口。</summary>
    public void ShowShutdownDialog()
    {
        try
        {
            var dialog = new ShutdownDialog
            {
                Owner = _settingsWindow is { IsVisible: true } ? _settingsWindow : null
            };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Error("shutdown: 打开设置窗口失败", ex);
        }
    }

    /// <summary>定时关机的提醒（5 分钟 / 60 秒）：托盘气泡 + 挂件气泡，点击可取消。</summary>
    private void OnShutdownWarning(string message, bool cancellable)
    {
        Dispatcher.Invoke(() =>
        {
            _pendingShutdownWarning = cancellable;
            if (_tray != null)
            {
                _tray.BalloonTipTitle = "拾句 · 定时关机提醒";
                _tray.BalloonTipText = message;
                _tray.ShowBalloonTip(10000);
            }
            _widget?.ShowNotice(message);
        });
    }

    private bool _pendingShutdownWarning;

    private void OnUpdateBalloonClick(object? sender, EventArgs e)
    {
        if (_pendingShutdownWarning)
        {
            _pendingShutdownWarning = false;
            ShutdownService.Cancel();
            return;
        }
        if (_pendingCommit is { } commit)
        {
            _pendingCommit = null;
            try { Process.Start(new ProcessStartInfo { FileName = commit.HtmlUrl, UseShellExecute = true }); } catch { }
            return;
        }
        var info = _pendingUpdate;
        if (info == null) return;
        var target = !string.IsNullOrWhiteSpace(info.DownloadUrl)
            ? info.DownloadUrl
            : AppServices.Settings.UpdateUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>交互式检查更新（设置按钮 / 托盘菜单共用）：GitHub Release 优先，其次自定义清单，最后提示新提交。</summary>
    public async Task<string> CheckUpdatesInteractiveAsync()
    {
        var s = AppServices.Settings;

        s.LastUpdateCheckAt = DateTime.Now; // 手动检查不受节流限制，但同样推进退避
        SettingsStore.Save(s);

        UpdateChecker.UpdateInfo? info = null;
        if (s.GitHubUpdateCheck) info = await UpdateChecker.CheckGitHubReleaseAsync(s.GitHubRepo);
        if (info == null && !string.IsNullOrWhiteSpace(s.UpdateUrl))
            info = await UpdateChecker.CheckAsync(s.UpdateUrl);

        if (info == null)
        {
            if (s.GitHubUpdateCheck)
            {
                var commit = await UpdateChecker.GetLatestCommitAsync(s.GitHubRepo);
                if (commit != null && commit.Sha != s.LastSeenCommitSha)
                {
                    bool firstBaseline = string.IsNullOrEmpty(s.LastSeenCommitSha);
                    s.LastSeenCommitSha = commit.Sha;
                    SettingsStore.Save(s);
                    if (firstBaseline)
                        return $"已记录仓库基线（{commit.ShortSha}）。当前已是最新版本；以后有新提交或新 Release 会在这里提示。";
                    Log.Info($"update: 仓库有新提交 {commit.ShortSha}");
                    try { Process.Start(new ProcessStartInfo { FileName = commit.HtmlUrl, UseShellExecute = true }); } catch { }
                    return $"仓库有新提交（{commit.ShortSha}：{commit.Message}），已打开提交页；正式版本发布后这里会提示升级。";
                }
            }
            if (!s.GitHubUpdateCheck && string.IsNullOrWhiteSpace(s.UpdateUrl))
                return "未配置更新来源。可在设置 → 通用 开启「从 GitHub 检查更新」。";
            return "已是最新版本。";
        }

        Log.Info($"update: 发现新版本 {info.LatestVersion}");
        if (!string.IsNullOrWhiteSpace(info.FileUrl))
        {
            var go = MessageBox.Show(
                $"发现新版本 v{info.LatestVersion}（当前 v{UpdateChecker.CurrentVersion().ToString(3)}）\n\n{info.Notes}\n\n立即下载并升级？升级会自动重启程序，词库与设置不受影响。",
                "拾句 · 软件升级", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (go != MessageBoxResult.Yes) return "已取消升级。";
            var path = await UpdateService.DownloadAsync(info);
            UpdateService.ApplyAndRestart(path);
            return "正在升级并重启…";
        }

        ShowUpdateBalloon(info);
        try
        {
            Process.Start(new ProcessStartInfo { FileName = info.DownloadUrl, UseShellExecute = true });
        }
        catch { }
        return $"发现新版本 v{info.LatestVersion}，已打开下载页。";
    }

    

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("拾句退出");
        try
        {
            SpeechService.Instance.Stop();
            EncounterLog.Instance.Flush(); // 遇见历史有 2 秒防抖，退出前必须落盘
        }
        catch { }
        try
        {
            _widget?.SavePositionNow();
            SettingsStore.Save(AppServices.Settings);
        }
        catch { }
        try { _hotkeys?.Dispose(); } catch { }
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
        }
        catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>设置项变化需要的应用级副作用（挂件外观由 WidgetWindow 自行监听）。</summary>
    private void HookSettingsSideEffects()
    {
        AppServices.Settings.PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(AppSettings.AutoStart):
                    AutoStartService.Set(AppServices.Settings.AutoStart, AppServices.Settings.AutostartDelaySeconds);
                    break;
                case nameof(AppSettings.AutostartDelaySeconds):
                    if (AppServices.Settings.AutoStart)
                        AutoStartService.Set(true, AppServices.Settings.AutostartDelaySeconds);
                    break;
                case nameof(AppSettings.ClickThrough):
                    _widget?.ApplyClickThrough();
                    break;
                case nameof(AppSettings.DesktopOnlyWidget):
                    _widget?.ApplyDisplayMode();
                    break;
                case nameof(AppSettings.CatMovie):
                case nameof(AppSettings.CatGame):
                case nameof(AppSettings.CatNovel):
                case nameof(AppSettings.CatLyric):
                case nameof(AppSettings.RandomMode):
                    AppServices.Quotes.Reload(AppServices.Settings);
                    break;
                case nameof(AppSettings.AcrylicBackdrop):
                case nameof(AppSettings.BgMode):
                    // 亚克力与否决定窗口分层模式，无法热切换 → 重建挂件窗口
                    if (_widget != null && _widget.IsAcrylicMode != DesiredAcrylic(AppServices.Settings))
                        RecreateWidget();
                    break;
            }
        };
    }

    /// <summary>当前设置下是否应使用亚克力背景（需 Win11 22H2+，且非全透明模式）。</summary>
    public static bool DesiredAcrylic(AppSettings s) =>
        s.AcrylicBackdrop
        && s.BgMode != BackgroundMode.Transparent
        && Environment.OSVersion.Version.Build >= 22621;

    /// <summary>全局快捷键：挂在挂件窗口的消息钩子上。</summary>
    private void InitHotkeys()
    {
        _hotkeys = new HotkeyService();
        _hotkeys.Attach(_widget!);
        _hotkeys.Pressed += action =>
        {
            switch (action)
            {
                case HotkeyService.Action.Switch: _widget?.NextQuote(forceNew: true); break;
                case HotkeyService.Action.Favorite: _widget?.FavoriteCurrent(); break;
                case HotkeyService.Action.Toggle: ToggleWidget(); break;
                case HotkeyService.Action.Pause: _widget?.ToggleAutoPause(); break;
                case HotkeyService.Action.Speak: _widget?.ToggleSpeech(); break;
                case HotkeyService.Action.Pick: _widget?.PickFromClipboard(); break;
            }
        };
        ApplyHotkeys();
        AppServices.Settings.PropertyChanged += (_, args) =>
        {
            if (_suppressHotkeyHook) return;
            if (args.PropertyName is nameof(AppSettings.HotkeySwitch)
                or nameof(AppSettings.HotkeyFavorite) or nameof(AppSettings.HotkeyToggle)
                or nameof(AppSettings.HotkeyPause) or nameof(AppSettings.HotkeySpeech)
                or nameof(AppSettings.HotkeyPick))
            {
                ApplyHotkeys();
            }
        };
    }

    private bool _suppressHotkeyHook;

    /// <summary>注册快捷键并把"自动改用备用组合"的结果写回设置，保证界面与实际情况一致。</summary>
    private void ApplyHotkeys()
    {
        var changed = _hotkeys!.Apply(AppServices.Settings);
        if (changed.Count == 0) return;
        _suppressHotkeyHook = true;
        try
        {
            foreach (var (action, combo) in changed)
            {
                switch (action)
                {
                    case HotkeyService.Action.Switch: AppServices.Settings.HotkeySwitch = combo; break;
                    case HotkeyService.Action.Favorite: AppServices.Settings.HotkeyFavorite = combo; break;
                    case HotkeyService.Action.Toggle: AppServices.Settings.HotkeyToggle = combo; break;
                    case HotkeyService.Action.Pause: AppServices.Settings.HotkeyPause = combo; break;
                    case HotkeyService.Action.Speak: AppServices.Settings.HotkeySpeech = combo; break;
                    case HotkeyService.Action.Pick: AppServices.Settings.HotkeyPick = combo; break;
                }
                Log.Info($"hotkey: {action} 已自动改用备用组合「{combo}」并写回设置");
            }
            SettingsStore.Save(AppServices.Settings);
        }
        finally
        {
            _suppressHotkeyHook = false;
        }
    }

    private void InitTray()
    {
        var menu = new WinForms.ContextMenuStrip();

        menu.Items.Add("上一句", null, (_, _) => _widget?.PrevQuote());
        menu.Items.Add("下一句", null, (_, _) => _widget?.NextQuote(forceNew: false));
        menu.Items.Add("随机换句", null, (_, _) => _widget?.NextQuote(forceNew: true));
        menu.Items.Add("今日一句", null, (_, _) => _widget?.ShowDaily());
        var speechItem = new WinForms.ToolStripMenuItem("朗读当前句", null, (_, _) => _widget?.ToggleSpeech());
        menu.Items.Add(speechItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());

        menu.Items.Add("生成分享图", null, (_, _) => _widget?.ShareCurrent());
        menu.Items.Add("收藏当前句子", null, (_, _) => _widget?.FavoriteCurrent());
        menu.Items.Add("拾取剪贴板到「我的拾句」", null, (_, _) => _widget?.PickFromClipboard());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        var showHideItem = new WinForms.ToolStripMenuItem("显示 / 隐藏挂件");
        showHideItem.Click += (_, _) => ToggleWidget();
        menu.Items.Add(showHideItem);

        menu.Items.Add("翻译小窗", null, (_, _) => ShowTranslate());
        menu.Items.Add("收藏夹", null, (_, _) => ShowFavorites());
        menu.Items.Add("最近遇见…", null, (_, _) => ShowHistory());
        menu.Items.Add("我的拾句…", null, (_, _) => ShowMyQuotes());
        menu.Items.Add("设置", null, (_, _) => ShowSettings());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        var clickThroughItem = new WinForms.ToolStripMenuItem("鼠标穿透")
        {
            CheckOnClick = true,
            Checked = AppServices.Settings.ClickThrough
        };
        clickThroughItem.Click += (_, _) => AppServices.Settings.ClickThrough = clickThroughItem.Checked;
        menu.Items.Add(clickThroughItem);

        var autoStartItem = new WinForms.ToolStripMenuItem("开机自启")
        {
            CheckOnClick = true,
            Checked = AppServices.Settings.AutoStart
        };
        autoStartItem.Click += (_, _) => AppServices.Settings.AutoStart = autoStartItem.Checked;
        menu.Items.Add(autoStartItem);

        var hitokotoItem = new WinForms.ToolStripMenuItem("一言在线补充")
        {
            CheckOnClick = true,
            Checked = AppServices.Settings.UseHitokoto
        };
        hitokotoItem.Click += (_, _) => AppServices.Settings.UseHitokoto = hitokotoItem.Checked;
        menu.Items.Add(hitokotoItem);

        var pauseItem = new WinForms.ToolStripMenuItem("暂停自动换句")
        {
            CheckOnClick = true
        };
        pauseItem.Click += (_, _) => _widget?.ToggleAutoPause();
        menu.Items.Add(pauseItem);

        var favoriteOnlyItem = new WinForms.ToolStripMenuItem("只显示收藏的句子")
        {
            CheckOnClick = true,
            Checked = AppServices.Settings.FavoriteOnlyMode
        };
        favoriteOnlyItem.Click += (_, _) =>
        {
            AppServices.Settings.FavoriteOnlyMode = favoriteOnlyItem.Checked;
            SettingsStore.Save(AppServices.Settings);
        };
        menu.Items.Add(favoriteOnlyItem);

        var desktopOnlyItem = new WinForms.ToolStripMenuItem("只在桌面显示（其它窗口在前台时隐藏）")
        {
            CheckOnClick = true,
            Checked = AppServices.Settings.DesktopOnlyWidget
        };
        desktopOnlyItem.Click += (_, _) => AppServices.Settings.DesktopOnlyWidget = desktopOnlyItem.Checked;
        menu.Items.Add(desktopOnlyItem);

        // —— 定时关机 ——
        menu.Items.Add(new WinForms.ToolStripSeparator());
        var shutdownMenu = new WinForms.ToolStripMenuItem("定时关机");
        shutdownMenu.DropDownItems.Add("30 分钟后", null, (_, _) => ScheduleShutdown(30, ShutdownAction.Shutdown));
        shutdownMenu.DropDownItems.Add("60 分钟后", null, (_, _) => ScheduleShutdown(60, ShutdownAction.Shutdown));
        shutdownMenu.DropDownItems.Add("120 分钟后", null, (_, _) => ScheduleShutdown(120, ShutdownAction.Shutdown));
        shutdownMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
        shutdownMenu.DropDownItems.Add("自定义时间…", null, (_, _) => ShowShutdownDialog());
        var shutdownCancelItem = new WinForms.ToolStripMenuItem("取消定时");
        shutdownCancelItem.Click += (_, _) => ShutdownService.Cancel();
        shutdownMenu.DropDownItems.Add(shutdownCancelItem);
        menu.Items.Add(shutdownMenu);

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("检查更新", null, (_, _) => _ = CheckUpdatesInteractiveAsync());
        menu.Items.Add("退出", null, (_, _) => ExitApp());

        // 打开菜单前同步勾选状态 + 刷新"显示/隐藏"的当前状态文案
        menu.Opening += (_, _) =>
        {
            clickThroughItem.Checked = AppServices.Settings.ClickThrough;
            autoStartItem.Checked = AppServices.Settings.AutoStart;
            hitokotoItem.Checked = AppServices.Settings.UseHitokoto;
            desktopOnlyItem.Checked = AppServices.Settings.DesktopOnlyWidget;
            favoriteOnlyItem.Checked = AppServices.Settings.FavoriteOnlyMode;
            pauseItem.Checked = _widget?.IsAutoPaused ?? false;

            shutdownCancelItem.Text = ShutdownService.IsScheduled
                ? $"取消定时（{ShutdownService.ActionName(ShutdownService.Action)} · 剩余 {ShutdownService.RemainingText}）"
                : "取消定时（未设置）";
            shutdownCancelItem.Enabled = ShutdownService.IsScheduled;

            showHideItem.Text = _widget switch
            {
                null => "显示 / 隐藏挂件",
                { IsVisible: true } => "隐藏挂件（当前：显示中）",
                _ => "显示挂件（当前：已隐藏）"
            };

            speechItem.Text = SpeechService.Instance.IsSpeaking ? "停止朗读" : "朗读当前句";
            speechItem.Enabled = AppServices.Settings.SpeechEnabled;
        };

        var iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"))!.Stream;
        _tray = new WinForms.NotifyIcon
        {
            Text = "拾句 · 桌面名言",
            Icon = new System.Drawing.Icon(iconStream),
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Left) ToggleWidget();
        };
        _tray.BalloonTipClicked += OnUpdateBalloonClick;
    }

    private void ToggleWidget()
    {
        if (_widget == null) return;

        if (AppServices.Settings.DesktopOnlyWidget)
        {
            // 桌面层模式：挂件平时在最底层（被窗口自然遮挡），托盘点击=临时置顶 30 秒
            if (_widget.IsVisible) _widget.Hide();
            else _widget.TempRaiseForTray();
            return;
        }

        if (_widget.IsVisible)
        {
            _widget.Hide();
        }
        else
        {
            _widget.Show();
        }
    }

    public void ShowWidget()
    {
        _widget?.Show();
    }

    /// <summary>把一句话显示到挂件上（收藏夹 / 最近遇见 / 我的拾句的"显示到挂件"）。
    /// 桌面层模式下挂件在最底层会被窗口挡住，所以临时置顶 30 秒让用户能看到。</summary>
    public void ShowQuote(Quote quote)
    {
        if (_widget == null) return;
        if (AppServices.Settings.DesktopOnlyWidget) _widget.TempRaiseForTray();
        else _widget.Show();
        _widget.DisplayQuote(quote);
    }

    public void ShowSettings(bool focusTranslation = false)
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Show();
        if (focusTranslation) _settingsWindow.FocusTranslationSection();
        _settingsWindow.Activate();
    }

    public void ShowFavorites()
    {
        if (_favoritesWindow == null)
        {
            _favoritesWindow = new FavoritesWindow();
            _favoritesWindow.Closed += (_, _) => _favoritesWindow = null;
        }
        _favoritesWindow.Show();
        _favoritesWindow.Activate();
    }

    /// <summary>最近遇见 / 找一句。</summary>
    public void ShowHistory()
    {
        if (_historyWindow == null)
        {
            _historyWindow = new HistoryWindow();
            _historyWindow.QuoteRequested += ShowQuote;
            _historyWindow.Closed += (_, _) => _historyWindow = null;
        }
        _historyWindow.Show();
        _historyWindow.Activate();
    }

    /// <summary>我的拾句（拾取到的句子的管理窗口）。</summary>
    public void ShowMyQuotes()
    {
        if (_myQuotesWindow == null)
        {
            _myQuotesWindow = new MyQuotesWindow();
            _myQuotesWindow.QuoteRequested += ShowQuote;
            _myQuotesWindow.Closed += (_, _) => _myQuotesWindow = null;
        }
        _myQuotesWindow.Show();
        _myQuotesWindow.Activate();
    }

    public void ShowTranslate(string? prefill = null)
    {
        if (_translateWindow == null)
        {
            _translateWindow = new TranslateWindow();
            _translateWindow.Closed += (_, _) => _translateWindow = null;
        }
        _translateWindow.Show();
        if (!string.IsNullOrWhiteSpace(prefill)) _translateWindow.Prefill(prefill);
        _translateWindow.Activate();
    }

    public void ExitApp()
    {
        var go = MessageBox.Show(
            "确定要退出拾句吗？\n\n退出后挂件与托盘图标都会关闭；如需再次使用请重新运行程序。",
            "拾句", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (go != MessageBoxResult.OK) return;
        _settingsWindow?.Close();
        _favoritesWindow?.Close();
        Shutdown();
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI 线程异常", e.Exception);
        try
        {
            MessageBox.Show(
                "拾句遇到了一点小问题，但会继续运行。\n\n" + e.Exception.Message,
                "拾句", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
        e.Handled = true;
    }
}
