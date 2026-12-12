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
            Logger.Warn($"程序异常退出: {ex}");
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

/// <summary>极简文件日志，失败时静默降级（日志本身不应影响主流程）。</summary>
internal static class Logger
{
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "weblight.log");
    private static readonly object Sync = new();

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                File.AppendAllText(
                    LogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志写入失败无处可报，刻意留空
        }
    }
}

/// <summary>配置：config_v2.ini 前三行 = 修饰键 / 虚拟键 / 服务器地址（兼容旧四行格式）。</summary>
internal sealed record AppConfig
{
    public string BaseUrl { get; set; } = "http://192.168.1.11";
    public uint Modifiers { get; set; } = NativeMethods.ModCtrl;
    public uint VirtualKey { get; set; } = NativeMethods.VkF12;

    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config_v2.ini");

    public static AppConfig Load()
    {
        var config = new AppConfig();
        try
        {
            if (!File.Exists(ConfigPath)) return config;

            var lines = File.ReadAllLines(ConfigPath);
            if (lines.Length >= 2 &&
                uint.TryParse(lines[0].Trim(), out var modifiers) &&
                uint.TryParse(lines[1].Trim(), out var virtualKey))
            {
                config.Modifiers = modifiers;
                config.VirtualKey = virtualKey;
            }

            // 第三行是服务器地址；旧版本第四行是 UDP 端口，已废弃并忽略。
            if (lines.Length >= 3 && !string.IsNullOrWhiteSpace(lines[2]))
                config.BaseUrl = lines[2].Trim();
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取配置失败: {ex.Message}");
        }
        return config;
    }

    public void Save()
    {
        try
        {
            File.WriteAllLines(ConfigPath,
                [Modifiers.ToString(), VirtualKey.ToString(), BaseUrl]);
        }
        catch (Exception ex)
        {
            Logger.Warn($"保存配置失败: {ex.Message}");
        }
    }
}

internal static class NativeMethods
{
    public const int HotkeyId = 1;
    public const uint ModAlt = 0x0001;
    public const uint ModCtrl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    // 按住不放时不重复触发；只用于注册，不写进配置
    public const uint ModNoRepeat = 0x4000;
    public const uint VkF12 = 0x7B;

    public const int WmHotkey = 0x0312;
    public const int WhKeyboardLl = 13;
    public const int WmKeyDown = 0x0100;
    public const int WmKeyUp = 0x0101;
    public const int WmSysKeyDown = 0x0104;
    public const int WmSysKeyUp = 0x0105;

    public const uint VkShift = 0x10;
    public const uint VkCtrl = 0x11;
    public const uint VkMenu = 0x12;
    public const uint VkLWin = 0x5B;
    public const uint VkRWin = 0x5C;

    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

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
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetKeyNameText(int lParam, StringBuilder lpString, int nSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);
}

/// <summary>
/// 修饰键状态机。低级键盘钩子里 <c>GetAsyncKeyState</c> 对「刚按下的修饰键」有竞态：
/// 回调触发时异步键状态可能还没更新，返回 0，于是 Ctrl+K 只录到 K。
/// 这里自己按 KeyDown/KeyUp 维护，钩子与热键匹配共用。
/// </summary>
internal sealed class ModifierTracker
{
    private bool _ctrl;
    private bool _alt;
    private bool _shift;
    private bool _win;

    public uint Value =>
        (_ctrl ? NativeMethods.ModCtrl : 0) |
        (_alt ? NativeMethods.ModAlt : 0) |
        (_shift ? NativeMethods.ModShift : 0) |
        (_win ? NativeMethods.ModWin : 0);

    public void Track(uint vk, bool down)
    {
        switch (vk)
        {
            case 0x11u or 0xA2u or 0xA3u: _ctrl = down; break;
            case 0x12u or 0xA4u or 0xA5u: _alt = down; break;
            case 0x10u or 0xA0u or 0xA1u: _shift = down; break;
            case NativeMethods.VkLWin or NativeMethods.VkRWin: _win = down; break;
        }
    }

    public void Reset() => _ctrl = _alt = _shift = _win = false;

    /// <summary>安装钩子前用系统状态打底（此时不在钩子回调里，GetAsyncKeyState 可靠）。</summary>
    public void Seed()
    {
        _ctrl = HotkeyWindow.Down(NativeMethods.VkCtrl);
        _alt = HotkeyWindow.Down(NativeMethods.VkMenu);
        _shift = HotkeyWindow.Down(NativeMethods.VkShift);
        _win = HotkeyWindow.Down(NativeMethods.VkLWin) || HotkeyWindow.Down(NativeMethods.VkRWin);
    }
}

/// <summary>
/// 全局热键宿主。两条路径：
/// 1) <c>RegisterHotKey</c>：系统级注册，零副作用，Ctrl/Alt/Shift/Win + 任意键都能直接工作；
/// 2) 注册失败时（组合被别的程序占用、或 Windows 不认可该组合）回退到常驻低级键盘钩子，
///    自己比对「修饰键集合 + 主键」，命中即触发并吞掉按键。
/// 回退路径的意义：Win 组合、被占用的组合在此之前只能报「快捷键被占用」，用户无从设置。
/// </summary>
internal sealed class HotkeyWindow : NativeWindow
{
    private readonly LightContext _context;

    private NativeMethods.LowLevelKeyboardProc? _callback;
    private IntPtr _hook;
    private readonly ModifierTracker _tracker = new();

    private uint _modifiers;
    private uint _virtualKey;
    private bool _held; // 钩子路径下防止按住不放连续触发

    public HotkeyWindow(LightContext context)
    {
        _context = context;
        CreateHandle(new CreateParams());
    }

    /// <summary>当前是否走钩子回退路径（用于日志与提示）。</summary>
    public bool ViaHook { get; private set; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WmHotkey && m.WParam.ToInt32() == NativeMethods.HotkeyId)
            _context.OnHotkeyPressed();
        base.WndProc(ref m);
    }

    /// <summary>注册组合键；返回是否可用。旧的注册会先被撤销。</summary>
    public bool Register(uint modifiers, uint virtualKey)
    {
        Release();

        if (virtualKey == 0 || IsModifierKey(virtualKey))
            return false;

        _modifiers = modifiers;
        _virtualKey = virtualKey;

        if (NativeMethods.RegisterHotKey(Handle, NativeMethods.HotkeyId,
                modifiers | NativeMethods.ModNoRepeat, virtualKey))
        {
            ViaHook = false;
            return true;
        }

        // 系统注册被拒：改用钩子精确匹配，组合仍可生效。
        // 单文件发布时 GetModuleHandle(null) 拿到的是 apphost，不含托管代码，
        // 钩子会装不上；低级钩子在本进程内用 IntPtr.Zero 即可。
        _callback ??= OnKey;
        _tracker.Reset();
        _tracker.Seed();
        _hook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WhKeyboardLl, _callback, IntPtr.Zero, 0);
        if (_hook == IntPtr.Zero)
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WhKeyboardLl, _callback, NativeMethods.GetModuleHandle(null), 0);

        ViaHook = _hook != IntPtr.Zero;
        return ViaHook;
    }

    public void Release()
    {
        NativeMethods.UnregisterHotKey(Handle, NativeMethods.HotkeyId);
        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        _held = false;
    }

    private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);

        var message = wParam.ToInt32();
        var vk = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode 在偏移 0

        if (message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
        {
            _tracker.Track(vk, true);
            // 修饰键集合必须与配置完全一致，避免 Ctrl+K 把 Ctrl+Shift+K 也吃掉。
            if (vk == _virtualKey && !_held && _tracker.Value == _modifiers)
            {
                _held = true;
                _context.OnHotkeyPressed();
                return (IntPtr)1; // 吞掉，避免组合键继续传给前台窗口
            }
        }
        else if (message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp)
        {
            _tracker.Track(vk, false);
            if (vk == _virtualKey) _held = false;
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    internal static bool Down(uint vk) => (NativeMethods.GetAsyncKeyState((int)vk) & 0x8000) != 0;

    internal static bool IsModifierKey(uint vk) => vk is
        NativeMethods.VkShift or NativeMethods.VkCtrl or NativeMethods.VkMenu or
        0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or
        NativeMethods.VkLWin or NativeMethods.VkRWin;

    public void DisposeHotkey()
    {
        Release();
        DestroyHandle();
    }
}

/// <summary>
/// 组合键录制器。用低级键盘钩子而不是 WinForms 的 KeyDown：
/// KeyDown 收不到 Win 键（被系统截走），也无法区分左右修饰键。
/// 只在设置窗口打开期间安装，捕获到第一个非修饰键即卸载。
/// </summary>
internal sealed class HotkeyRecorder : IDisposable
{
    private const uint VkEscape = 0x1B;

    private readonly NativeMethods.LowLevelKeyboardProc _callback;
    private readonly ModifierTracker _tracker = new();
    private IntPtr _hook;
    private bool _capturing;

    // 保持委托存活，否则会被 GC 回收导致回调野指针
    public HotkeyRecorder() => _callback = OnKey;

    public event Action<uint, uint>? Captured;
    public event Action? Cancelled;

    /// <summary>是否正在等待用户按键（与钩子是否可用无关）。</summary>
    public bool Active => _capturing;

    /// <summary>钩子是否可用；不可用时用窗体 KeyDown 兜底（录不到 Win 组合）。</summary>
    public bool HookAvailable => _hook != IntPtr.Zero;

    /// <summary>开始录制，返回钩子是否安装成功。</summary>
    public bool Begin()
    {
        _capturing = true;
        _tracker.Reset();
        _tracker.Seed();

        if (_hook == IntPtr.Zero)
        {
            // 单文件发布时 GetModuleHandle(null) 是 apphost，不含托管代码，钩子装不上；
            // 进程内低级钩子用 IntPtr.Zero 才是正确写法，失败再退回模块句柄。
            _hook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WhKeyboardLl, _callback, IntPtr.Zero, 0);
            if (_hook == IntPtr.Zero)
                _hook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WhKeyboardLl, _callback, NativeMethods.GetModuleHandle(null), 0);
        }

        if (_hook == IntPtr.Zero)
            Logger.Warn("键盘钩子安装失败：可录 Ctrl/Alt/Shift 组合，Win 组合与系统级按键录不到");

        return _hook != IntPtr.Zero;
    }

    /// <summary>
    /// 处理一次按键。钩子回调和窗体 KeyDown 共用同一条判定逻辑，谁先拿到谁生效。
    /// 返回 true 表示按键已被录制流程消费，调用方应吞掉它。
    /// </summary>
    public bool TryCapture(uint virtualKey, uint modifiers)
    {
        if (!_capturing) return false;

        if (virtualKey == VkEscape)
        {
            Abort();
            return true;
        }

        // 只按了修饰键不算组合，继续等主键。
        if (HotkeyWindow.IsModifierKey(virtualKey)) return false;

        _capturing = false;
        DetachHook();
        Captured?.Invoke(modifiers, virtualKey);
        return true;
    }

    public void Abort()
    {
        _capturing = false;
        DetachHook();
        Cancelled?.Invoke();
    }

    private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);

        var message = wParam.ToInt32();
        var vk = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode 位于偏移 0

        if (message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown)
        {
            _tracker.Track(vk, true);
            if (TryCapture(vk, _tracker.Value))
                return (IntPtr)1; // 吞掉，别让按键漏到下面的窗口
        }
        else if (message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp)
        {
            _tracker.Track(vk, false);
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void DetachHook()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    public void Dispose() => DetachHook();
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
            Logger.Warn($"绘制图标柔光失败: {ex.Message}");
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
                Logger.Warn($"WebSocket 中断 {_url}: {ex.Message}");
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
        Logger.Info($"WebSocket 监听已停止: {_url}");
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
            Logger.Warn($"WebSocket 发送失败: {ex.Message}");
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
    private readonly HotkeyWindow _hotkeyWindow;
    private readonly List<WsChannel> _channels = new();

    private string _baseUrl;
    private string _wsUrl;
    private LightState _state = LightState.Unknown;
    private int _connectedCount;
    private long _lastSeq;

    // 实际注册成功的组合键：配置里的组合被别的程序占用时，这里记的是仍在生效的那个
    private uint _activeModifiers;
    private uint _activeVirtualKey;
    private bool _hotkeyRegistered;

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

        _hotkeyWindow = new HotkeyWindow(this);
        _activeModifiers = _config.Modifiers;
        _activeVirtualKey = _config.VirtualKey;
        TryRegisterHotkey(_activeModifiers, _activeVirtualKey);
        UpdateToggleText();
        UpdateSettingsText();
        SetTrayUi(LightState.Unknown);

        RestartChannels();
        Logger.Info($"客户端启动：{_baseUrl} → {_wsUrl}，快捷键 {FormatHotkey(_activeModifiers, _activeVirtualKey)}" +
                    (_hotkeyWindow.ViaHook ? "（钩子匹配）" : "（系统注册）"));
    }

    // 菜单里直接显示当前生效的快捷键，用户不必打开设置就能确认热键状态。
    private void UpdateSettingsText() =>
        _settingsItem.Text = $"设置…（当前 {FormatHotkey(_activeModifiers, _activeVirtualKey)}）";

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

    /// <summary>
    /// 注册组合键。失败时把旧组合抢回来——否则会先注销旧的、
    /// 新组合又被占用，热键彻底失效直到重启。
    /// </summary>
    private bool TryRegisterHotkey(uint modifiers, uint virtualKey)
    {
        if (_hotkeyWindow.Register(modifiers, virtualKey))
        {
            _activeModifiers = modifiers;
            _activeVirtualKey = virtualKey;
            _hotkeyRegistered = true;
            Logger.Info($"快捷键已生效：{FormatHotkey(modifiers, virtualKey)}" +
                        (_hotkeyWindow.ViaHook ? "（系统注册被拒，改用钩子匹配）" : "（系统注册）"));
            return true;
        }

        _hotkeyRegistered = false;

        // 新组合不可用：把仍在用的旧组合抢回来，否则热键会失效到下次重启。
        if (_activeVirtualKey != 0 && (_activeModifiers != modifiers || _activeVirtualKey != virtualKey))
        {
            _hotkeyRegistered = _hotkeyWindow.Register(_activeModifiers, _activeVirtualKey);
            Logger.Warn($"快捷键 {FormatHotkey(modifiers, virtualKey)} 不可用，已恢复 {FormatHotkey(_activeModifiers, _activeVirtualKey)}");
        }
        else
        {
            Logger.Warn($"快捷键不可用：{FormatHotkey(modifiers, virtualKey)}");
        }
        return false;
    }

    private static string FormatHotkey(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>(4);
        if ((modifiers & NativeMethods.ModCtrl) != 0) parts.Add("Ctrl");
        if ((modifiers & NativeMethods.ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & NativeMethods.ModShift) != 0) parts.Add("Shift");
        if ((modifiers & NativeMethods.ModWin) != 0) parts.Add("Win");
        parts.Add(KeyName(virtualKey));
        return string.Join('+', parts);
    }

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
                Logger.Warn($"收到未知状态：{status}");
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
                Logger.Warn($"控制指令发送失败: {ex.Message}");
            }
        }

        if (sent)
            Logger.Info($"WebSocket 控制已连发：{command} (seq={seq})");
        else
        {
            Logger.Warn("所有 WebSocket 连接均不可用，指令未送达");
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
            Text = $"快捷键：{FormatHotkey(_config.Modifiers, _config.VirtualKey)}",
            Location = new Point(16, 82),
            AutoSize = true
        };
        var keyButton = new Button
        {
            Text = "点击后按下新组合键",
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

        var newModifiers = _config.Modifiers;
        var newVirtualKey = _config.VirtualKey;
        using var recorder = new HotkeyRecorder();

        // 录制期间按 Esc / Enter 应该是「取消录制」「录下回车」而不是关窗、保存：
        // 这两个键会被 ProcessDialogKey 先于 KeyDown 消费掉，所以录制时临时摘掉对应按钮。
        void BeginCapture()
        {
            if (recorder.Active) return;
            form.CancelButton = null;
            form.AcceptButton = null;
            keyButton.Text = "请按下组合键…（Esc 取消）";
            keyLabel.Text = "快捷键：录制中…";
            if (!recorder.Begin())
                keyLabel.Text = "快捷键：录制中…（Win 组合可能录不到）";
        }

        void EndCapture()
        {
            form.CancelButton = cancelButton;
            form.AcceptButton = saveButton;
            keyButton.Text = "点此重新录制";
        }

        keyButton.Click += (_, _) => BeginCapture();

        // 键盘钩子不可用时的兜底：窗体自己能看到除 Win 键以外的所有按键。
        form.KeyPreview = true;
        form.KeyDown += (_, e) =>
        {
            if (!recorder.Active) return;
            e.SuppressKeyPress = true;

            var modifiers = 0u;
            if (e.Control) modifiers |= NativeMethods.ModCtrl;
            if (e.Alt) modifiers |= NativeMethods.ModAlt;
            if (e.Shift) modifiers |= NativeMethods.ModShift;
            recorder.TryCapture((uint)e.KeyCode, modifiers);
        };

        recorder.Captured += (modifiers, virtualKey) =>
        {
            newModifiers = modifiers;
            newVirtualKey = virtualKey;
            Logger.Info($"录制到组合键：vk=0x{virtualKey:X2} mods=0x{modifiers:X} → {FormatHotkey(modifiers, virtualKey)}");
            EndCapture();
            keyLabel.Text = $"快捷键：{FormatHotkey(modifiers, virtualKey)}";
        };

        recorder.Cancelled += () =>
        {
            EndCapture();
            keyLabel.Text = $"快捷键：{FormatHotkey(newModifiers, newVirtualKey)}";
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

        // 单独一个字母/数字/符号键会和日常打字冲突（每敲一下就开关灯），
        // 无修饰键时只接受 F1~F24。
        if (newModifiers == 0 && !IsFunctionKey(newVirtualKey))
        {
            MessageBox.Show("单独一个字母、数字或符号键会与打字冲突。\n请加上 Ctrl / Alt / Shift / Win，或改用 F1~F24。",
                "组合键不合法", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if ((newModifiers != _activeModifiers || newVirtualKey != _activeVirtualKey) &&
            !TryRegisterHotkey(newModifiers, newVirtualKey))
        {
            MessageBox.Show(
                $"快捷键 {FormatHotkey(newModifiers, newVirtualKey)} 无法注册，已保留 {FormatHotkey(_activeModifiers, _activeVirtualKey)}。",
                "警告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _config.Modifiers = newModifiers;
        _config.VirtualKey = newVirtualKey;
        _config.BaseUrl = candidateUrl;
        _baseUrl = candidateUrl;
        _wsUrl = WebSocketUrl(candidateUrl);
        _config.Save();
        RestartChannels();
        UpdateSettingsText();
        Logger.Info($"配置已更新：{_baseUrl} → {_wsUrl}，快捷键 {FormatHotkey(_activeModifiers, _activeVirtualKey)}");

        if (!_hotkeyRegistered)
        {
            MessageBox.Show($"快捷键 {FormatHotkey(newModifiers, newVirtualKey)} 未能生效，请换一个组合键。",
                "快捷键未生效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else if (_hotkeyWindow.ViaHook)
        {
            MessageBox.Show($"快捷键 {FormatHotkey(newModifiers, newVirtualKey)} 已生效。\n该系统组合未被系统热键受理，已改用键盘钩子匹配，可能对个别以管理员权限运行的窗口无效。",
                "快捷键已生效", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // F1~F24：无修饰键也能安全作为热键
    private static bool IsFunctionKey(uint virtualKey) => virtualKey is >= 0x70 and <= 0x87;

    private void ExitApp()
    {
        foreach (var channel in _channels) channel.Dispose();
        _channels.Clear();

        _hotkeyWindow.DisposeHotkey();

        _trayIcon.Visible = false;
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
        _menu.Dispose();

        Application.Exit();
    }
}
