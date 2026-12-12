using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WebLight;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new LightContext());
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

/// <summary>配置：config_v2.ini 前三行 = 修饰键 / 虚拟键 / 服务器地址，兼容旧两行格式。</summary>
internal sealed record AppConfig
{
    public string BaseUrl { get; set; } = "http://192.168.1.11";
    public uint Modifiers { get; set; } = NativeMethods.ModCtrl;
    public uint VirtualKey { get; set; } = NativeMethods.VkF12;
    public int UdpPort { get; set; } = 9999;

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

            // 第三行是服务器地址；第四行是 UDP 控制端口，老配置缺失时保持默认。
            if (lines.Length >= 3 && !string.IsNullOrWhiteSpace(lines[2]))
                config.BaseUrl = lines[2].Trim();
            if (lines.Length >= 4 && int.TryParse(lines[3].Trim(), out var udpPort) &&
                udpPort is > 0 and < 65536)
                config.UdpPort = udpPort;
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
                [Modifiers.ToString(), VirtualKey.ToString(), BaseUrl, UdpPort.ToString()]);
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
    public const uint VkF12 = 0x7B;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool DestroyIcon(IntPtr handle);
}

internal sealed class HotkeyWindow : NativeWindow
{
    private readonly LightContext _context;

    public HotkeyWindow(LightContext context)
    {
        _context = context;
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == NativeMethods.HotkeyId)
            _context.OnHotkeyPressed();
        base.WndProc(ref m);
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

        // 外圈柔光
        using (var path = new GraphicsPath())
        using (var brush = new PathGradientBrush(path))
        {
            path.AddEllipse(2, 2, size - 4, size - 4);
            brush.CenterColor = glow;
            brush.SurroundColors = [Color.Transparent];
            graphics.FillPath(brush, path);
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

internal sealed class LightContext : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly HttpClient _http;
    private readonly UdpClient _udp;
    private readonly IPEndPoint _udpEndpoint;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly HotkeyWindow _hotkeyWindow;
    private readonly CancellationTokenSource _sseCancellation = new();

    private string _baseUrl;
    private LightState _state = LightState.Unknown;

    public LightContext()
    {
        _config = AppConfig.Load();
        _baseUrl = NormalizeUrl(_config.BaseUrl);

        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _udp = new UdpClient();
        _udpEndpoint = new IPEndPoint(UdpHost(_baseUrl), _config.UdpPort);

        _menu = new ContextMenuStrip();
        _toggleItem = new ToolStripMenuItem("开启灯光", null, (_, _) => ToggleLight());
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add("设置…", null, (_, _) => ShowSettings());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => ExitApp());

        _trayIcon = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = _menu
        };
        _trayIcon.MouseDoubleClick += (_, _) => ToggleLight();

        _hotkeyWindow = new HotkeyWindow(this);
        RegisterHotkey(_config.Modifiers, _config.VirtualKey);
        UpdateToggleText();
        SetTrayUi(LightState.Unknown);

        _ = Task.Run(() => ListenSseAsync(_sseCancellation.Token));
        Logger.Info($"客户端启动：{_baseUrl}，快捷键 {FormatHotkey(_config.Modifiers, _config.VirtualKey)}");
    }

    public void OnHotkeyPressed() => ToggleLight();

    private static string NormalizeUrl(string url) =>
        string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1" : url.Trim().TrimEnd('/');

    // 从 http(s)://host[:port] 提取主机，作为 UDP 控制目标；解析失败回退 loopback。
    private static IPAddress UdpHost(string baseUrl)
    {
        try
        {
            var host = new Uri(baseUrl).Host;
            if (IPAddress.TryParse(host, out var ip)) return ip;
            var resolved = Dns.GetHostAddresses(host);
            foreach (var addr in resolved)
                if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    return addr;
        }
        catch (Exception ex)
        {
            Logger.Warn($"解析 UDP 目标主机失败：{ex.Message}");
        }
        return IPAddress.Loopback;
    }

    private bool RegisterHotkey(uint modifiers, uint virtualKey)
    {
        NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, NativeMethods.HotkeyId);
        if (NativeMethods.RegisterHotKey(_hotkeyWindow.Handle, NativeMethods.HotkeyId, modifiers, virtualKey))
            return true;

        Logger.Warn($"注册快捷键失败：{FormatHotkey(modifiers, virtualKey)}");
        return false;
    }

    private static string FormatHotkey(uint modifiers, uint virtualKey)
    {
        var parts = new List<string>(4);
        if ((modifiers & NativeMethods.ModCtrl) != 0) parts.Add("Ctrl");
        if ((modifiers & NativeMethods.ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & NativeMethods.ModShift) != 0) parts.Add("Shift");
        parts.Add(((Keys)virtualKey).ToString());
        return string.Join('+', parts);
    }

    private static bool IsModifier(Keys key) =>
        key is Keys.ControlKey or Keys.Menu or Keys.ShiftKey;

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

    private async Task ListenSseAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/sse");
                using var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();

                Logger.Info("SSE 已连接");
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var reader = new StreamReader(stream);

                while (!token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(token);
                    if (line is null) break; // 服务端关闭连接

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        continue; // 忽略注释、event:、id: 等字段

                    ApplyStatus(line[5..].Trim());
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                SetTrayUi(LightState.Unknown);
                Logger.Warn($"SSE 连接中断：{ex.Message}");
            }

            if (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        Logger.Info("SSE 监听已停止");
    }

    private const int UdpBurst = 3;          // 连发次数：对抗老设备 Wi-Fi 偶发丢包
    private const int UdpBurstGapMs = 10;    // 连发间隔
    private long _lastSeq;                   // 毫秒时间戳基数，跨重启单调递增

    private async void ToggleLight()
    {
        var target = _state == LightState.On ? LightState.Off : LightState.On;
        var command = target == LightState.On ? "on" : "off";
        SetTrayUi(target); // 乐观 UI，SSE 会回正真实状态

        // UDP 无连接、实测 92% 的包 1-2ms 到达（TCP 建连受射频休眠拖到 400ms+）。
        // 连发 3 个包共享同一序列号，服务端按 seq 去重只执行一次。
        // 用毫秒时间戳做 seq：跨客户端重启仍单调递增，避免被服务端当作旧包丢弃。
        // 同一毫秒内的多次点击用进程内计数器错开。
        var tick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var seq = Math.Max(tick, Interlocked.Increment(ref _lastSeq));
        _lastSeq = seq;
        var payload = Encoding.ASCII.GetBytes($"{seq}:{command}");
        try
        {
            for (var i = 0; i < UdpBurst; i++)
            {
                await _udp.SendAsync(payload, payload.Length, _udpEndpoint);
                if (i < UdpBurst - 1) await Task.Delay(UdpBurstGapMs);
            }
            Logger.Info($"UDP 控制已连发：{command} (seq={seq})");
            return;
        }
        catch (Exception ex)
        {
            Logger.Warn($"UDP 控制失败，回退 HTTP：{ex.Message}");
        }

        // 回退：UDP 不可用时走原 HTTP 通道（浏览器也走这条）。
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_sseCancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _http.GetAsync($"{_baseUrl}/api/control?state={command}", timeout.Token);
            response.EnsureSuccessStatusCode();
            Logger.Info($"HTTP 控制已发送：{command}");
        }
        catch (OperationCanceledException) when (_sseCancellation.IsCancellationRequested)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            Logger.Warn($"HTTP 控制请求失败：{ex.Message}");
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
            MinimizeBox = false,
            KeyPreview = true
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
        var recording = false;

        keyButton.Click += (_, _) =>
        {
            recording = true;
            keyButton.Text = "请按下组合键…（Esc 取消）";
        };

        form.KeyDown += (_, e) =>
        {
            if (recording)
            {
                e.SuppressKeyPress = true;
                if (e.KeyCode == Keys.Escape)
                {
                    recording = false;
                    keyButton.Text = "点击后按下新组合键";
                    keyLabel.Text = $"快捷键：{FormatHotkey(newModifiers, newVirtualKey)}";
                    return;
                }
                if (IsModifier(e.KeyCode)) return;

                newModifiers = 0;
                if (e.Control) newModifiers |= NativeMethods.ModCtrl;
                if (e.Alt) newModifiers |= NativeMethods.ModAlt;
                if (e.Shift) newModifiers |= NativeMethods.ModShift;
                newVirtualKey = (uint)e.KeyCode;
                recording = false;
                keyButton.Text = "点击后按下新组合键";
                keyLabel.Text = $"快捷键：{FormatHotkey(newModifiers, newVirtualKey)}";
                return;
            }

            if (e.KeyCode == Keys.Escape)
            {
                form.DialogResult = DialogResult.Cancel;
                form.Close();
            }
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

        if ((newModifiers != _config.Modifiers || newVirtualKey != _config.VirtualKey) &&
            !RegisterHotkey(newModifiers, newVirtualKey))
        {
            MessageBox.Show("新快捷键被占用，已保留原快捷键。",
                "警告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _config.Modifiers = newModifiers;
        _config.VirtualKey = newVirtualKey;
        _config.BaseUrl = candidateUrl;
        _baseUrl = candidateUrl;
        _config.Save();
        Logger.Info($"配置已更新：{_baseUrl}，快捷键 {FormatHotkey(newModifiers, newVirtualKey)}");
    }

    private void ExitApp()
    {
        _sseCancellation.Cancel();
        NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, NativeMethods.HotkeyId);
        _hotkeyWindow.DestroyHandle();

        _trayIcon.Visible = false;
        _trayIcon.Icon?.Dispose();
        _trayIcon.Dispose();
        _menu.Dispose();
        _sseCancellation.Dispose();
        _http.Dispose();
        _udp.Dispose();

        Application.Exit();
    }
}
