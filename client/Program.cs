using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WebLight;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            var context = new LightContext();
            // 带 --settings 启动时直接弹出设置窗口，方便从快捷方式改键。
            if (Array.Exists(args, a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
                context.OpenSettingsDelayed();
            Application.Run(context);
        }
        catch (Exception ex)
        {
            // 构造函数里抛异常时代码跑在消息循环之外，WinForms 不会弹窗，只剩系统事件日志。
            // 先落盘再上抛，至少 weblight.log 里能看到原因。
            Diag.Log($"程序异常退出: {ex}");
            throw;
        }
    }
}

internal enum LightState
{
    Unknown,
    On,
    Off
}

/// <summary>诊断输出：只在调试器里可见，不写文件（Release 下调用被编译器移除）。</summary>
internal static class Diag
{
    [Conditional("DEBUG")]
    public static void Log(string message) =>
        System.Diagnostics.Debug.WriteLine($"[WebLight] {message}");
}

/// <summary>
/// 配置：config_v2.ini 两行 = 键码列表（逗号分隔） / 服务器地址。
/// 键码是一组虚拟键，集合相等即触发，所以 End+PageDown、Ctrl+Alt+K 都能表达。
/// 旧版三行（修饰键 / 虚拟键 / 地址）读入时自动转成键列表。
/// </summary>
internal sealed record AppConfig
{
    public string BaseUrl { get; set; } = "http://192.168.1.11";

    private List<uint> _keys = [NativeMethods.VkCtrl, NativeMethods.VkF12];

    public List<uint> Keys
    {
        get => _keys;
        set => _keys = value is { Count: > 0 } ? value : [NativeMethods.VkCtrl, NativeMethods.VkF12];
    }

    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config_v2.ini");

    public static AppConfig Load()
    {
        var config = new AppConfig();
        try
        {
            if (!File.Exists(ConfigPath)) return config;

            var lines = File.ReadAllLines(ConfigPath).Select(l => l.Trim()).ToArray();
            if (lines.Length == 0) return config;

            // 旧格式的判定：第二行不是 URL。新格式第二行必然是地址。
            var secondIsUrl = lines.Length >= 2 && lines[1].Contains("://", StringComparison.Ordinal);
            if (!secondIsUrl && lines.Length >= 2 &&
                uint.TryParse(lines[0], out var modifiers) &&
                uint.TryParse(lines[1], out var virtualKey))
            {
                var keys = new List<uint>(5);
                if ((modifiers & NativeMethods.ModCtrl) != 0) keys.Add(NativeMethods.VkCtrl);
                if ((modifiers & NativeMethods.ModAlt) != 0) keys.Add(NativeMethods.VkMenu);
                if ((modifiers & NativeMethods.ModShift) != 0) keys.Add(NativeMethods.VkShift);
                if ((modifiers & NativeMethods.ModWin) != 0) keys.Add(NativeMethods.VkLWin);
                keys.Add(virtualKey);
                config.Keys = keys;
                if (lines.Length >= 3 && !string.IsNullOrWhiteSpace(lines[2]))
                    config.BaseUrl = lines[2];
                return config;
            }

            var parsed = lines[0]
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => uint.TryParse(s, out var v) ? v : 0)
                .Where(v => v != 0)
                .ToList();
            if (parsed.Count > 0) config.Keys = parsed;
            if (lines.Length >= 2 && !string.IsNullOrWhiteSpace(lines[1]))
                config.BaseUrl = lines[1];
        }
        catch
        {
            // 配置读不出来就用默认值，不影响启动
        }
        return config;
    }

    public void Save()
    {
        try
        {
            File.WriteAllLines(ConfigPath, [string.Join(',', _keys), BaseUrl]);
        }
        catch
        {
            // 写失败只能静默，下次启动仍读旧配置
        }
    }
}

internal static class NativeMethods
{
    // 仅旧配置迁移时使用：把修饰键位掩码还原成具体虚拟键
    public const uint ModAlt = 0x0001;
    public const uint ModCtrl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    public const uint VkShift = 0x10;
    public const uint VkCtrl = 0x11;
    public const uint VkMenu = 0x12;
    public const uint VkEscape = 0x1B;
    public const uint VkLWin = 0x5B;
    public const uint VkRWin = 0x5C;
    public const uint VkF12 = 0x7B;

    public const int WhKeyboardLl = 13;
    public const int WmKeyDown = 0x0100;
    public const int WmKeyUp = 0x0101;
    public const int WmSysKeyDown = 0x0104;
    public const int WmSysKeyUp = 0x0105;

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(
        int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetKeyNameText(int lParam, StringBuilder lpString, int nSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);
}

/// <summary>
/// 键码归一化。物理键盘和 SendInput 报告修饰键时带左右区分（左 Ctrl=0xA2、右 Ctrl=0xA3），
/// 而旧配置和常规写法是通用码（Ctrl=0x11）。不归一化会导致：
/// 录了左 Ctrl 换右手就不灵；旧三行配置升级后热键直接失效。
/// </summary>
internal static class KeyCode
{
    public static uint Normalize(uint vk) => vk switch
    {
        0xA0 or 0xA1 => 0x10,       // 左/右 Shift → Shift
        0xA2 or 0xA3 => 0x11,       // 左/右 Ctrl  → Ctrl
        0xA4 or 0xA5 => 0x12,       // 左/右 Alt   → Alt
        NativeMethods.VkLWin or NativeMethods.VkRWin => NativeMethods.VkLWin, // 左/右 Win → Win
        _ => vk
    };
}

/// <summary>
/// 全局热键监听。常驻低级键盘钩子维护「当前按下的键集合」，
/// 集合与配置完全一致（顺序无关）时触发。
/// 之所以不用 RegisterHotKey：它只认「修饰键 + 单个主键」，
/// 无法表达 End+PageDown 这类多键组合；且被占用的组合会直接注册失败。
/// </summary>
internal sealed class GlobalHotkey : IDisposable
{
    private readonly Action _onTrigger;
    private readonly HashSet<uint> _down = new();

    private NativeMethods.LowLevelKeyboardProc? _callback;
    private HashSet<uint> _expected = new();
    private IntPtr _hook;
    private bool _held;

    public GlobalHotkey(Action onTrigger) => _onTrigger = onTrigger;

    public bool Installed => _hook != IntPtr.Zero;

    public bool Install(IReadOnlyList<uint> keys)
    {
        if (keys.Count == 0) return false;

        _expected = new HashSet<uint>(keys.Select(KeyCode.Normalize));
        _down.Clear();
        _held = false;

        _callback ??= OnKey;
        if (_hook == IntPtr.Zero)
        {
            // 单文件发布时 GetModuleHandle(null) 拿到的是 apphost，不含托管代码；
            // 进程内低级钩子用 IntPtr.Zero 才是正确写法，失败再退回模块句柄。
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WhKeyboardLl, _callback, IntPtr.Zero, 0);
            if (_hook == IntPtr.Zero)
                _hook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WhKeyboardLl, _callback, NativeMethods.GetModuleHandle(null), 0);
        }

        return _hook != IntPtr.Zero;
    }

    private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);

        var message = wParam.ToInt32();
        var vk = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode 在偏移 0

        if (message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
        {
            _down.Add(KeyCode.Normalize(vk));
            if (!_held && _down.SetEquals(_expected))
            {
                _held = true;
                _onTrigger();
                return (IntPtr)1; // 只吞触发这一下，其余按键照常传给前台
            }
        }
        else if (message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp)
        {
            _down.Remove(KeyCode.Normalize(vk));
            if (!_down.SetEquals(_expected)) _held = false;
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>
/// 组合键录制：按下什么就收什么，顺序不限、个数不限，停手约 1 秒自动完成。
/// KeyDown 与 KeyUp 都会重置计时，所以「按住不放」和「依次点按」两种习惯都能录。
/// 录制期间吞掉所有按键，避免漏到设置窗口或页面里；Esc 取消。
/// </summary>
internal sealed class HotkeyRecorder : IDisposable
{
    private const int SettleMilliseconds = 900;

    private readonly NativeMethods.LowLevelKeyboardProc _callback;
    private readonly List<uint> _pressed = new();

    private System.Windows.Forms.Timer? _timer;
    private IntPtr _hook;
    private bool _capturing;

    // 保持委托存活，否则会被 GC 回收导致回调野指针
    public HotkeyRecorder() => _callback = OnKey;

    public event Action<List<uint>>? Captured;
    public event Action? Cancelled;

    public bool Active => _capturing;

    /// <summary>开始录制，返回钩子是否安装成功。</summary>
    public bool Begin()
    {
        if (_capturing) return _hook != IntPtr.Zero;

        _capturing = true;
        _pressed.Clear();

        if (_hook == IntPtr.Zero)
        {
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WhKeyboardLl, _callback, IntPtr.Zero, 0);
            if (_hook == IntPtr.Zero)
                _hook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WhKeyboardLl, _callback, NativeMethods.GetModuleHandle(null), 0);
        }

        return _hook != IntPtr.Zero;
    }

    public void Abort()
    {
        if (!_capturing) return;
        _capturing = false;
        StopTimer();
        DetachHook();
        Cancelled?.Invoke();
    }

    private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);

        var message = wParam.ToInt32();
        var vk = (uint)Marshal.ReadInt32(lParam);

        if (message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
        {
            if (vk == NativeMethods.VkEscape)
            {
                Abort();
                return (IntPtr)1;
            }

            var pressed = KeyCode.Normalize(vk);
            if (!_pressed.Contains(pressed)) _pressed.Add(pressed);
            RestartTimer();
            return (IntPtr)1;
        }

        if (message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp)
        {
            RestartTimer();
            return (IntPtr)1;
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    // 停手 900ms 即认为录完；按住时 KeyDown 会自动重复，计时被不断刷新。
    private void RestartTimer()
    {
        if (_timer is null)
        {
            _timer = new System.Windows.Forms.Timer { Interval = SettleMilliseconds };
            _timer.Tick += (_, _) => Finish();
        }
        _timer.Stop();
        _timer.Start();
    }

    private void Finish()
    {
        if (!_capturing) return;

        _capturing = false;
        StopTimer();
        DetachHook();

        if (_pressed.Count > 0)
            Captured?.Invoke(new List<uint>(_pressed));
        else
            Cancelled?.Invoke();
    }

    private void StopTimer() => _timer?.Stop();

    private void DetachHook()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    public void Dispose()
    {
        _capturing = false;
        StopTimer();
        _timer?.Dispose();
        _timer = null;
        DetachHook();
    }
}

internal static class BulbIcon
{
    public static Icon Create(LightState state)
    {
        const int size = 64;
        using var bitmap = new Bitmap(size, size);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);

        var (glow, core, highlight) = state switch
        {
            LightState.On => (
                Color.FromArgb(150, 255, 210, 0),
                Color.FromArgb(255, 255, 240, 100),
                Color.FromArgb(200, 255, 255, 255)),
            LightState.Off => (
                Color.FromArgb(60, 150, 150, 150),
                Color.FromArgb(255, 120, 120, 120),
                Color.FromArgb(100, 180, 180, 180)),
            _ => (
                Color.FromArgb(80, 80, 120, 180),
                Color.FromArgb(255, 80, 110, 160),
                Color.FromArgb(100, 180, 180, 180))
        };

        // 外圈柔光。PathGradientBrush 必须用非空路径构造，空路径 GDI+ 会抛
        // ExternalException(0x8000FFFF) —— 先 AddEllipse 再建刷。
        // 柔光纯属装饰，画不出来也不能拖垮整个托盘程序。
        try
        {
            using var path = new GraphicsPath();
            path.AddEllipse(2, 2, size - 4, size - 4);
            using var brush = new PathGradientBrush(path);
            brush.CenterColor = glow;
            brush.SurroundColors = [Color.Transparent];
            graphics.FillPath(brush, path);
        }
        catch (Exception ex)
        {
            Diag.Log($"绘制图标柔光失败: {ex.Message}");
        }

        // 灯泡主体 + 灯颈
        using (var brush = new SolidBrush(core))
        {
            graphics.FillEllipse(brush, 18, 8, 28, 28);
            graphics.FillPolygon(brush,
            [
                new Point(21, 30), new Point(43, 30),
                new Point(38, 45), new Point(26, 45)
            ]);
        }

        using (var brush = new SolidBrush(highlight))
            graphics.FillEllipse(brush, 23, 13, 8, 8);

        // 灯座
        using var baseBrush = new SolidBrush(Color.FromArgb(255, 60, 60, 60));
        graphics.FillRectangle(baseBrush, 25, 45, 14, 4);
        graphics.FillRectangle(baseBrush, 27, 50, 10, 4);
        graphics.FillRectangle(baseBrush, 29, 55, 6, 3);

        var handle = bitmap.GetHicon();
        var icon = Icon.FromHandle(handle);
        var clone = (Icon)icon.Clone();
        NativeMethods.DestroyIcon(handle);
        return clone;
    }
}

/// <summary>
/// 一条 WebSocket 长连接。断线自动重连；发送用信号量串行化，
/// 避免热键连击时并发写同一帧边界。
/// </summary>
internal sealed class WsChannel : IDisposable
{
    private readonly string _url;
    private readonly Action<string> _onStatus;
    private readonly Action<bool> _onConnection;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _socket;
    private volatile bool _disposed;

    public WsChannel(string url, Action<string> onStatus, Action<bool> onConnection)
    {
        _url = url;
        _onStatus = onStatus;
        _onConnection = onConnection;
    }

    public void Start() => _ = RunAsync();

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            // ClientWebSocket 不可复用：每次重连都创建新实例。
            var ws = new ClientWebSocket();
            _socket = ws;
            var connected = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await ws.ConnectAsync(new Uri(_url), timeout.Token);
                connected = true;
                _onConnection(true);

                var buffer = new byte[256];
                var text = new StringBuilder();
                while (!_cts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                        }
                        catch
                        {
                            // 关闭握手失败无需处理，外层会重建连接
                        }
                        break;
                    }
                    text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (result.EndOfMessage)
                    {
                        _onStatus(text.ToString().Trim());
                        text.Clear();
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Diag.Log($"WebSocket 中断 {_url}: {ex.Message}");
            }
            finally
            {
                // 主动销毁时计数由 RestartChannels 统一清零，忽略迟到的断连回调
                if (connected && !_disposed) _onConnection(false);
                if (ReferenceEquals(_socket, ws)) _socket = null;
                ws.Dispose();
            }

            if (_cts.IsCancellationRequested) break;
            try
            {
                await Task.Delay(2000, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        Diag.Log($"WebSocket 监听已停止: {_url}");
    }

    public async Task<bool> SendAsync(string payload)
    {
        var ws = _socket;
        if (ws is null || ws.State != WebSocketState.Open) return false;

        var bytes = Encoding.ASCII.GetBytes(payload);
        await _sendLock.WaitAsync(_cts.Token);
        try
        {
            if (ws.State != WebSocketState.Open) return false;
            await ws.SendAsync(
                new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts.Token);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log($"WebSocket 发送失败: {ex.Message}");
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _cts.Cancel();
        _socket?.Dispose();
        _cts.Dispose();
        _sendLock.Dispose();
    }
}

internal sealed class LightContext : ApplicationContext
{
    private const int ChannelCount = 3; // 三条独立 TCP，任一到达即可控制

    private readonly AppConfig _config;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly GlobalHotkey _hotkey;
    private readonly List<WsChannel> _channels = new();

    private string _baseUrl;
    private string _wsUrl;
    private LightState _state = LightState.Unknown;
    private int _connectedCount;
    private long _lastSeq;

    // 当前实际生效的键集合（安装失败时保留旧值）
    private List<uint> _activeKeys;
    private bool _hotkeyInstalled;

    public LightContext()
    {
        _config = AppConfig.Load();
        _baseUrl = NormalizeUrl(_config.BaseUrl);
        _wsUrl = WebSocketUrl(_baseUrl);

        _menu = new ContextMenuStrip();
        _toggleItem = new ToolStripMenuItem("开启灯光", null, (_, _) => ToggleLight());
        _menu.Items.Add(_toggleItem);
        _settingsItem = new ToolStripMenuItem("设置…", null, (_, _) => ShowSettings());
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => ExitApp());

        _trayIcon = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = _menu
        };
        _trayIcon.MouseDoubleClick += (_, _) => ToggleLight();

        _hotkey = new GlobalHotkey(OnHotkeyPressed);
        _activeKeys = new List<uint>(_config.Keys);
        _hotkeyInstalled = _hotkey.Install(_activeKeys);
        UpdateToggleText();
        UpdateSettingsText();
        SetTrayUi(LightState.Unknown);

        RestartChannels();
        Diag.Log($"客户端启动：{_baseUrl} → {_wsUrl}，快捷键 {FormatHotkey(_activeKeys)}");
    }

    // 菜单里直接显示当前生效的快捷键，用户不必打开设置就能确认热键状态。
    private void UpdateSettingsText() =>
        _settingsItem.Text = $"设置…（当前 {FormatHotkey(_activeKeys)}）";

    public void OnHotkeyPressed() => ToggleLight();

    /// <summary>消息循环启动后再弹设置，避免在构造函数里 ShowDialog 卡死启动流程。</summary>
    public void OpenSettingsDelayed()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            ShowSettings();
        };
        timer.Start();
    }

    private static string NormalizeUrl(string url) =>
        string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1" : url.Trim().TrimEnd('/');

    // http(s)://host[:port][/prefix] → ws(s)://host:port/prefix/ws
    // BaseUrl 带 /light 前缀时自动得到 /light/ws，兼容 Nginx 反代。
    private static string WebSocketUrl(string baseUrl)
    {
        var uri = new Uri(baseUrl);
        var scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var prefix = uri.AbsolutePath.TrimEnd('/');
        return $"{scheme}://{uri.Host}:{uri.Port}{prefix}/ws";
    }

    private void RestartChannels()
    {
        foreach (var channel in _channels) channel.Dispose();
        _channels.Clear();
        Interlocked.Exchange(ref _connectedCount, 0);

        for (var i = 0; i < ChannelCount; i++)
        {
            var channel = new WsChannel(
                _wsUrl,
                status => ApplyStatus(status),
                up =>
                {
                    var count = up
                        ? Interlocked.Increment(ref _connectedCount)
                        : Interlocked.Decrement(ref _connectedCount);
                    // 旧连接在重连回调里可能晚于计数清零，夹一下防止负数
                    if (count < 0) Interlocked.Exchange(ref _connectedCount, 0);
                    if (count <= 0) SetTrayUi(LightState.Unknown);
                });
            _channels.Add(channel);
            channel.Start();
        }
    }

    /// <summary>安装热键；失败时把旧键集合装回去，避免热键失效到下次重启。</summary>
    private bool TryInstallHotkey(List<uint> keys)
    {
        if (_hotkey.Install(keys))
        {
            _activeKeys = new List<uint>(keys);
            _hotkeyInstalled = true;
            Diag.Log($"快捷键已生效：{FormatHotkey(keys)}");
            return true;
        }

        _hotkeyInstalled = false;
        if (_activeKeys.Count > 0 && !_activeKeys.SequenceEqual(keys))
        {
            _hotkeyInstalled = _hotkey.Install(_activeKeys);
            Diag.Log($"快捷键 {FormatHotkey(keys)} 不可用，已恢复 {FormatHotkey(_activeKeys)}");
        }
        else
        {
            Diag.Log($"快捷键不可用：{FormatHotkey(keys)}");
        }
        return false;
    }

    private static string FormatHotkey(IEnumerable<uint> keys) =>
        string.Join("+", keys.Select(KeyName).Select(n => n.Replace(" ", string.Empty)));

    // (Keys)vk.ToString() 会把数字键显示成 "D1"、符号键显示成 "OemTilde"，
    // 这里按系统本地化名称取，取不到再回退。
    private static string KeyName(uint virtualKey)
    {
        if (virtualKey == 0) return "无";

        var scan = NativeMethods.MapVirtualKey(virtualKey, 0);
        if (scan == 0) return ((Keys)virtualKey).ToString();

        var lParam = (int)(scan << 16);
        if (IsExtendedKey(virtualKey)) lParam |= 1 << 24;

        var buffer = new StringBuilder(32);
        return NativeMethods.GetKeyNameText(lParam, buffer, buffer.Capacity) > 0
            ? buffer.ToString()
            : ((Keys)virtualKey).ToString();
    }

    private static bool IsExtendedKey(uint virtualKey) => virtualKey switch
    {
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 => true, // PgUp PgDn End Home 方向键
        0x2D or 0x2E => true, // Insert Delete
        0x6F or 0x90 => true, // 小键盘 / NumLock
        0x5B or 0x5C or 0x5D => true, // Win 键与应用键
        0xA3 or 0xA5 => true, // 右 Ctrl 与右 Alt
        _ => false
    };

    private void UpdateToggleText() =>
        _toggleItem.Text = _state == LightState.On ? "关闭灯光" : "开启灯光";

    private void SetTrayUi(LightState state)
    {
        if (_menu.InvokeRequired)
        {
            _menu.BeginInvoke(new Action(() => SetTrayUi(state)));
            return;
        }

        _state = state;
        _trayIcon.Icon?.Dispose();
        _trayIcon.Icon = BulbIcon.Create(state);
        _trayIcon.Text = state switch
        {
            LightState.On => "WebLight：已开启",
            LightState.Off => "WebLight：已关闭",
            _ => "WebLight：连接断开"
        };
        UpdateToggleText();
    }

    private void ApplyStatus(string status)
    {
        switch (status)
        {
            case "on":
                SetTrayUi(LightState.On);
                break;
            case "off":
                SetTrayUi(LightState.Off);
                break;
            default:
                Diag.Log($"收到未知状态：{status}");
                break;
        }
    }

    private async void ToggleLight()
    {
        var target = _state == LightState.On ? LightState.Off : LightState.On;
        var command = target == LightState.On ? "on" : "off";
        SetTrayUi(target); // 乐观 UI，服务端状态会回正

        // 毫秒时间戳做 seq：跨客户端重启单调递增，避免被服务端当旧包丢弃。
        var tick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var seq = Math.Max(tick, Interlocked.Increment(ref _lastSeq));
        _lastSeq = seq;
        var payload = $"{seq}:{command}";

        // 三条长连接各发一次：单条 TCP 丢包要等重传，三条同时丢的概率极低。
        // 服务端按 seq 去重，只执行一次。
        var sent = false;
        foreach (var channel in _channels)
        {
            try
            {
                if (await channel.SendAsync(payload)) sent = true;
            }
            catch (Exception ex)
            {
                Diag.Log($"控制指令发送失败: {ex.Message}");
            }
        }

        if (sent)
            Diag.Log($"WebSocket 控制已连发：{command} (seq={seq})");
        else
        {
            Diag.Log("所有 WebSocket 连接均不可用，指令未送达");
            SetTrayUi(LightState.Unknown);
        }
    }

    private void ShowSettings()
    {
        using var form = new Form
        {
            Text = "WebLight 设置",
            Size = new Size(390, 240),
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };

        var urlLabel = new Label
        {
            Text = "服务器地址（含 http://）",
            Location = new Point(16, 18),
            AutoSize = true
        };
        var urlBox = new TextBox
        {
            Text = _config.BaseUrl,
            Location = new Point(16, 40),
            Size = new Size(340, 25)
        };

        var keyLabel = new Label
        {
            Text = $"快捷键：{FormatHotkey(_config.Keys)}",
            Location = new Point(16, 82),
            AutoSize = true
        };
        var keyButton = new Button
        {
            Text = "点此录制：依次按下要用的键",
            Location = new Point(16, 106),
            Size = new Size(340, 32)
        };

        var saveButton = new Button
        {
            Text = "保存",
            DialogResult = DialogResult.OK,
            Location = new Point(196, 162),
            Size = new Size(76, 28)
        };
        var cancelButton = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(280, 162),
            Size = new Size(76, 28)
        };

        var newKeys = new List<uint>(_config.Keys);
        using var recorder = new HotkeyRecorder();

        // 录制期间摘掉 Enter/Esc 的默认行为，否则按键会被对话框先消费掉。
        void BeginCapture()
        {
            if (recorder.Active) return;
            form.CancelButton = null;
            form.AcceptButton = null;
            keyButton.Text = "录制中：依次按下要用的键（停手自动完成，Esc 取消）";
            keyLabel.Text = "快捷键：录制中…";
            if (!recorder.Begin())
                keyLabel.Text = "快捷键：录制失败（无法安装键盘钩子）";
        }

        void EndCapture()
        {
            form.CancelButton = cancelButton;
            form.AcceptButton = saveButton;
            keyButton.Text = "点此重新录制";
        }

        keyButton.Click += (_, _) => BeginCapture();

        recorder.Captured += keys =>
        {
            newKeys = keys;
            Diag.Log($"录制到组合键：{string.Join(',', keys)} → {FormatHotkey(keys)}");
            EndCapture();
            keyLabel.Text = $"快捷键：{FormatHotkey(keys)}";
        };

        recorder.Cancelled += () =>
        {
            EndCapture();
            keyLabel.Text = $"快捷键：{FormatHotkey(newKeys)}";
        };

        form.Controls.AddRange([urlLabel, urlBox, keyLabel, keyButton, saveButton, cancelButton]);
        form.AcceptButton = saveButton;
        form.CancelButton = cancelButton;

        if (form.ShowDialog() != DialogResult.OK) return;

        var candidateUrl = string.IsNullOrWhiteSpace(urlBox.Text)
            ? _config.BaseUrl
            : urlBox.Text.Trim().TrimEnd('/');
        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("服务器地址必须是合法的 http(s) URL，例如 http://192.168.1.11",
                "地址无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (newKeys.Count == 0)
        {
            MessageBox.Show("还没有录制快捷键。", "快捷键为空",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // 单个字母/数字/符号键会和日常打字冲突（每敲一下就开关灯）。
        // 多键组合不限；单键只接受 F1~F24。
        if (newKeys.Count == 1 && !IsFunctionKey(newKeys[0]))
        {
            MessageBox.Show("单个字母、数字或符号键会和打字冲突。\n请再按一个键组成组合（例如 End+PageDown），或改用 F1~F24。",
                "组合键不合法", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!newKeys.SequenceEqual(_activeKeys) && !TryInstallHotkey(newKeys))
        {
            MessageBox.Show(
                $"快捷键 {FormatHotkey(newKeys)} 无法安装，已保留 {FormatHotkey(_activeKeys)}。",
                "警告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _config.Keys = newKeys;
        _config.BaseUrl = candidateUrl;
        _baseUrl = candidateUrl;
        _wsUrl = WebSocketUrl(candidateUrl);
        _config.Save();
        RestartChannels();
        UpdateSettingsText();
        Diag.Log($"配置已更新：{_baseUrl} → {_wsUrl}，快捷键 {FormatHotkey(_activeKeys)}");
    }

    // F1~F24：无修饰键也能安全作为热键
    private static bool IsFunctionKey(uint virtualKey) => virtualKey is >= 0x70 and <= 0x87;

    private void ExitApp()
    {
        foreach (var channel in _channels) channel.Dispose();
        _channels.Clear();

        _hotkey.Dispose();

        _trayIcon.Visible = false;
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
        _menu.Dispose();

        Application.Exit();
    }
}
