using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SmartLight
{
    static class Program
    {
        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(800)
        };

        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new LightContext(_httpClient));
        }
    }

    public enum LightState
    {
        Unknown,
        On,
        Off
    }

    public class LightContext : ApplicationContext
    {
        private NotifyIcon _trayIcon;
        private System.Windows.Forms.Timer _syncTimer;
        private readonly HttpClient _http;
        private readonly string _url = "http://192.168.1.11/light.sh";
        private LightState _state = LightState.Unknown;

        private readonly string _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config_v2.ini");
        private MessageWindow _msgWindow;
        private const int HOTKEY_ID = 1;

        private uint _modifiers = 0x0002; // Ctrl
        private uint _vk = 0x7B; // F12

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public LightContext(HttpClient http)
        {
            _http = http;

            _trayIcon = new NotifyIcon
            {
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };

            _trayIcon.ContextMenuStrip.Items.Add("一键开关 (Ctrl+F12)", null, (s, e) => ToggleLight());
            _trayIcon.ContextMenuStrip.Items.Add("设置快捷键", null, (s, e) => ShowSettings());
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add("退出", null, (s, e) => ExitApp());
            _trayIcon.MouseDoubleClick += (s, e) => ToggleLight();

            _msgWindow = new MessageWindow(this);
            LoadConfig();
            RegisterCurrentHotkey();

            SetTrayUi(LightState.Unknown);

            // 启动状态检查
            _ = StartupSync();

            _syncTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            _syncTimer.Tick += async (s, e) => await SyncStatusAsync();
            _syncTimer.Start();
        }

        private async Task StartupSync()
        {
            try
            {
                await SyncStatusAsync();
            }
            catch
            {
                SetTrayUi(LightState.Unknown);
            }
        }

        private Icon CreateBulbIcon(LightState state)
        {
            int size = 64;
            using var bmp = new Bitmap(size, size);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color glowColor, coreColor;
            if (state == LightState.On)
            {
                glowColor = Color.FromArgb(150, 255, 210, 0);
                coreColor = Color.FromArgb(255, 255, 240, 100);
            }
            else if (state == LightState.Off)
            {
                glowColor = Color.FromArgb(60, 150, 150, 150);
                coreColor = Color.FromArgb(255, 120, 120, 120);
            }
            else
            {
                // 未知状态：灰蓝提示色
                glowColor = Color.FromArgb(80, 80, 120, 180);
                coreColor = Color.FromArgb(255, 80, 110, 160);
            }

            Color baseColor = Color.FromArgb(255, 60, 60, 60);
            Color highlightColor = state == LightState.On
                ? Color.FromArgb(200, 255, 255, 255)
                : Color.FromArgb(100, 180, 180, 180);

            using (var path = new GraphicsPath())
            using (var brush = new PathGradientBrush(path))
            {
                path.AddEllipse(2, 2, size - 4, size - 4);
                brush.CenterColor = glowColor;
                brush.SurroundColors = new[] { Color.Transparent };
                g.FillPath(brush, path);
            }

            using (var brush = new SolidBrush(coreColor))
            {
                g.FillEllipse(brush, 18, 8, 28, 28);
                Point[] neckPoints =
                {
                    new Point(21, 30), new Point(43, 30),
                    new Point(38, 45), new Point(26, 45)
                };
                g.FillPolygon(brush, neckPoints);
            }

            using (var brush = new SolidBrush(highlightColor))
            {
                g.FillEllipse(brush, 23, 13, 8, 8);
            }

            using (var brush = new SolidBrush(baseColor))
            {
                g.FillRectangle(brush, 25, 45, 14, 4);
                g.FillRectangle(brush, 27, 50, 10, 4);
                g.FillRectangle(brush, 29, 55, 6, 3);
            }

            IntPtr hIcon = bmp.GetHicon();
            Icon icon = Icon.FromHandle(hIcon);
            Icon cloned = (Icon)icon.Clone();
            DestroyIcon(hIcon);
            return cloned;
        }

        private void SetTrayUi(LightState state)
        {
            if (_trayIcon.ContextMenuStrip != null && _trayIcon.ContextMenuStrip.InvokeRequired)
            {
                _trayIcon.ContextMenuStrip.Invoke(new Action(() => SetTrayUi(state)));
                return;
            }

            _state = state;
            _trayIcon.Icon?.Dispose();

            switch (state)
            {
                case LightState.On:
                    _trayIcon.Icon = CreateBulbIcon(LightState.On);
                    _trayIcon.Text = "智能灯：已开启";
                    break;
                case LightState.Off:
                    _trayIcon.Icon = CreateBulbIcon(LightState.Off);
                    _trayIcon.Text = "智能灯：已关闭";
                    break;
                default:
                    _trayIcon.Icon = CreateBulbIcon(LightState.Unknown);
                    _trayIcon.Text = "智能灯：状态未知";
                    break;
            }
        }

        #region Hotkey
        private void LoadConfig()
        {
            if (!File.Exists(_configPath)) return;
            try
            {
                var lines = File.ReadAllLines(_configPath);
                if (lines.Length >= 2)
                {
                    _modifiers = uint.Parse(lines[0]);
                    _vk = uint.Parse(lines[1]);
                }
            }
            catch { }
        }

        private void SaveConfig(uint mod, uint vk)
        {
            try
            {
                File.WriteAllLines(_configPath, new[] { mod.ToString(), vk.ToString() });
                File.SetAttributes(_configPath, FileAttributes.Hidden);
            }
            catch { }
        }

        private void RegisterCurrentHotkey()
        {
            bool ok = RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, _modifiers, _vk);
            if (!ok)
            {
                MessageBox.Show("默认快捷键被占用！\n请右键托盘图标重新设置。", "警告",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private bool TryChangeHotkey(uint newMod, uint newVk)
        {
            uint oldMod = _modifiers;
            uint oldVk = _vk;

            UnregisterHotKey(_msgWindow.Handle, HOTKEY_ID);
            if (RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, newMod, newVk))
            {
                _modifiers = newMod;
                _vk = newVk;
                SaveConfig(_modifiers, _vk);
                _trayIcon.ContextMenuStrip.Items[0].Text = $"一键开关 ({GetHotkeyString(_modifiers, _vk)})";
                return true;
            }

            RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, oldMod, oldVk);
            return false;
        }

        public void OnHotkeyPressed() => ToggleLight();

        private string GetHotkeyString(uint mod, uint vk)
        {
            string text = "";
            if ((mod & 0x0002) != 0) text += "Ctrl+";
            if ((mod & 0x0001) != 0) text += "Alt+";
            if ((mod & 0x0004) != 0) text += "Shift+";
            try { text += ((Keys)vk).ToString(); } catch { text += "Unknown"; }
            return text;
        }
        #endregion

        #region Network
        private async void ToggleLight()
        {
            LightState target = _state == LightState.On ? LightState.Off : LightState.On;
            string cmd = target == LightState.On ? "on" : "off";

            // 先本地预更新（注意：设备没收到时会在下次轮询被校正回来）
            SetTrayUi(target);
            await SendRequestAsync(cmd);
        }

        private async Task SendRequestAsync(string cmd)
        {
            try
            {
                using var resp = await _http.GetAsync($"{_url}?{cmd}");
                // 不在这里改状态，交给定时同步确认真实状态
            }
            catch { }
        }

        private async Task SyncStatusAsync()
        {
            try
            {
                using var resp = await _http.GetAsync($"{_url}?status");
                if (!resp.IsSuccessStatusCode)
                {
                    SetTrayUi(LightState.Unknown);
                    return;
                }

                string raw = await resp.Content.ReadAsStringAsync();
                string status = raw.Trim();

                if (status == "100")
                    SetTrayUi(LightState.On);
                else if (status == "0")
                    SetTrayUi(LightState.Off);
                else
                    SetTrayUi(LightState.Unknown);
            }
            catch
            {
                SetTrayUi(LightState.Unknown);
            }
        }
        #endregion

        #region Settings Form
        private void ShowSettings()
        {
            using var form = new Form
            {
                Text = "设置快捷键",
                Size = new Size(320, 160),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                KeyPreview = true,
                BackColor = Color.White
            };

            var label = new Label
            {
                Text = "请直接在键盘上按下新的组合键\n(支持 F1-F12 或组合键，按 Esc 取消)",
                Location = new Point(10, 20),
                Size = new Size(300, 40),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei", 10)
            };

            var statusLabel = new Label
            {
                Text = "等待按键中...",
                Location = new Point(10, 70),
                Size = new Size(300, 30),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei", 11, FontStyle.Bold),
                ForeColor = Color.Crimson
            };

            form.Controls.Add(label);
            form.Controls.Add(statusLabel);

            form.KeyDown += (s, e) =>
            {
                e.SuppressKeyPress = true;
                e.Handled = true;

                if (e.KeyCode == Keys.Escape)
                {
                    form.DialogResult = DialogResult.Cancel;
                    form.Close();
                    return;
                }

                if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.Menu || e.KeyCode == Keys.ShiftKey)
                    return;

                uint mod = 0;
                if (e.Control) mod |= 0x0002;
                if (e.Alt) mod |= 0x0001;
                if (e.Shift) mod |= 0x0004;

                string display = "";
                if (e.Control) display += "Ctrl+";
                if (e.Alt) display += "Alt+";
                if (e.Shift) display += "Shift+";
                display += e.KeyCode.ToString();

                if (TryChangeHotkey(mod, (uint)e.KeyCode))
                {
                    statusLabel.Text = $"设置成功：{display}";
                    statusLabel.ForeColor = Color.Green;

                    var closeTimer = new System.Windows.Forms.Timer { Interval = 800 };
                    closeTimer.Tick += (ts, te) =>
                    {
                        closeTimer.Stop();
                        closeTimer.Dispose();
                        form.DialogResult = DialogResult.OK;
                        form.Close();
                    };
                    closeTimer.Start();
                }
                else
                {
                    statusLabel.Text = "快捷键被占用，请换一个！";
                    statusLabel.ForeColor = Color.Crimson;
                }
            };

            form.ShowDialog();
        }
        #endregion

        private void ExitApp()
        {
            _syncTimer?.Stop();
            _syncTimer?.Dispose();

            UnregisterHotKey(_msgWindow.Handle, HOTKEY_ID);
            _msgWindow.DestroyHandle();

            _trayIcon.Visible = false;
            _trayIcon.Icon?.Dispose();
            _trayIcon.Dispose();

            Application.Exit();
        }
    }

    public class MessageWindow : NativeWindow
    {
        private readonly LightContext _context;
        public MessageWindow(LightContext context)
        {
            _context = context;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1)
            {
                _context.OnHotkeyPressed();
            }
            base.WndProc(ref m);
        }
    }
}
