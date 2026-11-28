using System;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SmartLight
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new LightContext());
        }
    }

    public class LightContext : ApplicationContext
    {
        private NotifyIcon _trayIcon;
        private string _url = "http://192.168.1.11/light.sh";
        private string _currentState = "UNKNOWN";
        private HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
        private string _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.txt");
        private MessageWindow _msgWindow;
        private int _hotkeyId = 1;

        // 引入 Windows API 注册快捷键
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public LightContext()
        {
            _trayIcon = new NotifyIcon
            {
                Icon = new Icon("light.ico"),
                Visible = true,
                Text = "智能灯",
                ContextMenuStrip = new ContextMenuStrip()
            };
            
            _trayIcon.ContextMenuStrip.Items.Add("一键开关", null, (s, e) => ToggleLight());
            _trayIcon.ContextMenuStrip.Items.Add("设置快捷键", null, (s, e) => ShowSettings());
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add("退出", null, (s, e) => ExitApp());
            _trayIcon.MouseDoubleClick += (s, e) => ToggleLight();

            _msgWindow = new MessageWindow(this);
            LoadHotkey();
            
            // 启动时同步一次状态
            _ = SyncStatusAsync();
            var timer = new Timer { Interval = 3000 };
            timer.Tick += async (s, e) => await SyncStatusAsync();
            timer.Start();
        }

        private void LoadHotkey()
        {
            // 默认快捷键：Ctrl+Alt+L (可以按自己的需求改，或通过界面设置)
            // 为了演示简单，这里做死为 Ctrl+Alt+L
            uint mod = 0x0002 | 0x0001; // MOD_CONTROL | MOD_ALT
            uint vk = 0x4C; // VK_L
            RegisterHotKey(_msgWindow.Handle, _hotkeyId, mod, vk);
        }

        public void OnHotkeyPressed() => ToggleLight();

        private async void ToggleLight()
        {
            if (_currentState == "100")
            {
                UpdateUI("0");
                await SendRequestAsync("off");
            }
            else
            {
                UpdateUI("100");
                await SendRequestAsync("on");
            }
        }

        private async Task SendRequestAsync(string cmd)
        {
            try { await _http.GetAsync($"{_url}?{cmd}"); } catch { }
        }

        private async Task SyncStatusAsync()
        {
            try
            {
                var res = await _http.GetStringAsync($"{_url}?status");
                var status = res.Trim();
                if ((status == "100" || status == "0") && status != _currentState)
                    UpdateUI(status);
            }
            catch { }
        }

        private void UpdateUI(string status)
        {
            _currentState = status;
            if (status == "100")
            {
                _trayIcon.Text = "智能灯：已开启";
            }
            else
            {
                _trayIcon.Text = "智能灯：已关闭";
            }
        }

        private void ShowSettings()
        {
            var form = new Form { Text = "设置快捷键", Size = new Size(300, 150), StartPosition = FormStartPosition.CenterScreen };
            var label = new Label { Text = "请直接按下组合键 (暂演示固定为Ctrl+Alt+L)", Location = new Point(20, 20), AutoSize = true };
            var textBox = new TextBox { Location = new Point(20, 50), Width = 200, ReadOnly = true };
            
            textBox.KeyDown += (s, e) =>
            {
                textBox.Text = e.KeyData.ToString();
                e.SuppressKeyPress = true;
                // 这里可以继续扩展实现按下任意键保存并重启注册逻辑
            };

            var btn = new Button { Text = "保存", Location = new Point(20, 80) };
            btn.Click += (s, e) => { MessageBox.Show("快捷键已更新 (演示版暂不支持热改)"); form.Close(); };

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(btn);
            form.Show();
        }

        private void ExitApp()
        {
            _trayIcon.Visible = false;
            UnregisterHotKey(_msgWindow.Handle, _hotkeyId);
            Application.Exit();
        }
    }

    public class MessageWindow : NativeWindow
    {
        private LightContext _context;
        public MessageWindow(LightContext context)
        {
            _context = context;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1) // WM_HOTKEY
            {
                _context.OnHotkeyPressed();
            }
            base.WndProc(ref m);
        }
    }
}
