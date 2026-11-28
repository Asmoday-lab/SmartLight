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
        
        // 更新配置文件名，避免旧配置干扰
        private string _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config_v2.ini");
        private MessageWindow _msgWindow;
        private const int HOTKEY_ID = 1;
        
        // 【核心修改】默认快捷键改为 Ctrl + F12
        // Ctrl 对应 0x0002，F12 对应 0x7B
        private uint _modifiers = 0x0002; 
        private uint _vk = 0x7B; 

        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public LightContext()
        {
            _trayIcon = new NotifyIcon
            {
                Visible = true,
                Text = "智能灯：正在同步...",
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

            _ = SyncStatusAsync();
            var timer = new Timer { Interval = 3000 };
            timer.Tick += async (s, e) => await SyncStatusAsync();
            timer.Start();
        }

        #region 快捷键配置与注册
        private void LoadConfig()
        {
            if (File.Exists(_configPath))
            {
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
            bool success = RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, _modifiers, _vk);
            if (!success)
            {
                MessageBox.Show("快捷键注册失败，可能已被其他软件占用！\n请右键托盘图标重新设置。", "警告", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ChangeHotkey(uint newMod, uint newVk)
        {
            UnregisterHotKey(_msgWindow.Handle, HOTKEY_ID);
            _modifiers = newMod;
            _vk = newVk;
            
            if (RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, _modifiers, _vk))
            {
                SaveConfig(_modifiers, _vk);
                // 动态更新菜单文字
                _trayIcon.ContextMenuStrip.Items[0].Text = $"一键开关 ({GetHotkeyString(_modifiers, _vk)})";
            }
            else
            {
                MessageBox.Show("该快捷键已被占用，请换一个！", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                RegisterHotKey(_msgWindow.Handle, HOTKEY_ID, _modifiers, _vk);
            }
        }

        public void OnHotkeyPressed() => ToggleLight();
        
        // 辅助方法：将底层代码转换回好看的文字
        private string GetHotkeyString(uint mod, uint vk)
        {
            string text = "";
            if ((mod & 0x0002) != 0) text += "Ctrl+";
            if ((mod & 0x0001) != 0) text += "Alt+";
            if ((mod & 0x0004) != 0) text += "Shift+";
            text += ((Keys)vk).ToString();
            return text;
        }
        #endregion

        #region 网络请求与状态同步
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
                if (File.Exists("on.ico")) _trayIcon.Icon = new Icon("on.ico");
                _trayIcon.Text = "智能灯：已开启";
            }
            else
            {
                if (File.Exists("off.ico")) _trayIcon.Icon = new Icon("off.ico");
                _trayIcon.Text = "智能灯：已关闭";
            }
        }
        #endregion

        #region 设置界面
        private void ShowSettings()
        {
            var form = new Form 
            { 
                Text = "设置快捷键", 
                Size = new Size(350, 180), 
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false
            };
            
            var label = new Label { Text = "请在下方按下快捷键 (支持 F1-F12 或 组合键):", Location = new Point(20, 20), AutoSize = true };
            var textBox = new TextBox { Location = new Point(20, 50), Width = 280, ReadOnly = true, BackColor = Color.White };
            var btn = new Button { Text = "保存", Location = new Point(20, 90), Width = 80 };
            
            textBox.KeyDown += (s, e) =>
            {
                e.SuppressKeyPress = true; 
                e.Handled = true;

                uint mod = 0;
                if (e.Control) mod |= 0x0002;
                if (e.Alt) mod |= 0x0001;
                if (e.Shift) mod |= 0x0004;

                if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.Menu || e.KeyCode == Keys.ShiftKey)
                    return;

                string display = "";
                if (e.Control) display += "Ctrl+";
                if (e.Alt) display += "Alt+";
                if (e.Shift) display += "Shift+";
                display += e.KeyCode.ToString();
                textBox.Text = display;

                textBox.Tag = new Tuple<uint, uint>(mod, (uint)e.KeyCode);
            };

            btn.Click += (s, e) =>
            {
                if (textBox.Tag is Tuple<uint, uint> result)
                {
                    ChangeHotkey(result.Item1, result.Item2);
                    form.Close();
                }
                else
                {
                    MessageBox.Show("请先按下一个快捷键！", "提示");
                }
            };

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(btn);
            form.Show();
        }
        #endregion

        private void ExitApp()
        {
            _trayIcon.Visible = false;
            UnregisterHotKey(_msgWindow.Handle, HOTKEY_ID);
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
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1)
            {
                _context.OnHotkeyPressed();
            }
            base.WndProc(ref m);
        }
    }
}
