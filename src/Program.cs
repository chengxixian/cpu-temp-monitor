// CpuTempMonitor - 轻量 CPU 温度/负载/频率监视器
// 目标：一眼判断这台机器"还能不能继续跑"，并为"瞬间复位"类故障留下取证日志。
// 编译：build.bat（使用系统自带 csc.exe，无需安装 .NET SDK）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CpuTempMonitor
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [STAThread]
        private static void Main(string[] args)
        {
            try { SetProcessDPIAware(); }
            catch (Exception) { }

            bool autoLog = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--log", StringComparison.OrdinalIgnoreCase)) autoLog = true;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(autoLog));
        }

        internal static void EnableDarkTitleBar(IntPtr hwnd)
        {
            try
            {
                int on = 1;
                // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+ / Win11)
                if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int)); // 旧版本回退
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>读取 CPU 温度、负载、频率。任何一路失败都只降级为 N/A，不抛异常。</summary>
    internal sealed class SensorReader : IDisposable
    {
        private PerformanceCounter _tempCounter;
        private PerformanceCounter _perfCounter;
        private bool _wmiUsable;
        private DateTime _lastWmiRead = DateTime.MinValue;
        private double _lastWmiCelsius = double.NaN;

        private ulong _prevIdle, _prevKernel, _prevUser;
        private double _loadPercent;
        private double _baseGhz = 3.8;

        public string TempSource { get; private set; }
        public string ClockSource { get; private set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint Low;
            public uint High;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

        public SensorReader()
        {
            TempSource = "N/A";
            ClockSource = "N/A";
            ReadBaseClock();
            InitTemperature();
            InitPerformance();
            PrimeSystemTimes();
        }

        private static ulong ToU64(FileTime ft)
        {
            return ((ulong)ft.High << 32) | ft.Low;
        }

        private void ReadBaseClock()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (k != null)
                    {
                        object mhz = k.GetValue("~MHz");
                        if (mhz != null)
                        {
                            double v = Convert.ToDouble(mhz, CultureInfo.InvariantCulture) / 1000.0;
                            if (v > 0.5 && v < 8.0) _baseGhz = v;
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        private void InitTemperature()
        {
            try
            {
                PerformanceCounterCategory cat = new PerformanceCounterCategory("Thermal Zone Information");
                string[] names = cat.GetInstanceNames();
                if (names != null && names.Length > 0)
                {
                    string pick = names[0];
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (names[i].ToLowerInvariant().Contains("tz01")) { pick = names[i]; break; }
                    }
                    PerformanceCounter pc = new PerformanceCounter("Thermal Zone Information", "Temperature", pick, true);
                    pc.NextValue(); // 预热，第一次读数无效
                    _tempCounter = pc;
                    TempSource = "PerfCounter " + pick;
                    return;
                }
            }
            catch (Exception) { _tempCounter = null; }

            // 回退：ACPI 热区（很多机型只暴露这一路）
            double probe = ReadWmiCelsius();
            _wmiUsable = !double.IsNaN(probe);
            _lastWmiCelsius = probe;
            _lastWmiRead = DateTime.Now;
            if (_wmiUsable) TempSource = "WMI MSAcpi_ThermalZoneTemperature";
        }

        private void InitPerformance()
        {
            try
            {
                PerformanceCounter pc = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                pc.NextValue();
                _perfCounter = pc;
                ClockSource = "Processor Information % Processor Performance";
            }
            catch (Exception) { _perfCounter = null; }
        }

        private void PrimeSystemTimes()
        {
            FileTime a, b, c;
            if (GetSystemTimes(out a, out b, out c))
            {
                _prevIdle = ToU64(a);
                _prevKernel = ToU64(b);
                _prevUser = ToU64(c);
            }
        }

        private static double ReadWmiCelsius()
        {
            try
            {
                using (System.Management.ManagementObjectSearcher searcher =
                       new System.Management.ManagementObjectSearcher(
                           @"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                {
                    double best = double.NaN;
                    foreach (System.Management.ManagementObject mo in searcher.Get())
                    {
                        object raw = mo["CurrentTemperature"];
                        if (raw == null) continue;
                        double dk = Convert.ToDouble(raw, CultureInfo.InvariantCulture); // 十分之一开尔文
                        double c = dk / 10.0 - 273.15;
                        if (c > -20 && c < 150 && double.IsNaN(best)) best = c;
                    }
                    return best;
                }
            }
            catch (Exception) { return double.NaN; }
        }

        /// <summary>返回摄氏度；读不到返回 NaN。</summary>
        public double ReadCelsius()
        {
            if (_tempCounter != null)
            {
                try
                {
                    float kelvin = _tempCounter.NextValue();
                    if (kelvin > 250f && kelvin < 400f) return kelvin - 273.15;
                }
                catch (Exception) { _tempCounter = null; }
            }

            if (_wmiUsable)
            {
                if ((DateTime.Now - _lastWmiRead).TotalSeconds > 2.0)
                {
                    _lastWmiRead = DateTime.Now;
                    _lastWmiCelsius = ReadWmiCelsius();
                }
                return _lastWmiCelsius;
            }

            return double.NaN;
        }

        public double ReadLoad()
        {
            FileTime a, b, c;
            if (!GetSystemTimes(out a, out b, out c)) return _loadPercent;

            ulong idle = ToU64(a), kernel = ToU64(b), user = ToU64(c);
            ulong dIdle = idle - _prevIdle;
            ulong dKernel = kernel - _prevKernel;
            ulong dUser = user - _prevUser;
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            ulong total = dKernel + dUser; // kernel 已含 idle
            if (total > 0)
            {
                double busy = 1.0 - (double)dIdle / (double)total;
                if (busy < 0) busy = 0;
                if (busy > 1) busy = 1;
                _loadPercent = busy * 100.0;
            }
            return _loadPercent;
        }

        public double ReadGhz()
        {
            if (_perfCounter == null) return double.NaN;
            try
            {
                float pct = _perfCounter.NextValue();
                if (pct <= 0 || pct > 400) return double.NaN;
                return _baseGhz * pct / 100.0;
            }
            catch (Exception) { _perfCounter = null; return double.NaN; }
        }

        public void Dispose()
        {
            if (_tempCounter != null) { try { _tempCounter.Dispose(); } catch (Exception) { } _tempCounter = null; }
            if (_perfCounter != null) { try { _perfCounter.Dispose(); } catch (Exception) { } _perfCounter = null; }
        }
    }

    /// <summary>2 分钟温度折线，自绘。</summary>
    internal sealed class Sparkline : Control
    {
        public const int Capacity = 120;
        private readonly List<float> _values = new List<float>();

        public Sparkline()
        {
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Color.FromArgb(16, 18, 22);
        }

        public void Push(float celsius)
        {
            _values.Add(celsius);
            if (_values.Count > Capacity) _values.RemoveAt(0);
            Invalidate();
        }

        public void Clear()
        {
            _values.Clear();
            Invalidate();
        }

        public float Last
        {
            get { return _values.Count == 0 ? float.NaN : _values[_values.Count - 1]; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = RoundRect(box, 10))
            {
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(22, 25, 30)))
                    g.FillPath(bg, path);
                using (Pen border = new Pen(Color.FromArgb(48, 54, 62), 1f))
                    g.DrawPath(border, path);
            }

            int pad = 6;
            Rectangle inner = new Rectangle(pad, pad, Width - pad * 2, Height - pad * 2);
            if (inner.Width <= 4 || inner.Height <= 4) return;

            const float yMin = 30f, yMax = 100f;

            // 阈值参考线：60 空载偏高、88 临界
            using (Pen guide = new Pen(Color.FromArgb(70, 240, 200, 70), 1f))
            {
                guide.DashStyle = DashStyle.Dash;
                float y60 = inner.Bottom - (60f - yMin) / (yMax - yMin) * inner.Height;
                g.DrawLine(guide, inner.Left, y60, inner.Right, y60);
            }
            using (Pen guide = new Pen(Color.FromArgb(70, 255, 92, 92), 1f))
            {
                guide.DashStyle = DashStyle.Dash;
                float y88 = inner.Bottom - (88f - yMin) / (yMax - yMin) * inner.Height;
                g.DrawLine(guide, inner.Left, y88, inner.Right, y88);
            }

            if (_values.Count < 2)
            {
                using (SolidBrush dim = new SolidBrush(Color.FromArgb(120, 138, 144, 153)))
                {
                    StringFormat sf = new StringFormat();
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("正在采集…", new Font("Microsoft YaHei UI", 8.5f), dim, inner, sf);
                    sf.Dispose();
                }
                return;
            }

            float step = (float)inner.Width / (Capacity - 1);
            int n = _values.Count;
            PointF[] pts = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                float v = _values[i];
                if (float.IsNaN(v) || v < yMin) v = yMin;
                if (v > yMax) v = yMax;
                float x = inner.Right - (n - 1 - i) * step;
                float y = inner.Bottom - (v - yMin) / (yMax - yMin) * inner.Height;
                pts[i] = new PointF(x, y);
            }

            float last = _values[n - 1];
            Color line = ThresholdColor(last);

            // 面积
            PointF[] area = new PointF[n + 2];
            area[0] = new PointF(pts[0].X, inner.Bottom);
            Array.Copy(pts, 0, area, 1, n);
            area[n + 1] = new PointF(pts[n - 1].X, inner.Bottom);
            using (LinearGradientBrush fill = new LinearGradientBrush(
                       new Rectangle(inner.Left, inner.Top, inner.Width, Math.Max(1, inner.Height)),
                       Color.FromArgb(90, line.R, line.G, line.B),
                       Color.FromArgb(0, line.R, line.G, line.B), 90f))
            {
                g.FillPolygon(fill, area);
            }

            using (Pen pen = new Pen(line, 1.8f))
            {
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, pts);
            }

            using (SolidBrush dot = new SolidBrush(line))
                g.FillEllipse(dot, pts[n - 1].X - 2.5f, pts[n - 1].Y - 2.5f, 5f, 5f);
        }

        public static Color ThresholdColor(float c)
        {
            if (float.IsNaN(c)) return Color.FromArgb(120, 128, 138, 148);
            if (c < 60f) return Color.FromArgb(61, 220, 132);
            if (c < 75f) return Color.FromArgb(245, 197, 66);
            if (c < 88f) return Color.FromArgb(255, 159, 67);
            return Color.FromArgb(255, 92, 92);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly SensorReader _sensor = new SensorReader();
        private readonly Timer _timer = new Timer();
        private readonly Sparkline _spark = new Sparkline();

        private Label _lblTemp;
        private Label _lblState;
        private Label _lblDetail;
        private Label _lblPeak;
        private Label _lblPath;
        private Button _btnLog;
        private Button _btnReset;
        private CheckBox _chkTop;
        private NotifyIcon _tray;

        private StreamWriter _log;
        private string _logPath;
        private bool _logging;
        private float _peak = float.NaN;
        private DateTime _peakAt;
        private bool _criticalNotified;
        private float _ui = 1f;

        private static readonly Color BgColor = Color.FromArgb(21, 23, 27);
        private static readonly Color TextColor = Color.FromArgb(236, 238, 241);
        private static readonly Color MutedColor = Color.FromArgb(138, 144, 153);
        private static readonly Color BtnColor = Color.FromArgb(38, 42, 49);

        public MainForm(bool autoLog)
        {
            // 注意：构造函数阶段还没有窗口句柄，DeviceDpi 恒为 96，
            // 必须直接从屏幕 DC 取系统 DPI，否则 175% 缩放下窗口会被画小。
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) { _ui = g.DpiX / 96f; }
            }
            catch (Exception) { _ui = 1f; }
            if (_ui <= 0.5f || _ui > 4f) _ui = 1f;

            BuildUi();
            InitTray();

            _timer.Interval = 1000;
            _timer.Tick += OnTick;
            _timer.Start();
            OnTick(null, EventArgs.Empty);

            if (autoLog) StartLogging();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Program.EnableDarkTitleBar(Handle);
        }

        private int S(float v) { return (int)Math.Round(v * _ui); }
        // 字号用 point，会随 DPI 自动放大，不要再乘 _ui，否则会双重缩放。
        private Font F(string family, float size, FontStyle style)
        {
            try { return new Font(family, size, style); }
            catch (Exception) { return new Font(FontFamily.GenericSansSerif, size, style); }
        }

        private void BuildUi()
        {
            Text = "CPU 温度监视 v1.0";
            ClientSize = new Size(S(356), S(342));
            BackColor = BgColor;
            ForeColor = TextColor;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;

            try
            {
                Icon appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (appIcon != null) Icon = appIcon;
            }
            catch (Exception) { }

            _lblTemp = new Label();
            _lblTemp.AutoSize = true;
            _lblTemp.Location = new Point(S(16), S(2));
            _lblTemp.Font = F("Segoe UI Light", 42f, FontStyle.Regular);
            _lblTemp.ForeColor = TextColor;
            _lblTemp.Text = "--.-°C";
            Controls.Add(_lblTemp);

            _lblState = new Label();
            _lblState.AutoSize = true;
            _lblState.Location = new Point(S(20), S(80));
            _lblState.Font = F("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            _lblState.Text = "初始化…";
            Controls.Add(_lblState);

            _spark.Location = new Point(S(18), S(112));
            _spark.Size = new Size(S(320), S(88));
            Controls.Add(_spark);

            _lblDetail = new Label();
            _lblDetail.AutoSize = true;
            _lblDetail.Location = new Point(S(20), S(208));
            _lblDetail.Font = F("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _lblDetail.ForeColor = MutedColor;
            _lblDetail.Text = "读取中…";
            Controls.Add(_lblDetail);

            _lblPeak = new Label();
            _lblPeak.AutoSize = true;
            _lblPeak.Location = new Point(S(20), S(230));
            _lblPeak.Font = F("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _lblPeak.ForeColor = MutedColor;
            _lblPeak.Text = "本次峰值 --";
            Controls.Add(_lblPeak);

            _btnLog = MakeButton("开始记录", S(18), S(258), S(104));
            _btnLog.Click += delegate { ToggleLogging(); };
            Controls.Add(_btnLog);

            _btnReset = MakeButton("重置峰值", S(238), S(258), S(100));
            _btnReset.Click += delegate
            {
                _peak = float.NaN;
                _spark.Clear();
                _lblPeak.Text = "本次峰值 --";
            };
            Controls.Add(_btnReset);

            _chkTop = new CheckBox();
            _chkTop.AutoSize = true;
            _chkTop.Location = new Point(S(140), S(264));
            _chkTop.Font = F("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _chkTop.ForeColor = TextColor;
            _chkTop.Text = "置顶";
            _chkTop.CheckedChanged += delegate { TopMost = _chkTop.Checked; };
            Controls.Add(_chkTop);

            _lblPath = new Label();
            _lblPath.AutoSize = false;
            _lblPath.Location = new Point(S(20), S(296));
            _lblPath.Size = new Size(S(318), S(34));
            _lblPath.Font = F("Consolas", 7f, FontStyle.Regular);
            _lblPath.ForeColor = Color.FromArgb(104, 110, 119);
            _lblPath.Text = "";
            Controls.Add(_lblPath);
        }

        private Button MakeButton(string text, int x, int y, int w)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, S(30));
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(58, 64, 72);
            b.BackColor = BtnColor;
            b.ForeColor = TextColor;
            b.Font = F("Microsoft YaHei UI", 9f, FontStyle.Regular);
            b.UseVisualStyleBackColor = false;
            return b;
        }

        private void InitTray()
        {
            _tray = new NotifyIcon();
            try
            {
                Icon appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                _tray.Icon = appIcon != null ? appIcon : SystemIcons.Application;
            }
            catch (Exception) { _tray.Icon = SystemIcons.Application; }
            _tray.Text = "CPU 温度监视";

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("显示窗口", null, delegate { RestoreFromTray(); });
            menu.Items.Add("开始/停止记录", null, delegate { ToggleLogging(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { Close(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += delegate { RestoreFromTray(); };
            _tray.Visible = true;
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && _tray != null)
            {
                Hide();
                _tray.BalloonTipTitle = "CPU 温度监视";
                _tray.BalloonTipText = "已最小化到托盘，双击图标恢复。";
                _tray.ShowBalloonTip(1500);
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (!Visible) return;

            double celsius = _sensor.ReadCelsius();
            double load = _sensor.ReadLoad();
            double ghz = _sensor.ReadGhz();

            if (double.IsNaN(celsius))
            {
                _lblTemp.Text = "--.-°C";
                _lblTemp.ForeColor = MutedColor;
                _lblState.Text = "读不到温度传感器";
                _lblState.ForeColor = MutedColor;
            }
            else
            {
                float c = (float)celsius;
                _lblTemp.Text = c.ToString("0.0") + "°C";
                Color col = Sparkline.ThresholdColor(c);
                _lblTemp.ForeColor = col;

                string title, hint;
                if (c < 60f) { title = "· 正常"; hint = ""; }
                else if (c < 75f) { title = "· 空载偏高"; hint = "  建议清灰换硅脂"; }
                else if (c < 88f) { title = "· 高温"; hint = "  负载下会降频"; }
                else { title = "· 临界"; hint = "  随时可能瞬间复位"; }

                _lblState.Text = title + hint;
                _lblState.ForeColor = col;
                _spark.Push(c);

                if (float.IsNaN(_peak) || c > _peak)
                {
                    _peak = c;
                    _peakAt = DateTime.Now;
                }
                _lblPeak.Text = "本次峰值 " + _peak.ToString("0.0") + "°C  (" + _peakAt.ToString("HH:mm:ss") + ")";

                if (c >= 88f && !_criticalNotified)
                {
                    _criticalNotified = true;
                    if (_tray != null)
                    {
                        _tray.BalloonTipTitle = "温度进入临界区";
                        _tray.BalloonTipText = _lblTemp.Text + " —— 这台机器可能瞬间复位，请先降低负载。";
                        _tray.ShowBalloonTip(4000);
                    }
                }
                else if (c < 85f && _criticalNotified)
                {
                    _criticalNotified = false;
                }

                if (_logging) WriteLog(celsius, load);
            }

            string clock = double.IsNaN(ghz) ? "N/A" : ghz.ToString("0.00") + " GHz";
            _lblDetail.Text = string.Format("负载 {0:0}%    频率 {1}    传感器 {2}",
                load, clock, _sensor.TempSource);
        }

        private void ToggleLogging()
        {
            if (_logging) StopLogging();
            else StartLogging();
        }

        private void StartLogging()
        {
            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                try { Directory.CreateDirectory(dir); }
                catch (Exception)
                {
                    dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "CpuTempMonitor", "logs");
                    Directory.CreateDirectory(dir);
                }

                _logPath = Path.Combine(dir, "cpu-temp-" + DateTime.Now.ToString("yyyyMMdd") + ".csv");
                RotateIfNeeded(_logPath);

                bool fresh = !File.Exists(_logPath) || new FileInfo(_logPath).Length == 0;
                _log = new StreamWriter(_logPath, true, new UTF8Encoding(false));
                _log.AutoFlush = true;
                if (fresh) _log.WriteLine("time,kelvin,celsius,load_percent,clock_ghz");

                _logging = true;
                _btnLog.Text = "■ 记录中";
                _btnLog.ForeColor = Color.FromArgb(255, 143, 122);
                _lblPath.Text = "取证日志：" + _logPath;
            }
            catch (Exception ex)
            {
                _logging = false;
                MessageBox.Show(this, "无法写入日志：" + ex.Message, "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static void RotateIfNeeded(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 5 * 1024 * 1024) return;
                string backup = path + ".1";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(path, backup);
            }
            catch (Exception) { }
        }

        private void StopLogging()
        {
            _logging = false;
            _btnLog.Text = "开始记录";
            _btnLog.ForeColor = TextColor;
            if (_log != null)
            {
                try { _log.Flush(); _log.Close(); } catch (Exception) { }
                _log = null;
            }
        }

        private void WriteLog(double celsius, double load)
        {
            if (_log == null) return;
            try
            {
                _log.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd HH:mm:ss},{1:0.00},{2:0.0},{3:0},{4:0.00}",
                    DateTime.Now, celsius + 273.15, celsius, load, _sensor.ReadGhz()));
            }
            catch (Exception) { StopLogging(); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _timer.Stop();
            StopLogging();
            _sensor.Dispose();
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            base.OnFormClosing(e);
        }
    }
}