using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace QuoteWidget.Services;

/// <summary>已安装的一个语音。</summary>
/// <param name="Id">注册表令牌 Id（如 HKLM\...\Tokens\TTS_MS_ZH-CN_HUIHUI_11.0）。</param>
/// <param name="Description">语音描述名（如 Microsoft Huihui Desktop）。</param>
/// <param name="Language">语言码第一段（形如 "804"=zh-CN、"409"=en-US）。</param>
/// <param name="Gender">性别（Male/Female，取不到为空串）。</param>
public sealed record SpeechVoice(string Id, string Description, string Language, string Gender);

/// <summary>
/// 朗读服务：用 Windows 内置 SAPI（SAPI.SpVoice COM）朗读句子，零第三方依赖。
/// COM 走晚期绑定（dynamic），第一次用到才创建；所有 COM 调用都包在 try/catch 里，
/// 失败只记日志并置为不可用，绝不让异常冒泡到 UI。
/// 朗读结束用 DispatcherTimer（150ms，须在 UI 线程调用 Speak/Stop）轮询
/// Status.RunningState 判定，另有 5 分钟安全阀防状态轮询失灵。
/// </summary>
public sealed class SpeechService : IDisposable
{
    /// <summary>全局共享实例。</summary>
    public static SpeechService Instance { get; } = new();

    private const int MaxSpeakLength = 1500;                                    // 朗读文本最大字数
    private static readonly TimeSpan MaxSpeakDuration = TimeSpan.FromMinutes(5); // 单次朗读安全阀

    private readonly object _lock = new();
    private dynamic? _voice;   // SAPI.SpVoice COM 对象（按需创建）
    private DispatcherTimer? _timer;
    private bool _available;
    private bool _speaking;
    private bool _paused;      // 我们主动暂停（区别于朗读自然结束）
    private DateTime _speakStart;

    private SpeechService()
    {
        // ProgID 不存在 → 本机没有 SAPI，此后所有操作为空操作
        try
        {
            _available = Type.GetTypeFromProgID("SAPI.SpVoice") != null;
        }
        catch
        {
            _available = false;
        }
    }

    /// <summary>本机 SAPI 是否可用（COM 组件不存在 / 未安装任何语音 / 出错时为 false，此后所有操作为空操作）。</summary>
    public bool IsAvailable => _available;

    /// <summary>是否正在朗读（含暂停中；结束/停止后为 false）。</summary>
    public bool IsSpeaking => _speaking;

    /// <summary>朗读开始(true)/结束(false)时触发（UI 线程）。</summary>
    public event Action<bool>? StateChanged;

    /// <summary>已安装语音列表；SAPI 不可用或出错时返回空列表，绝不抛异常。</summary>
    public List<SpeechVoice> GetVoices()
    {
        var list = new List<SpeechVoice>();
        lock (_lock)
        {
            try
            {
                dynamic? v = Voice;
                if (v == null) return list;
                dynamic tokens = v.GetVoices();
                int count = (int)tokens.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic token = tokens.Item(i);
                    // 单个属性取不到就空串，不影响其余语音
                    string id = TryGet(() => (string)token.Id);
                    string desc = TryGet(() => (string)token.GetDescription());
                    string lang = TryGet(() => (string)token.GetAttribute("Language"));
                    string gender = TryGet(() => (string)token.GetAttribute("Gender"));
                    // Language 形如 "804" 或 "804;409"，取第一段
                    int sep = lang.IndexOf(';');
                    if (sep >= 0) lang = lang[..sep];
                    list.Add(new SpeechVoice(id, desc, lang, gender));
                }
            }
            catch (Exception ex)
            {
                MarkUnavailable("枚举语音失败：" + ex.Message);
            }
        }
        return list;
    }

    /// <summary>
    /// 开始朗读并立即返回（异步）。朗读中再次调用会先停掉上一句。
    /// voiceId 为空 = 按文本语言自动选（中文文本优先中文语音）；找不到指定语音就用系统默认。
    /// 返回是否成功开始。
    /// </summary>
    public bool Speak(string text, int rate = 0, int volume = 100, string voiceId = "")
    {
        lock (_lock)
        {
            if (!_available) return false;
            string norm = NormalizeForSpeech(text);
            if (norm.Length == 0) return false;

            StopCore(); // 先停掉上一句

            try
            {
                dynamic? v = Voice;
                if (v == null) return false;

                v.Volume = Math.Clamp(volume, 0, 100);
                v.Rate = Math.Clamp(rate, -10, 10);

                // 选语音：显式 voiceId 优先；否则按文本语言自动选；都没有则保持系统默认
                string wantId = voiceId != "" ? voiceId : PickAutoVoiceId(norm, GetVoices());
                if (wantId != "")
                {
                    dynamic? token = FindVoiceToken(v.GetVoices(), wantId);
                    if (token != null) v.Voice = token;
                }

                _paused = false;
                _speakStart = DateTime.Now;
                v.Speak(norm, 1); // 1 = SVSFlagsAsync
                _speaking = true;
                StartTimer();
                StateChanged?.Invoke(true);
                return true;
            }
            catch (Exception ex)
            {
                MarkUnavailable("朗读失败：" + ex.Message);
                return false;
            }
        }
    }

    /// <summary>暂停朗读（仅当正在朗读且未暂停时有效）。</summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (!_available || !_speaking || _paused) return;
            try
            {
                _voice?.Pause();
                _paused = true;
            }
            catch (Exception ex)
            {
                Log.Warn("speech: 暂停失败：" + ex.Message);
            }
        }
    }

    /// <summary>继续朗读。</summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (!_available || !_paused) return;
            try
            {
                _voice?.Resume();
                _paused = false;
            }
            catch (Exception ex)
            {
                Log.Warn("speech: 继续朗读失败：" + ex.Message);
            }
        }
    }

    /// <summary>停止朗读并复位状态；之前在朗读则触发 StateChanged(false)。</summary>
    public void Stop()
    {
        lock (_lock)
        {
            StopCore();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            StopCore();
            if (_voice != null)
            {
                try { Marshal.ReleaseComObject(_voice); } catch { }
                _voice = null;
            }
            _timer?.Stop();
            _timer = null;
            _available = false; // 单例释放后不再重建，所有操作变为空操作
            Log.Info("speech: 已释放");
        }
    }

    // ————————————————————————————————————————————————
    // 内部：COM 状态轮询
    // ————————————————————————————————————————————————

    /// <summary>停掉当前朗读（复位状态、停定时器、触发结束事件），供 Speak 换句 / Stop / Dispose 复用。</summary>
    private void StopCore()
    {
        bool wasSpeaking = _speaking;
        _paused = false;
        _speaking = false;
        _timer?.Stop();
        try
        {
            // 已创建过 COM 对象才清队列，避免 Stop 无谓地激活 SAPI
            dynamic? voice = _voice;
            if (_available && voice != null)
                voice!.Speak("", 3); // 3 = SVSFPurgeBeforeSpeak | SVSFlagsAsync：清空队列并停止（dynamic 接收器不做可空流分析，用 ! 标注上方已判空）
        }
        catch (Exception ex)
        {
            Log.Warn("speech: 停止朗读失败：" + ex.Message);
        }
        if (wasSpeaking)
            StateChanged?.Invoke(false);
    }

    /// <summary>SAPI.SpVoice COM 对象，第一次用到才创建；创建失败或本机无语音 → 不可用。</summary>
    private dynamic? Voice
    {
        get
        {
            if (!_available) return null;
            if (_voice != null) return _voice;
            try
            {
                var type = Type.GetTypeFromProgID("SAPI.SpVoice");
                dynamic? v = type == null ? null : Activator.CreateInstance(type);
                if (v == null)
                {
                    MarkUnavailable("创建 SAPI.SpVoice 失败");
                    return null;
                }
                if ((int)v.GetVoices().Count == 0)
                {
                    MarkUnavailable("本机未安装任何语音");
                    return null;
                }
                _voice = v;
            }
            catch (Exception ex)
            {
                MarkUnavailable("初始化 SAPI 失败：" + ex.Message);
                return null;
            }
            return _voice;
        }
    }

    /// <summary>标记为不可用（记日志），此后所有操作为空操作。</summary>
    private void MarkUnavailable(string reason)
    {
        Log.Warn("speech: " + reason + "，朗读功能已禁用");
        _available = false;
    }

    /// <summary>在语音令牌集合里找 Id 相同的令牌；找不到返回 null（保持系统默认语音）。</summary>
    private static dynamic? FindVoiceToken(dynamic tokens, string voiceId)
    {
        try
        {
            int count = (int)tokens.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic token = tokens.Item(i);
                if ((string)token.Id == voiceId) return token;
            }
        }
        catch { }
        return null;
    }

    private void StartTimer()
    {
        _timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick -= PollSpeakState; // 防重复订阅
        _timer.Tick += PollSpeakState;
        _timer.Start();
    }

    private void PollSpeakState(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (!_speaking)
            {
                _timer?.Stop();
                return;
            }
            dynamic? voice = _voice; // 取本地副本，避免方法调用后字段空状态不可跟踪
            if (voice == null)
            {
                FinishSpeaking();
                return;
            }

            // 安全阀：单次朗读超过 5 分钟强制停止，防状态轮询失灵导致永远"朗读中"
            if (DateTime.Now - _speakStart > MaxSpeakDuration)
            {
                Log.Warn("speech: 朗读超过 5 分钟，强制停止");
                StopCore();
                return;
            }

            try
            {
                // RunningState：0=完成 1=朗读中 2=已暂停
                int state = (int)voice.Status.RunningState;
                // 主动暂停期间 RunningState=2；若读到 0 且非暂停 → 朗读结束
                if (state == 0 && !_paused)
                    FinishSpeaking();
            }
            catch (Exception ex)
            {
                MarkUnavailable("查询朗读状态失败：" + ex.Message);
                FinishSpeaking(); // 状态查不到时按结束处理，避免 IsSpeaking 卡死
            }
        }
    }

    /// <summary>朗读自然结束：停表、复位、通知。</summary>
    private void FinishSpeaking()
    {
        _timer?.Stop();
        _speaking = false;
        _paused = false;
        StateChanged?.Invoke(false);
    }

    /// <summary>读取 COM 对象的一个字符串属性/调用，失败返回空串。</summary>
    private static string TryGet(Func<string> get)
    {
        try { return get() ?? ""; }
        catch { return ""; }
    }

    // ————————————————————————————————————————————————
    // 纯函数（供单元测试与选音逻辑复用）
    // ————————————————————————————————————————————————

    /// <summary>把句子整理成适合朗读的文本：换行替换为中文逗号"，"；连续空白合并为一个空格；去首尾空白；超过 1500 字截断。null/空 → ""。</summary>
    public static string NormalizeForSpeech(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "，");
        s = Regex.Replace(s, @"\s+", " "); // 连续空白（含制表符、全角空格）合并为一个空格
        s = s.Trim();
        return s.Length > MaxSpeakLength ? s[..MaxSpeakLength] : s;
    }

    /// <summary>文本里中日韩文字占字母类字符 30% 及以上 → true（用于决定是否优先用中文语音）。</summary>
    public static bool IsCjkDominant(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int cjk = 0, letters = 0;
        foreach (var ch in text)
        {
            if (!char.IsLetter(ch)) continue;
            letters++;
            if (IsCjkChar(ch)) cjk++;
        }
        return letters > 0 && cjk * 10 >= letters * 3; // 等价 cjk/letters ≥ 0.3，避免浮点
    }

    /// <summary>从语音列表里选中文语音的 Id：优先 Language 含 "804"(zh-CN)，其次 "404"/"C04"/"1004"；没有中文语音或文本不以中日韩为主 → ""。</summary>
    public static string PickAutoVoiceId(string text, IReadOnlyList<SpeechVoice> voices)
    {
        if (voices == null || voices.Count == 0) return "";
        if (!IsCjkDominant(text)) return "";
        // 依次尝试 简中(804)/繁中(404)/粤语香港(C04)/新加坡中文(1004)
        foreach (var code in new[] { "804", "404", "C04", "1004" })
        {
            foreach (var v in voices)
            {
                if (v.Language.Contains(code, StringComparison.OrdinalIgnoreCase))
                    return v.Id;
            }
        }
        return "";
    }

    /// <summary>是否中日韩字符（汉字/假名/谚文）。</summary>
    private static bool IsCjkChar(char ch) =>
        (ch >= 0x4E00 && ch <= 0x9FFF)    // CJK 统一表意文字
        || (ch >= 0x3400 && ch <= 0x4DBF) // 扩展 A
        || (ch >= 0x3040 && ch <= 0x30FF) // 平假名/片假名
        || (ch >= 0xAC00 && ch <= 0xD7AF) // 谚文音节
        || (ch >= 0x1100 && ch <= 0x11FF); // 谚文字母
}
