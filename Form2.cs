using Form1;
using System;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;

namespace Spectrum_Analyzer
{
    public partial class Form2 : Form
    {
        public string ConnType { get; set; }
        public int ViSession { get; set; }
        public string[] FreqLabels { get; set; } = new string[8];
        public Devices ConnectedDevice { get; set; }
        public int RmSession { get; set; }

        private int _viSession = 0;
        private CancellationTokenSource _cts;
        private double _lastIntervalSec = 1.0;
        private DateTime _startTime;
        private TimeSpan _totalElapsed = TimeSpan.Zero;
        private System.Windows.Forms.Timer _elapsedTimer;

        private Chart[] _charts = new Chart[8];
        private Label[] _lblFreq = new Label[8];
        private Label[] _lblValue = new Label[8];
        private Label[] _lblMax = new Label[8];
        private double[] _maxValue = new double[8];

        public Form2()
        {
            InitializeComponent();
            this.BackColor = Color.Black;
            BuildUI();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _viSession = ViSession;
            _rmSession = RmSession;
            StartWatchdog();
        }

        // ════════════════════════════════════════════════════════
        // Start / Stop
        // ════════════════════════════════════════════════════════
        private void startAcquisitionToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            if (_cts != null)
            {
                _cts.Cancel();
                _cts = null;
                _elapsedTimer?.Stop();
                _totalElapsed += DateTime.Now - _startTime;
                var elapsed = _totalElapsed;
                toolStripTextBox2.Text = $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
                startAcquisitionToolStripMenuItem1.Text = "Start Acquisition";
                return;
            }

            // KHÔNG check _viSession == 0 ở đây nữa — watchdog lo việc reconnect
            // Chỉ check interval hợp lệ
            if (!double.TryParse(toolStripTextBox3.Text?.Trim(),
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double intervalSec) || intervalSec <= 0)
            {
                MessageBox.Show("❌ Invalid interval!", "Invalid Input",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            StartScanInternal(intervalSec);
        }

        private void StartScanInternal(double intervalSec)
        {
            _lastIntervalSec = intervalSec;
            for (int i = 0; i < 8; i++) _maxValue[i] = double.MinValue;

            if (_totalElapsed == TimeSpan.Zero)
                toolStripTextBox1.Text = DateTime.Now.ToString("HH:mm:ss  dd/MM/yyyy");
            else
                toolStripTextBox1.Text += $"  |  resumed {DateTime.Now:HH:mm:ss}";

            _startTime = DateTime.Now;

            if (_elapsedTimer == null)
            {
                _elapsedTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                _elapsedTimer.Tick += (s2, e2) =>
                {
                    var cur = _totalElapsed + (DateTime.Now - _startTime);
                    toolStripTextBox2.Text = $"{(int)cur.TotalHours:D2}:{cur.Minutes:D2}:{cur.Seconds:D2}";
                };
            }
            _elapsedTimer.Start();

            startAcquisitionToolStripMenuItem1.Text = "Stop Acquisition";
            _cts = new CancellationTokenSource();
            var tok = _cts.Token;
            Task.Run(() => ScanLoop(tok, intervalSec), tok);
        }

        // ════════════════════════════════════════════════════════
        // ScanLoop
        // ════════════════════════════════════════════════════════
        private void ScanLoop(CancellationToken token, double intervalSec)
        {
            int waitMs = Math.Max((int)(intervalSec * 1000), 100);

            while (!token.IsCancellationRequested)
            {
                // Nếu session chết, chờ watchdog reconnect
                if (_viSession == 0)
                {
                    Thread.Sleep(1000);
                    continue;
                }

                for (int i = 0; i < 8; i++)
                {
                    if (token.IsCancellationRequested) return;
                    if (_viSession == 0) break; // thoát vòng for, quay lại while để chờ

                    if (FreqLabels == null || i >= FreqLabels.Length) continue;
                    if (!double.TryParse(FreqLabels[i],
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out double freqMhz)) continue;

                    double? dbm = QueryDbm(freqMhz, token);
                    if (dbm == null) continue;

                    double val = dbm.Value;
                    DateTime now = DateTime.Now;
                    int idx = i;
                    if (val > _maxValue[idx]) _maxValue[idx] = val;
                    double maxVal = _maxValue[idx];

                    try { Invoke(new Action(() => UpdateChart(idx, now, val, maxVal, freqMhz))); }
                    catch { }

                    for (int w = 0; w < waitMs && !token.IsCancellationRequested; w += 50)
                        Thread.Sleep(50);
                }
            }
        }

        // ════════════════════════════════════════════════════════
        // QueryDbm
        // ════════════════════════════════════════════════════════
        private double? QueryDbm(double freqMhz, CancellationToken token)
        {
            const int MAX_RETRY = 2;
            for (int attempt = 0; attempt < MAX_RETRY; attempt++)
            {
                if (token.IsCancellationRequested) return null;
                try
                {
                    // Chỉ lock khi lấy vi, không lock toàn bộ quá trình SCPI
                    int vi;
                    lock (_visaLock) { vi = _viSession; }
                    if (vi == 0) { Thread.Sleep(500); continue; }

                    bool isLan = ConnectedDevice?.TypeConnection?.ToUpper() == "LAN"
                                 || ConnType?.ToUpper() == "LAN";
                    string sfx = isLan ? "\n" : "";

                    void Send(string cmd)
                    {
                        string f = cmd + sfx;
                        int st = visa32.viWrite(vi, f, f.Length, out _);
                        if (st < 0) throw new Exception($"viWrite 0x{st:X}");
                        Thread.Sleep(60);
                    }

                    Send($":SENS:FREQ:CENT {freqMhz}MHZ");
                    Send(":INIT:IMM");
                    Thread.Sleep(250);
                    Send(":CALC:MARK1:STAT ON");
                    Send(":CALC:MARK1:MAX");
                    Thread.Sleep(120);

                    string q = ":CALC:MARK1:Y?" + sfx;
                    visa32.viWrite(vi, q, q.Length, out _);
                    Thread.Sleep(120);

                    byte[] buf = new byte[64];
                    visa32.viRead(vi, buf, 64, out int cnt);
                    string resp = Encoding.ASCII.GetString(buf, 0, cnt).Trim();

                    if (double.TryParse(resp,
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out double val))
                        return val;

                    Thread.Sleep(150);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[QueryDbm] attempt {attempt + 1}: {ex.Message}");
                    if (attempt == MAX_RETRY - 1)
                    {
                        lock (_visaLock)
                        {
                            try { if (_viSession != 0) visa32.viClose(_viSession); } catch { }
                            _viSession = 0;
                        }
                    }
                    else Thread.Sleep(400 * (attempt + 1));
                }
            }
            return null;
        }

        // ════════════════════════════════════════════════════════
        // UpdateChart
        // ════════════════════════════════════════════════════════
        private void UpdateChart(int idx, DateTime time, double value, double maxVal, double freqMhz)
        {
            _lblFreq[idx].Text = $"Freq: {freqMhz:F0} MHz";
            _lblValue[idx].Text = $"Value: {value:F2} dBm";
            _lblMax[idx].Text = $"Max Value: {maxVal:F2} dBm";

            _lblFreq[idx].ForeColor = Color.White;
            _lblValue[idx].ForeColor = Color.LimeGreen;
            _lblMax[idx].ForeColor = Color.White;

            var s = _charts[idx].Series[0];
            s.Points.AddXY(time.ToOADate(), value);
            if (s.Points.Count > 300) s.Points.RemoveAt(0);

            var area = _charts[idx].ChartAreas[0];
            area.AxisX.IntervalType = DateTimeIntervalType.Seconds;
            area.RecalculateAxesScale();

            Task.Delay(300).ContinueWith(_ =>
            {
                try { Invoke(new Action(() => _lblValue[idx].ForeColor = Color.White)); } catch { }
            });
        }

        // ════════════════════════════════════════════════════════
        // BuildUI
        // ════════════════════════════════════════════════════════
        private void BuildUI()
        {
            for (int i = 0; i < 8; i++) _maxValue[i] = double.MinValue;

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 2,
                BackColor = Color.Black,
                Padding = new Padding(2),
                CellBorderStyle = TableLayoutPanelCellBorderStyle.None
            };
            for (int c = 0; c < 4; c++) table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
            for (int r = 0; r < 2; r++) table.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));

            for (int i = 0; i < 8; i++)
            {
                string freq = (FreqLabels != null && i < FreqLabels.Length) ? FreqLabels[i] : "";
                var cell = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, Margin = new Padding(1) };

                var chart = new Chart { Dock = DockStyle.Fill, BackColor = Color.Black };
                var area = new ChartArea("A") { BackColor = Color.Black };

                area.AxisY.LabelStyle.ForeColor = Color.White;
                area.AxisY.LabelStyle.Font = new Font("Consolas", 7);
                area.AxisY.LineColor = Color.FromArgb(70, 70, 70);
                area.AxisY.MajorGrid.LineDashStyle = ChartDashStyle.Dash;
                area.AxisY.MajorGrid.LineColor = Color.FromArgb(60, 255, 255, 255);
                area.AxisX.LabelStyle.Enabled = false;
                area.AxisX.LineColor = Color.FromArgb(70, 70, 70);
                area.AxisX.MajorGrid.LineDashStyle = ChartDashStyle.Dash;
                area.AxisX.MajorGrid.LineColor = Color.FromArgb(60, 255, 255, 255);
                area.AxisX.MajorTickMark.Enabled = false;
                area.BorderColor = Color.FromArgb(70, 70, 70);
                area.BorderWidth = 1;
                chart.ChartAreas.Add(area);
                chart.Legends.Clear();

                var s = new Series($"S{i}")
                {
                    ChartType = SeriesChartType.Line,
                    Color = Color.LimeGreen,
                    BorderWidth = 1,
                    ChartArea = "A",
                    XValueType = ChartValueType.DateTime,
                    MarkerStyle = MarkerStyle.Circle,
                    MarkerSize = 3,
                    MarkerColor = Color.LimeGreen,
                    MarkerBorderColor = Color.White,
                    MarkerBorderWidth = 1
                };
                chart.Series.Add(s);

                var infoPanel = new FlowLayoutPanel
                {
                    BackColor = Color.FromArgb(180, 20, 20, 20),
                    Padding = new Padding(4, 2, 4, 2),
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false
                };

                var lblFreq = new Label { Text = $"Freq: {freq} MHz", ForeColor = Color.White, BackColor = Color.Transparent, Font = new Font("Consolas", 8, FontStyle.Bold), AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
                var lblValue = new Label { Text = "Value:        dBm", ForeColor = Color.White, BackColor = Color.Transparent, Font = new Font("Consolas", 8, FontStyle.Bold), AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
                var lblMax = new Label { Text = "Max Value:        dBm", ForeColor = Color.White, BackColor = Color.Transparent, Font = new Font("Consolas", 8, FontStyle.Bold), AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
                var lblFn = new Label { Text = $"F{i + 1}", ForeColor = Color.Yellow, BackColor = Color.Transparent, Font = new Font("Consolas", 10, FontStyle.Bold), AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
                infoPanel.Controls.Add(lblFn);
                infoPanel.Controls.Add(lblMax);
                infoPanel.Controls.Add(lblValue);
                infoPanel.Controls.Add(lblFreq);

                cell.Controls.Add(chart);
                cell.Controls.Add(infoPanel);
                infoPanel.BringToFront();

                cell.Resize += (s2, e2) =>
                {
                    infoPanel.Location = new Point(cell.ClientSize.Width - infoPanel.Width - 2, 2);
                    infoPanel.BringToFront();
                };

                _charts[i] = chart;
                _lblFreq[i] = lblFreq;
                _lblValue[i] = lblValue;
                _lblMax[i] = lblMax;

                table.Controls.Add(cell, i % 4, i / 4);
            }

            Controls.Add(table);
            table.BringToFront();
        }

        // ════════════════════════════════════════════════════════
        // OnFormClosing
        // ════════════════════════════════════════════════════════
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _watchdogCts.Cancel();
            _cts?.Cancel();
            _watchdogTimer?.Dispose();
            _elapsedTimer?.Stop();
            _elapsedTimer?.Dispose();
            Thread.Sleep(300);
            base.OnFormClosing(e);
        }








        #region Auto-Reconnect Watchdog

        private int _rmSession = 0;
        private readonly object _visaLock = new object();
        private System.Threading.Timer _watchdogTimer;
        private volatile bool _isReconnecting = false;

        private void StartWatchdog()
        {
            _watchdogTimer?.Dispose();
            _watchdogTimer = new System.Threading.Timer(_ => WatchdogTick(), null,
                TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }

        private void WatchdogTick()
        {
            if (_isReconnecting) return;
            if (_viSession != 0) return; // session đang tốt, ScanLoop tự báo lỗi nếu chết

            DoReconnect();
        }
        // Thêm field
        private CancellationTokenSource _watchdogCts = new CancellationTokenSource();
        // Sửa DoReconnect — thêm token vào while
        private void DoReconnect()
        {
            if (_isReconnecting) return;
            _isReconnecting = true;

            var token = _watchdogCts.Token; // ← lấy token

            Task.Run(() =>
            {
                try
                {
                    lock (_visaLock)
                    {
                        try { if (_viSession != 0) { visa32.viClose(_viSession); _viSession = 0; } } catch { }
                        try { if (_rmSession != 0) { visa32.viClose(_rmSession); _rmSession = 0; } } catch { }
                    }

                    while (!token.IsCancellationRequested) // ← dừng khi Form đóng
                    {
                        if (ConnectedDevice == null) return;
                        try
                        {
                            int rm = 0, vi = 0;
                            if (visa32.viOpenDefaultRM(out rm) < 0) { Thread.Sleep(2000); continue; }
                            if (visa32.viOpen(rm, ConnectedDevice.Resource, 0, 5000, out vi) < 0)
                            { visa32.viClose(rm); Thread.Sleep(2000); continue; }

                            bool isLan = ConnectedDevice.TypeConnection?.ToUpper() == "LAN";
                            visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                            if (isLan)
                            {
                                visa32.viSetAttribute(vi, 0x3FFF0038, 1);
                                visa32.viSetAttribute(vi, 0x3FFF0018, '\n');
                                visa32.viSetAttribute(vi, 0x3FFF0029, 1);
                            }

                            string q = "*IDN?" + (isLan ? "\n" : "");
                            visa32.viWrite(vi, q, q.Length, out _);
                            Thread.Sleep(300);
                            byte[] buf = new byte[128];
                            visa32.viRead(vi, buf, 128, out int cnt);
                            if (cnt == 0)
                            { visa32.viClose(vi); visa32.viClose(rm); Thread.Sleep(2000); continue; }

                            string sfx = isLan ? "\n" : "";
                            void Send(string cmd) { string f = cmd + sfx; visa32.viWrite(vi, f, f.Length, out _); Thread.Sleep(100); }
                            Send(":INIT:CONT ON");
                            Send(":CALC:MARK1:STAT ON");

                            lock (_visaLock) { _viSession = vi; _rmSession = rm; ViSession = vi; }
                            System.Diagnostics.Debug.WriteLine("[Watchdog] Reconnected OK");
                            return;
                        }
                        catch { Thread.Sleep(2000); }
                    }
                }
                finally { _isReconnecting = false; }
            });
        }

        #endregion
    }
}