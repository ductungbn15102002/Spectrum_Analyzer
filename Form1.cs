using Form1;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Spectrum_Analyzer
{
    public partial class Form1 : Form
    {
        public Form1()
        {
            InitializeComponent();
            LoadTreeView();
            StartAutoReconnect();
            InitializeControls();







        }

        #region 1 - Tự động quét thiết bị
        private List<Devices> _scannedDevices = new List<Devices>();
        private bool _isScanning = false;
        private void Form1_Load(object sender, EventArgs e)
        {
            if (_isScanning) return;
            _isScanning = true;
            kryptonButton1.Enabled = false;

            Task.Run(() =>
            {
                var found = new List<Devices>();

                // ════════════════════════════════
                // 1. GPIB SCAN
                // ════════════════════════════════
                try
                {
                    int rm = 0;
                    if (visa32.viOpenDefaultRM(out rm) >= 0)
                    {
                        int findList = 0, retCount = 0;
                        byte[] descBuf = new byte[512];
                        int status = visa32.viFindRsrc(rm, "GPIB?*INSTR", out findList, out retCount, descBuf);

                        while (status >= 0 && retCount > 0)
                        {
                            string resource = Encoding.ASCII.GetString(descBuf).TrimEnd('\0').Trim();
                            var match = System.Text.RegularExpressions.Regex.Match(
                                resource, @"GPIB(\d+)::(\d+)::INSTR",
                                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                            if (match.Success)
                            {
                                int vi = 0;
                                try
                                {
                                    if (visa32.viOpen(rm, resource, 0, 5000, out vi) >= 0)
                                    {
                                        visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                                        string cmd = "*IDN?";
                                        visa32.viWrite(vi, cmd, cmd.Length, out _);
                                        System.Threading.Thread.Sleep(300);
                                        byte[] buf = new byte[512];
                                        visa32.viRead(vi, buf, 512, out int cnt);
                                        string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();

                                        if (!string.IsNullOrEmpty(idn))
                                        {
                                            found.Add(new Devices
                                            {
                                                Model = idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn,
                                                TypeConnection = "GPIB",
                                                Address = match.Groups[2].Value,
                                                Resource = resource,
                                                Port = 0,
                                                BoardIndex = int.Parse(match.Groups[1].Value),
                                                IsConnected = false,
                                                ConnectionStatus = "Disconnected"
                                            });
                                        }
                                    }
                                }
                                catch { }
                                finally { try { if (vi != 0) visa32.viClose(vi); } catch { } }
                            }

                            if (--retCount > 0) status = visa32.viFindNext(findList, descBuf);
                            else break;
                        }

                        try { if (findList != 0) visa32.viClose(findList); } catch { }
                        visa32.viClose(rm);
                    }
                }
                catch { }

                // ════════════════════════════════
                // 2. LAN SCAN — helpers
                // ════════════════════════════════
                bool IsPortOpen(string host, int port, int ms)
                {
                    try
                    {
                        using (var tcp = new System.Net.Sockets.TcpClient())
                        {
                            var ar = tcp.BeginConnect(host, port, null, null);
                            if (ar.AsyncWaitHandle.WaitOne(ms) && tcp.Connected)
                            { tcp.EndConnect(ar); return true; }
                            try { tcp.EndConnect(ar); } catch { }
                        }
                    }
                    catch { }
                    return false;
                }

                List<string> GetArpTable()
                {
                    var list = new List<string>();
                    try
                    {
                        var p = new System.Diagnostics.Process
                        {
                            StartInfo = new System.Diagnostics.ProcessStartInfo("arp", "-a")
                            {
                                RedirectStandardOutput = true,
                                UseShellExecute = false,
                                CreateNoWindow = true
                            }
                        };
                        p.Start();
                        foreach (string line in p.StandardOutput.ReadToEnd().Split('\n'))
                        {
                            var parts = line.Trim().Split(
                                new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && System.Net.IPAddress.TryParse(parts[0], out _))
                            {
                                string ip = parts[0];
                                if (!ip.StartsWith("224.") && !ip.StartsWith("239.") &&
                                    !ip.StartsWith("255.") && ip != "0.0.0.0")
                                    list.Add(ip);
                            }
                        }
                        p.WaitForExit();
                    }
                    catch { }
                    return list;
                }

                string TryRawTcp(string ip, int port)
                {
                    try
                    {
                        using (var tcp = new System.Net.Sockets.TcpClient())
                        {
                            tcp.ReceiveTimeout = tcp.SendTimeout = 3000;
                            var ar = tcp.BeginConnect(ip, port, null, null);
                            if (!ar.AsyncWaitHandle.WaitOne(3000)) return null;
                            tcp.EndConnect(ar);
                            using (var stream = tcp.GetStream())
                            {
                                stream.ReadTimeout = stream.WriteTimeout = 3000;
                                foreach (string cmd in new[] { "*IDN?\n", "*IDN?\r\n", "*IDN?" })
                                {
                                    try
                                    {
                                        byte[] send = Encoding.ASCII.GetBytes(cmd);
                                        stream.Write(send, 0, send.Length);
                                        stream.Flush();
                                        System.Threading.Thread.Sleep(300);
                                        byte[] recv = new byte[1024];
                                        int n = 0;
                                        Task.Run(() =>
                                        {
                                            try { n = stream.Read(recv, 0, recv.Length); } catch { }
                                        }).Wait(2000);
                                        if (n > 0)
                                        {
                                            string idn = Encoding.ASCII.GetString(recv, 0, n).Trim();
                                            if (!string.IsNullOrEmpty(idn))
                                                return idn.Split(',').Length >= 2
                                                    ? idn.Split(',')[1].Trim() : idn;
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                    catch { }
                    return null;
                }

                string TryVisaSocket(string ip, int port)
                {
                    int rm = 0, vi = 0;
                    try
                    {
                        if (visa32.viOpenDefaultRM(out rm) < 0) return null;
                        if (visa32.viOpen(rm, $"TCPIP0::{ip}::{port}::SOCKET", 0, 5000, out vi) < 0) return null;
                        visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                        visa32.viSetAttribute(vi, 0x3FFF0038, 1);
                        visa32.viSetAttribute(vi, 0x3FFF0018, '\n');
                        string cmd = "*IDN?\n";
                        visa32.viWrite(vi, cmd, cmd.Length, out _);
                        System.Threading.Thread.Sleep(200);
                        byte[] buf = new byte[1024];
                        visa32.viRead(vi, buf, 1024, out int cnt);
                        string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();
                        if (!string.IsNullOrEmpty(idn))
                            return idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn;
                    }
                    catch { }
                    finally
                    {
                        try { if (vi != 0) visa32.viClose(vi); } catch { }
                        try { if (rm != 0) visa32.viClose(rm); } catch { }
                    }
                    return null;
                }

                string TryVisaInstr(string ip)
                {
                    int rm = 0, vi = 0;
                    try
                    {
                        if (visa32.viOpenDefaultRM(out rm) < 0) return null;
                        if (visa32.viOpen(rm, $"TCPIP0::{ip}::inst0::INSTR", 0, 5000, out vi) < 0) return null;
                        visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                        string cmd = "*IDN?";
                        visa32.viWrite(vi, cmd, cmd.Length, out _);
                        System.Threading.Thread.Sleep(200);
                        byte[] buf = new byte[1024];
                        visa32.viRead(vi, buf, 1024, out int cnt);
                        string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();
                        if (!string.IsNullOrEmpty(idn))
                            return idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn;
                    }
                    catch { }
                    finally
                    {
                        try { if (vi != 0) visa32.viClose(vi); } catch { }
                        try { if (rm != 0) visa32.viClose(rm); } catch { }
                    }
                    return null;
                }

                string TryVisaFind(string ip)
                {
                    int rm = 0, findList = 0;
                    try
                    {
                        if (visa32.viOpenDefaultRM(out rm) < 0) return null;
                        byte[] descBuf = new byte[512];
                        int retCount = 0;
                        int status = visa32.viFindRsrc(rm, $"TCPIP?*{ip}?*INSTR", out findList, out retCount, descBuf);
                        if (status < 0 || retCount == 0)
                            status = visa32.viFindRsrc(rm, "TCPIP?*INSTR", out findList, out retCount, descBuf);
                        if (status >= 0 && retCount > 0)
                        {
                            string resource = Encoding.ASCII.GetString(descBuf).TrimEnd('\0').Trim();
                            int vi = 0;
                            try
                            {
                                if (visa32.viOpen(rm, resource, 0, 5000, out vi) >= 0)
                                {
                                    visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                                    string cmd = "*IDN?";
                                    visa32.viWrite(vi, cmd, cmd.Length, out _);
                                    System.Threading.Thread.Sleep(200);
                                    byte[] buf = new byte[1024];
                                    visa32.viRead(vi, buf, 1024, out int cnt);
                                    string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();
                                    if (!string.IsNullOrEmpty(idn))
                                        return idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn;
                                }
                            }
                            finally { try { if (vi != 0) visa32.viClose(vi); } catch { } }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { if (findList != 0) visa32.viClose(findList); } catch { }
                        try { if (rm != 0) visa32.viClose(rm); } catch { }
                    }
                    return null;
                }

                (string model, int port) TryAllPorts(string ip)
                {
                    foreach (int port in new[] { 5025, 5555, 5024, 5026, 1234, 3490, 7000, 9221 })
                    {
                        if (!IsPortOpen(ip, port, 400)) continue;
                        string m = TryRawTcp(ip, port) ?? TryVisaSocket(ip, port);
                        if (!string.IsNullOrEmpty(m)) return (m, port);
                    }
                    return (null, 0);
                }

                (string model, int port) TryGetModelAll(string ip, int detectedPort)
                {
                    string model = TryRawTcp(ip, detectedPort)
                                ?? TryVisaSocket(ip, detectedPort)
                                ?? TryVisaInstr(ip)
                                ?? TryVisaFind(ip);
                    if (!string.IsNullOrEmpty(model)) return (model, detectedPort);
                    return TryAllPorts(ip);
                }

                // ── Scan từng NIC ──
                try
                {
                    foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        bool isWired =
                            ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                            ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet ||
                            ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT;
                        if (!isWired || ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                            continue;

                        foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (unicast.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                                continue;
                            string localIp = unicast.Address.ToString();
                            if (localIp.StartsWith("169.254")) continue;

                            string subnet = string.Join(".", localIp.Split('.').Take(3));

                            // Ping flood → populate ARP
                            var pings = new List<Task>();
                            for (int i = 1; i <= 254; i++)
                            {
                                string t = $"{subnet}.{i}";
                                pings.Add(Task.Run(() =>
                                {
                                    try { new System.Net.NetworkInformation.Ping().Send(t, 100); } catch { }
                                }));
                            }
                            Task.WaitAll(pings.ToArray(), 3000);

                            foreach (string arpIp in GetArpTable())
                            {
                                if (!arpIp.StartsWith(subnet) || arpIp == localIp) continue;
                                if (found.Any(d => d.TypeConnection == "LAN" && d.Address == arpIp)) continue;

                                int detectedPort = 0;
                                if (IsPortOpen(arpIp, 5025, 400)) detectedPort = 5025;
                                else if (IsPortOpen(arpIp, 5555, 400)) detectedPort = 5555;
                                if (detectedPort == 0) continue;

                                var (model, port) = TryGetModelAll(arpIp, detectedPort);

                                found.Add(new Devices
                                {
                                    Model = !string.IsNullOrEmpty(model) ? model : "Unknown (IDN failed)",
                                    TypeConnection = "LAN",
                                    Address = arpIp,
                                    Resource = $"TCPIP0::{arpIp}::{port}::SOCKET",
                                    Port = port,
                                    BoardIndex = -1,
                                    IsConnected = false,
                                    ConnectionStatus = "Disconnected"
                                });
                            }
                        }
                    }
                }
                catch { }

                // ════════════════════════════════
                // 3. Về UI thread
                // ════════════════════════════════
                Invoke(new Action(() =>
                {
                    _isScanning = false;
                    kryptonButton1.Enabled = true;

                    if (found.Count == 0)
                    {
                        MessageBox.Show(
                            "⚠️ No device found.\n\nPlease check connections and drivers.",
                            "Not Found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    // ── Lưu vào _scannedDevices ──
                    _scannedDevices = found;

                    // ── Cập nhật ComboBox ──
                    comboBox1.Items.Clear();
                    comboBox2.Items.Clear();
                    comboBox3.Items.Clear();

                    foreach (var dev in found)
                    {
                        if (!comboBox1.Items.Contains(dev.Model)) comboBox1.Items.Add(dev.Model);
                        if (!comboBox2.Items.Contains(dev.TypeConnection)) comboBox2.Items.Add(dev.TypeConnection);
                        if (!comboBox3.Items.Contains(dev.Address)) comboBox3.Items.Add(dev.Address);
                    }

                    if (comboBox1.Items.Count > 0) comboBox1.SelectedIndex = 0;
                    if (comboBox2.Items.Count > 0) comboBox2.SelectedIndex = 0;
                    if (comboBox3.Items.Count > 0) comboBox3.SelectedIndex = 0;

                    // ── Hiển thị kết quả ──
                    var sb = new StringBuilder();
                    foreach (var dev in found)
                        sb.AppendLine(dev.TypeConnection == "GPIB"
                            ? $"[GPIB] Board:{dev.BoardIndex} Addr:{dev.Address} | {dev.Model}"
                            : $"[LAN]  IP:{dev.Address} Port:{dev.Port} | {dev.Model}");

                    MessageBox.Show(
                        $"✅ Found {found.Count} device(s):\n\n{sb}",
                        "Scan Result", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }));
            });
        }

        private void comboBox3_SelectedIndexChanged(object sender, EventArgs e)
        {
            var dev = _scannedDevices.FirstOrDefault(d => d.Address == comboBox3.Text);
            if (dev == null) return;
            comboBox1.Text = dev.Model;
            comboBox2.Text = dev.TypeConnection;
        }



        #endregion



        #region 2- kết nối tới thiết bị 
        private void kryptonButton1_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(comboBox1.Text) ||
               string.IsNullOrWhiteSpace(comboBox2.Text) ||
               string.IsNullOrWhiteSpace(comboBox3.Text))
            {
                MessageBox.Show("Please select Model, Connection Type and Address completely!",
                    "Missing Information", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string selectedModel = comboBox1.Text.Trim();
            string connType = comboBox2.Text.Trim().ToUpper();
            string selectedAddress = comboBox3.Text.Trim();

            var dev = _scannedDevices.FirstOrDefault(d =>
                d.Address == selectedAddress &&
                d.TypeConnection.ToUpper() == connType);

            if (dev == null)
            {
                MessageBox.Show("❌ Device not found in scan list.\n\nPlease scan again.",
                    "Not Found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // ── Verify live connection ──
            string liveModel = null;
            string resource = null;

            if (connType == "GPIB")
            {
                int rmT = 0, viT = 0;
                try
                {
                    if (visa32.viOpenDefaultRM(out rmT) >= 0 &&
                        visa32.viOpen(rmT, dev.Resource, 0, 5000, out viT) >= 0)
                    {
                        visa32.viSetAttribute(viT, visa32.VI_ATTR_TMO_VALUE, 5000);
                        string cmd = "*IDN?";
                        visa32.viWrite(viT, cmd, cmd.Length, out _);
                        System.Threading.Thread.Sleep(300);
                        byte[] buf = new byte[512];
                        visa32.viRead(viT, buf, 512, out int cnt);
                        string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();
                        if (!string.IsNullOrEmpty(idn))
                        {
                            liveModel = idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn;
                            resource = dev.Resource;
                        }
                    }
                }
                catch { }
                finally
                {
                    try { if (viT != 0) visa32.viClose(viT); } catch { }
                    try { if (rmT != 0) visa32.viClose(rmT); } catch { }
                }
            }
            else // LAN
            {
                foreach (string res in new[]
                {
            $"TCPIP0::{selectedAddress}::{dev.Port}::SOCKET",
            $"TCPIP0::{selectedAddress}::5025::SOCKET",
            $"TCPIP0::{selectedAddress}::5555::SOCKET",
            $"TCPIP0::{selectedAddress}::inst0::INSTR"
        })
                {
                    int rmT = 0, viT = 0;
                    try
                    {
                        if (visa32.viOpenDefaultRM(out rmT) < 0) continue;
                        if (visa32.viOpen(rmT, res, 0, 5000, out viT) < 0)
                        {
                            visa32.viClose(rmT);
                            continue;
                        }

                        visa32.viSetAttribute(viT, visa32.VI_ATTR_TMO_VALUE, 5000);
                        visa32.viSetAttribute(viT, 0x3FFF0038, 1);
                        visa32.viSetAttribute(viT, 0x3FFF0018, '\n');
                        visa32.viSetAttribute(viT, 0x3FFF0029, 1);

                        string cmd = "*IDN?\n";
                        visa32.viWrite(viT, cmd, cmd.Length, out _);
                        System.Threading.Thread.Sleep(200);

                        byte[] buf = new byte[512];
                        visa32.viRead(viT, buf, 512, out int cnt);
                        string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();

                        if (!string.IsNullOrEmpty(idn))
                        {
                            liveModel = idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn;
                            resource = res;
                            visa32.viClose(viT); viT = 0;
                            visa32.viClose(rmT); rmT = 0;
                            break;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { if (viT != 0) visa32.viClose(viT); } catch { }
                        try { if (rmT != 0) visa32.viClose(rmT); } catch { }
                    }
                }
            }

            if (string.IsNullOrEmpty(liveModel))
            {
                MessageBox.Show(
                    $"❌ Cannot connect to the device via {connType} - {selectedAddress}!\n\nThis method is currently not working.",
                    "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!liveModel.Equals(selectedModel, StringComparison.OrdinalIgnoreCase) &&
                !liveModel.Contains(selectedModel) && !selectedModel.Contains(liveModel))
            {
                MessageBox.Show(
                    $"⚠️ Model mismatch!\n\nSelected: {selectedModel}\nActual: {liveModel}\n\nPlease check again.",
                    "Model Mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // ── Đóng session cũ ──
            try { if (_visaVi != 0) { visa32.viClose(_visaVi); _visaVi = 0; } } catch { }
            try { if (_visaRm != 0) { visa32.viClose(_visaRm); _visaRm = 0; } } catch { }

            // ── Mở session chính thức ──
            if (visa32.viOpenDefaultRM(out _visaRm) != 0)
            {
                MessageBox.Show("Cannot open Resource Manager!", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            int status = visa32.viOpen(_visaRm, resource, 0, 10000, out _visaVi);
            if (status != 0)
            {
                MessageBox.Show("Connection failed: 0x" + status.ToString("X"),
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            visa32.viSetAttribute(_visaVi, visa32.VI_ATTR_TMO_VALUE, 30000);
            if (connType == "LAN")
            {
                visa32.viSetAttribute(_visaVi, 0x3FFF0038, 1);
                visa32.viSetAttribute(_visaVi, 0x3FFF0018, '\n');
                visa32.viSetAttribute(_visaVi, 0x3FFF0029, 1);
            }

            dev.IsConnected = true;
            dev.ConnectionStatus = "Ready";
            dev.LastConnectedAt = DateTime.Now;
            dev.Resource = resource;
            _connectedDevice = dev;

            try
            {
                SendCmd("*RST");
                System.Threading.Thread.Sleep(2000);

                SendCmd(":SENS:FREQ:CENT 13.255e9");
                SendCmd(":SENS:FREQ:SPAN 1e3");
                SendCmd(":SENS:BAND:RES 30");
                SendCmd(":SENS:BAND:VID 30");
                SendCmd(":DISP:WIND:TRAC:Y:RLEV -60");
                SendCmd(":SENS:POW:ATT 10");
                SendCmd(":DISP:WIND:TRAC:Y:PDIV 10");
                SendCmd(":CALC:MARK1:STAT OFF");
                SendCmd(":SENS:DET:FUNC NORM");
                SendCmd(":TRAC1:TYPE WRIT");
                SendCmd(":INIT:CONT ON");

                MessageBox.Show(
                    $"✅ Connection & configuration successful!\n\nModel  : {liveModel}\nType   : {connType}\nAddress: {resource}",
                    "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
                OnConnectedSuccessfully(dev);
            }
            catch (Exception ex)
            {
                dev.ConnectionStatus = "Error";
                dev.LastErrorMessage = ex.Message;
                MessageBox.Show($"⚠️ Connection OK but error while sending commands:\n{ex.Message}",
                    "SCPI Command Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        private int _visaRm = 0;
        private int _visaVi = 0;
        private Devices _connectedDevice = null;
        private void SendCmd(string cmd)
        {
            string s = cmd + "\n";
            visa32.viWrite(_visaVi, s, s.Length, out _);
            System.Threading.Thread.Sleep(200);
        }

        #endregion



        #region 3- resfresh lại toàn bộ cổng kết nối của thiết bị
        private void refreshConnectionsGatesToolStripMenuItem_Click(object sender, EventArgs e)
        {

            // ── Clear %APPDATA%\SpectrumAnalyzer ──
            try
            {
                string appFolder = Path.GetDirectoryName(AppDataPath);
                if (Directory.Exists(appFolder))
                {
                    Directory.Delete(appFolder, recursive: true);
                    LoadTreeView(); // cập nhật lại TreeView sau khi xóa
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"⚠️ Cannot clear information connections:\n{ex.Message}",
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            // Nếu chưa có thiết bị → tự động quét trước, rồi thoát (sau khi quét xong user sẽ connect rồi gọi lại)
            if (_connectedDevice == null || _visaVi == 0)
            {
                if (_isScanning) return;
                _isScanning = true;
                kryptonButton1.Enabled = false;

                Task.Run(() =>
                {
                    var found = new List<Devices>();

                    // GPIB SCAN
                    try
                    {
                        int rm = 0;
                        if (visa32.viOpenDefaultRM(out rm) >= 0)
                        {
                            int findList = 0, retCount = 0;
                            byte[] descBuf = new byte[512];
                            int status = visa32.viFindRsrc(rm, "GPIB?*INSTR", out findList, out retCount, descBuf);
                            while (status >= 0 && retCount > 0)
                            {
                                string resource = Encoding.ASCII.GetString(descBuf).TrimEnd('\0').Trim();
                                var match = System.Text.RegularExpressions.Regex.Match(
                                    resource, @"GPIB(\d+)::(\d+)::INSTR",
                                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (match.Success)
                                {
                                    int vi = 0;
                                    try
                                    {
                                        if (visa32.viOpen(rm, resource, 0, 5000, out vi) >= 0)
                                        {
                                            visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 5000);
                                            string cmd = "*IDN?";
                                            visa32.viWrite(vi, cmd, cmd.Length, out _);
                                            System.Threading.Thread.Sleep(300);
                                            byte[] buf = new byte[512];
                                            visa32.viRead(vi, buf, 512, out int cnt);
                                            string idn = Encoding.ASCII.GetString(buf, 0, cnt).Trim();
                                            if (!string.IsNullOrEmpty(idn))
                                                found.Add(new Devices
                                                {
                                                    Model = idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : idn,
                                                    TypeConnection = "GPIB",
                                                    Address = match.Groups[2].Value,
                                                    Resource = resource,
                                                    Port = 0,
                                                    BoardIndex = int.Parse(match.Groups[1].Value),
                                                    IsConnected = false,
                                                    ConnectionStatus = "Disconnected"
                                                });
                                        }
                                    }
                                    catch { }
                                    finally { try { if (vi != 0) visa32.viClose(vi); } catch { } }
                                }
                                if (--retCount > 0) status = visa32.viFindNext(findList, descBuf);
                                else break;
                            }
                            try { if (findList != 0) visa32.viClose(findList); } catch { }
                            visa32.viClose(rm);
                        }
                    }
                    catch { }

                    // LAN SCAN
                    bool IsPortOpen(string host, int port, int ms)
                    {
                        try
                        {
                            using (var tcp = new System.Net.Sockets.TcpClient())
                            {
                                var ar = tcp.BeginConnect(host, port, null, null);
                                if (ar.AsyncWaitHandle.WaitOne(ms) && tcp.Connected)
                                { tcp.EndConnect(ar); return true; }
                                try { tcp.EndConnect(ar); } catch { }
                            }
                        }
                        catch { }
                        return false;
                    }

                    List<string> GetArpTable()
                    {
                        var list = new List<string>();
                        try
                        {
                            var p = new System.Diagnostics.Process
                            {
                                StartInfo = new System.Diagnostics.ProcessStartInfo("arp", "-a")
                                {
                                    RedirectStandardOutput = true,
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                }
                            };
                            p.Start();
                            foreach (string line in p.StandardOutput.ReadToEnd().Split('\n'))
                            {
                                var parts = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 2 && System.Net.IPAddress.TryParse(parts[0], out _))
                                {
                                    string ip = parts[0];
                                    if (!ip.StartsWith("224.") && !ip.StartsWith("239.") &&
                                        !ip.StartsWith("255.") && ip != "0.0.0.0")
                                        list.Add(ip);
                                }
                            }
                            p.WaitForExit();
                        }
                        catch { }
                        return list;
                    }

                    try
                    {
                        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                        {
                            bool isWired =
                                ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                                ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet ||
                                ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT;
                            if (!isWired || ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                                continue;

                            foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                            {
                                if (unicast.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                                string localIp = unicast.Address.ToString();
                                if (localIp.StartsWith("169.254")) continue;
                                string subnet = string.Join(".", localIp.Split('.').Take(3));

                                var pings = new List<Task>();
                                for (int i = 1; i <= 254; i++)
                                {
                                    string t = $"{subnet}.{i}";
                                    pings.Add(Task.Run(() => { try { new System.Net.NetworkInformation.Ping().Send(t, 100); } catch { } }));
                                }
                                Task.WaitAll(pings.ToArray(), 3000);

                                foreach (string arpIp in GetArpTable())
                                {
                                    if (!arpIp.StartsWith(subnet) || arpIp == localIp) continue;
                                    if (found.Any(d => d.TypeConnection == "LAN" && d.Address == arpIp)) continue;

                                    int detectedPort = 0;
                                    if (IsPortOpen(arpIp, 5025, 400)) detectedPort = 5025;
                                    else if (IsPortOpen(arpIp, 5555, 400)) detectedPort = 5555;
                                    if (detectedPort == 0) continue;

                                    found.Add(new Devices
                                    {
                                        Model = "Unknown (IDN pending)",
                                        TypeConnection = "LAN",
                                        Address = arpIp,
                                        Resource = $"TCPIP0::{arpIp}::{detectedPort}::SOCKET",
                                        Port = detectedPort,
                                        BoardIndex = -1,
                                        IsConnected = false,
                                        ConnectionStatus = "Disconnected"
                                    });
                                }
                            }
                        }
                    }
                    catch { }

                    Invoke(new Action(() =>
                    {
                        _isScanning = false;
                        kryptonButton1.Enabled = true;

                        if (found.Count == 0)
                        {
                            MessageBox.Show("⚠️ No device found.\n\nPlease check connections and drivers.",
                                "Not Found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        _scannedDevices = found;
                        comboBox1.Items.Clear(); comboBox2.Items.Clear(); comboBox3.Items.Clear();
                        foreach (var dev in found)
                        {
                            if (!comboBox1.Items.Contains(dev.Model)) comboBox1.Items.Add(dev.Model);
                            if (!comboBox2.Items.Contains(dev.TypeConnection)) comboBox2.Items.Add(dev.TypeConnection);
                            if (!comboBox3.Items.Contains(dev.Address)) comboBox3.Items.Add(dev.Address);
                        }
                        if (comboBox1.Items.Count > 0) comboBox1.SelectedIndex = 0;
                        if (comboBox2.Items.Count > 0) comboBox2.SelectedIndex = 0;
                        if (comboBox3.Items.Count > 0) comboBox3.SelectedIndex = 0;

                        var sb = new StringBuilder();
                        foreach (var dev in found)
                            sb.AppendLine(dev.TypeConnection == "GPIB"
                                ? $"[GPIB] Board:{dev.BoardIndex} Addr:{dev.Address} | {dev.Model}"
                                : $"[LAN]  IP:{dev.Address} Port:{dev.Port} | {dev.Model}");

                        MessageBox.Show($"✅ Scan complete. Found {found.Count} device(s):\n\n{sb}",
                            "Scan Result", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }));
                });

                return; // ← dừng, không chạy tiếp logic toggle bên dưới
            }

            // ════════════════════════════════════════════════
            // Có thiết bị rồi → giữ nguyên logic toggle cũ
            // ════════════════════════════════════════════════
            try
            {
                if (_connectedDevice.IsConnected)
                {
                    SendCmd(":INIT:CONT OFF");
                    SendCmd("*RST");

                    visa32.viClose(_visaVi); _visaVi = 0;
                    visa32.viClose(_visaRm); _visaRm = 0;

                    _connectedDevice.IsConnected = false;
                    _connectedDevice.ConnectionStatus = "Disconnected";

                    MessageBox.Show($"🔴 Backup Default Settings of {_connectedDevice.Model}",
                        "Setting", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    if (visa32.viOpenDefaultRM(out _visaRm) < 0 ||
                        visa32.viOpen(_visaRm, _connectedDevice.Resource, 0, 10000, out _visaVi) < 0)
                    {
                        MessageBox.Show("❌ Reconnect failed!", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    visa32.viSetAttribute(_visaVi, visa32.VI_ATTR_TMO_VALUE, 30000);
                    if (_connectedDevice.TypeConnection == "LAN")
                    {
                        visa32.viSetAttribute(_visaVi, 0x3FFF0038, 1);
                        visa32.viSetAttribute(_visaVi, 0x3FFF0018, '\n');
                        visa32.viSetAttribute(_visaVi, 0x3FFF0029, 1);
                    }

                    SendCmd("*RST");
                    System.Threading.Thread.Sleep(2000);
                    SendCmd(":SENS:FREQ:CENT 13.255e9");
                    SendCmd(":SENS:FREQ:SPAN 1e3");
                    SendCmd(":SENS:BAND:RES 30");
                    SendCmd(":SENS:BAND:VID 30");
                    SendCmd(":DISP:WIND:TRAC:Y:RLEV -60");
                    SendCmd(":SENS:POW:ATT 10");
                    SendCmd(":DISP:WIND:TRAC:Y:PDIV 10");
                    SendCmd(":CALC:MARK1:STAT OFF");
                    SendCmd(":SENS:DET:FUNC NORM");
                    SendCmd(":TRAC1:TYPE WRIT");
                    SendCmd(":INIT:CONT ON");

                    _connectedDevice.IsConnected = true;
                    _connectedDevice.ConnectionStatus = "Connected";
                    _connectedDevice.LastConnectedAt = DateTime.Now;

                    MessageBox.Show($"🟢 Device resumed: {_connectedDevice.Model}",
                        "Connected", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                _connectedDevice.ConnectionStatus = "Error";
                MessageBox.Show($"⚠️ Error: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        #endregion






        #region 4 - Lưu JSON & TreeView & Auto-Reconnect
        private bool TryConnectGpib(Devices dev)
        {
            try
            {
                if (visa32.viOpenDefaultRM(out _visaRm) < 0) return false;
                if (visa32.viOpen(_visaRm, dev.Resource, 0, 5000, out _visaVi) < 0) return false;
                visa32.viSetAttribute(_visaVi, visa32.VI_ATTR_TMO_VALUE, 5000);
                return true;
            }
            catch { return false; }
        }

        private bool TryConnectLan(string ip, string resource)
        {
            try
            {
                if (visa32.viOpenDefaultRM(out _visaRm) < 0) return false;
                if (visa32.viOpen(_visaRm, resource, 0, 5000, out _visaVi) < 0) return false;
                visa32.viSetAttribute(_visaVi, visa32.VI_ATTR_TMO_VALUE, 5000);
                if (resource.Contains("SOCKET"))
                {
                    visa32.viSetAttribute(_visaVi, 0x3FFF0038, 1);
                    visa32.viSetAttribute(_visaVi, 0x3FFF0018, '\n');
                }
                return true;
            }
            catch { return false; }
        }
        // ── Hằng số ──
        private static readonly string AppDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SpectrumAnalyzer", "devices.json");

        private System.Threading.Timer _reconnectTimer;

        // ── Gọi sau khi kết nối thành công (thêm vào cuối kryptonRibbonGroupButton1_Click, trước MessageBox thành công) ──
        private void OnConnectedSuccessfully(Devices dev)
        {
            SaveDeviceToJson(dev);
            LoadTreeView();
            StartAutoReconnect();
        }

        // ── Lưu thiết bị vào JSON (bỏ qua nếu đã tồn tại) ──
        private void SaveDeviceToJson(Devices dev)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppDataPath));
                var list = LoadDevicesFromJson();
                bool exists = list.Any(d => d.Model == dev.Model &&
                                            d.TypeConnection == dev.TypeConnection &&
                                            d.Address == dev.Address);
                if (!exists)
                {
                    list.Add(new Devices
                    {
                        Model = dev.Model,
                        TypeConnection = dev.TypeConnection,
                        Address = dev.Address,
                        Resource = dev.Resource,
                        Port = dev.Port,
                        BoardIndex = dev.BoardIndex,
                        ConnectionStatus = dev.ConnectionStatus
                    });
                    File.WriteAllText(AppDataPath,
                        Newtonsoft.Json.JsonConvert.SerializeObject(list, Newtonsoft.Json.Formatting.Indented));
                }
            }
            catch { }
        }

        // ── Đọc danh sách từ JSON ──
        private List<Devices> LoadDevicesFromJson()
        {
            try
            {
                if (File.Exists(AppDataPath))
                    return Newtonsoft.Json.JsonConvert.DeserializeObject<List<Devices>>(
                        File.ReadAllText(AppDataPath)) ?? new List<Devices>();
            }
            catch { }
            return new List<Devices>();
        }

        // ── Cập nhật JSON (ConnectionStatus) ──
        private void UpdateDeviceStatusInJson(Devices dev)
        {
            try
            {
                var list = LoadDevicesFromJson();
                var found = list.FirstOrDefault(d => d.Model == dev.Model &&
                                                      d.TypeConnection == dev.TypeConnection &&
                                                      d.Address == dev.Address);
                if (found != null)
                {
                    found.ConnectionStatus = dev.ConnectionStatus;
                    File.WriteAllText(AppDataPath,
                        Newtonsoft.Json.JsonConvert.SerializeObject(list, Newtonsoft.Json.Formatting.Indented));
                }
            }
            catch { }
        }

        // ── Hiển thị TreeView ──
        private void LoadTreeView()
        {
            if (InvokeRequired) { Invoke(new Action(LoadTreeView)); return; }
            treeView1.Nodes.Clear();
            var list = LoadDevicesFromJson();
            foreach (var dev in list)
            {
                var node = new TreeNode(dev.Model);
                node.Nodes.Add("Type: " + dev.TypeConnection);
                node.Nodes.Add("Address: " + dev.Address);

                var statusNode = new TreeNode("Status: " + dev.ConnectionStatus);
                statusNode.ForeColor = dev.ConnectionStatus == "Ready" ? Color.Green : Color.Red;
                node.Nodes.Add(statusNode);

                node.Tag = dev;
                treeView1.Nodes.Add(node);
            }
            treeView1.ExpandAll();
        }

        // ── Cập nhật status node trên TreeView ──
        private void UpdateTreeViewStatus(Devices dev)
        {
            if (InvokeRequired) { Invoke(new Action(() => UpdateTreeViewStatus(dev))); return; }
            foreach (TreeNode node in treeView1.Nodes)
            {
                if (node.Tag is Devices d &&
                    d.Model == dev.Model &&
                    d.TypeConnection == dev.TypeConnection &&
                    d.Address == dev.Address)
                {
                    foreach (TreeNode child in node.Nodes)
                        if (child.Text.StartsWith("Status:"))
                        {
                            child.Text = "Status: " + dev.ConnectionStatus;
                            child.ForeColor = dev.ConnectionStatus == "Ready" ? Color.Green : Color.Red;
                            break;
                        }
                    break;
                }
            }
        }

        // ── Bắt đầu timer auto-reconnect (5 giây/lần) ──
        private void StartAutoReconnect()
        {
            _reconnectTimer?.Dispose();
            _reconnectTimer = new System.Threading.Timer(_ => AutoReconnectAll(), null,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }

        // ── Thử reconnect tất cả device trong JSON ──
        private void AutoReconnectAll()
        {
            var list = LoadDevicesFromJson();
            foreach (var dev in list)
            {
                bool alive = IsDeviceAlive(dev);
                string newStatus = alive ? "Ready" : "Disconnected";

                if (dev.ConnectionStatus != newStatus)
                {
                    dev.ConnectionStatus = newStatus;
                    UpdateDeviceStatusInJson(dev);
                    UpdateTreeViewStatus(dev);

                    if (alive && _connectedDevice != null &&
                        _connectedDevice.Address == dev.Address &&
                        _connectedDevice.TypeConnection == dev.TypeConnection)
                    {
                        TryReconnectDevice(dev);
                    }
                }
            }
        }

        // ── Kiểm tra thiết bị còn sống không ──
        private bool IsDeviceAlive(Devices dev)
        {
            try
            {
                if (dev.TypeConnection == "LAN")
                {
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        var ar = tcp.BeginConnect(dev.Address, dev.Port > 0 ? dev.Port : 5025, null, null);
                        return ar.AsyncWaitHandle.WaitOne(400) && tcp.Connected;
                    }
                }
                else // GPIB
                {
                    int rm = 0, vi = 0;
                    try
                    {
                        if (visa32.viOpenDefaultRM(out rm) < 0) return false;
                        if (visa32.viOpen(rm, dev.Resource, 0, 2000, out vi) < 0) return false;
                        visa32.viSetAttribute(vi, visa32.VI_ATTR_TMO_VALUE, 2000);
                        string cmd = "*IDN?";
                        visa32.viWrite(vi, cmd, cmd.Length, out _);
                        System.Threading.Thread.Sleep(200);
                        byte[] buf = new byte[128];
                        visa32.viRead(vi, buf, 128, out int cnt);
                        return cnt > 0;
                    }
                    finally
                    {
                        try { if (vi != 0) visa32.viClose(vi); } catch { }
                        try { if (rm != 0) visa32.viClose(rm); } catch { }
                    }
                }
            }
            catch { return false; }
        }

        // ── Reconnect lại session chính ──
        private void TryReconnectDevice(Devices dev)
        {
            try
            {
                try { if (_visaVi != 0) { visa32.viClose(_visaVi); _visaVi = 0; } } catch { }
                try { if (_visaRm != 0) { visa32.viClose(_visaRm); _visaRm = 0; } } catch { }

                bool ok = dev.TypeConnection == "GPIB"
                    ? TryConnectGpib(dev)
                    : TryConnectLan(dev.Address, dev.Resource);

                if (ok)
                {
                    dev.ConnectionStatus = "Ready";
                    dev.IsConnected = true;
                    dev.LastConnectedAt = DateTime.Now;
                    _connectedDevice = dev;
                    UpdateDeviceStatusInJson(dev);
                    UpdateTreeViewStatus(dev);
                }
            }
            catch { }
        }







        #endregion












        #region 5- Import file .set 
        private void importFrequencyRequirementValuesToolStripMenuItem_Click(object sender, EventArgs e)
        {
            OpenFileDialog ofd = new OpenFileDialog { Filter = "SET files (*.set)|*.set|All files (*.*)|*.*" };
            if (ofd.ShowDialog() != DialogResult.OK) return;

            string[] lines = System.IO.File.ReadAllLines(ofd.FileName, Encoding.UTF8);
            lines = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
            if (lines.Length == 0) return;

            char sep = lines[0].Contains(',') ? ',' : lines[0].Contains(';') ? ';' : '\t';
            string[] headers = lines[0].Split(sep).Select(h => h.Trim()).ToArray();
            var textBoxes = new[] { textBox8, textBox9, textBox10, textBox11, textBox12, textBox13, textBox14, textBox15 };

            // Tạm thời hủy đăng ký sự kiện để tránh TextBox_TextChanged kích hoạt khi set Text
            foreach (var tb in textBoxes)
                tb.TextChanged -= TextBox_TextChanged;

            // Xóa cột động cũ (giữ lại Duration và Temperature)
            for (int i = dataGridView1.Columns.Count - 1; i >= 0; i--)
            {
                string name = dataGridView1.Columns[i].Name;
                if (name != "Duration" && name != "Temperature")
                    dataGridView1.Columns.RemoveAt(i);
            }

            // Gán textbox từ cột index 2 trở đi
            int offset = headers.Length > 2 ? 2 : 0;
            for (int i = 0; i < textBoxes.Length; i++)
                textBoxes[i].Text = (offset + i) < headers.Length ? headers[offset + i] : "";

            // Tạo lại cột động theo textbox vừa set
            for (int i = 0; i < textBoxes.Length; i++)
            {
                string newHeader = textBoxes[i].Text.Trim();
                if (!string.IsNullOrWhiteSpace(newHeader))
                {
                    string colName = "col_" + textBoxes[i].Name;
                    int insertAt = Math.Min(2 + i, dataGridView1.Columns.Count);
                    dataGridView1.Columns.Insert(insertAt, new DataGridViewTextBoxColumn
                    {
                        Name = colName,
                        HeaderText = newHeader
                    });
                }
            }

            // Đăng ký lại sự kiện
            foreach (var tb in textBoxes)
                tb.TextChanged += TextBox_TextChanged;

            // Xóa row cũ và nạp data mới
            dataGridView1.Rows.Clear();
            foreach (string line in lines.Skip(1))
            {
                string[] vals = line.Split(sep).Select(v => v.Trim()).ToArray();
                object[] row = new object[dataGridView1.Columns.Count];
                for (int i = 0; i < row.Length && i < vals.Length; i++)
                    row[i] = vals[i];
                dataGridView1.Rows.Add(row);
            }
        }
        private void TextBox_TextChanged(object sender, EventArgs e)
        {
            var textBoxes = new[] { textBox8, textBox9, textBox10, textBox11, textBox12, textBox13, textBox14, textBox15 };

            for (int i = 0; i < textBoxes.Length; i++)
            {
                string colName = "col_" + textBoxes[i].Name;
                string newHeader = textBoxes[i].Text.Trim();
                int colIndex = dataGridView1.Columns[colName] != null
                    ? dataGridView1.Columns.IndexOf(dataGridView1.Columns[colName])
                    : -1;

                if (string.IsNullOrWhiteSpace(newHeader))
                {
                    if (colIndex >= 0)
                        dataGridView1.Columns.RemoveAt(colIndex);
                }
                else
                {
                    if (colIndex >= 0)
                    {
                        dataGridView1.Columns[colIndex].HeaderText = newHeader;
                    }
                    else
                    {
                        int insertAt = Math.Min(2 + i, dataGridView1.Columns.Count);
                        dataGridView1.Columns.Insert(insertAt, new DataGridViewTextBoxColumn
                        {
                            Name = colName,
                            HeaderText = newHeader
                        });
                    }
                }
            }
        }
        private void InitializeControls()
        {
            // Tạo 2 cột cố định ban đầu cho DataGridView
            dataGridView1.Columns.Add("Duration", "Duration (minutes)");
            dataGridView1.Columns.Add("Temperature", "Temperature (°C)");

            // Đăng ký sự kiện TextChanged cho textBox8 đến textBox15
            foreach (var tb in new[] { textBox8, textBox9, textBox10, textBox11,
                               textBox12, textBox13, textBox14, textBox15 })
            {
                tb.TextChanged += TextBox_TextChanged;
            }
        }
        #endregion


        #region 6- Save file .set
        private void saveFileToolStripMenuItem_Click(object sender, EventArgs e)
        {
            bool hasData = dataGridView1.Rows.Cast<DataGridViewRow>()
         .Any(r => !r.IsNewRow && r.Cells.Cast<DataGridViewCell>()
         .Any(c => c.Value != null && !string.IsNullOrWhiteSpace(c.Value.ToString())));

            if (!hasData)
            {
                MessageBox.Show("❌ No data to save!\n\nPlease enter or import data first.",
                    "No Data", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SaveFileDialog sfd = new SaveFileDialog
            {
                Filter = "SET files (*.set)|*.set|All files (*.*)|*.*",
                DefaultExt = "set",
                Title = "Save data as..."
            };

            if (sfd.ShowDialog() != DialogResult.OK) return;

            var sb = new StringBuilder();

            // Header row
            var headers = dataGridView1.Columns.Cast<DataGridViewColumn>()
                .Select(c => c.HeaderText);
            sb.AppendLine(string.Join(",", headers));

            // Data rows
            foreach (DataGridViewRow row in dataGridView1.Rows)
            {
                if (row.IsNewRow) continue;
                var vals = row.Cells.Cast<DataGridViewCell>()
                    .Select(c => c.Value?.ToString() ?? "");
                sb.AppendLine(string.Join(",", vals));
            }

            System.IO.File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
            MessageBox.Show(" Data saved successfully!", "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        #endregion


        #region 7- xoá dữ liệu cũ trên datagridview
        private void clearToolStripMenuItem_Click(object sender, EventArgs e)
        {
            foreach (var tb in new[] { textBox8, textBox9, textBox10, textBox11, textBox12, textBox13, textBox14, textBox15 })
                tb.Text = "";

            dataGridView1.Rows.Clear();

            // Remove all columns except Duration and Temperature
            for (int i = dataGridView1.Columns.Count - 1; i >= 0; i--)
            {
                string name = dataGridView1.Columns[i].Name;
                if (name != "Duration" && name != "Temperature")
                    dataGridView1.Columns.RemoveAt(i);
            }
        }
        #endregion

        private void saveSettingStartToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (_visaVi == 0 || _visaRm == 0 || _connectedDevice == null)
            {
                MessageBox.Show("❌ No device connected!\n\nPlease connect to a device first.",
                    "Not Connected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool hasData = dataGridView1.Rows.Cast<DataGridViewRow>()
                .Any(r => !r.IsNewRow && r.Cells.Cast<DataGridViewCell>()
                    .Any(c => c.Value != null && !string.IsNullOrWhiteSpace(c.Value.ToString())));

            if (!hasData)
            {
                MessageBox.Show("❌ No data found!\n\nPlease enter or import frequency data first.",
                    "Missing Data", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Gửi lệnh cấu hình SCPI từ textBox1-7
            try
            {
                void Send(string cmd)
                {
                    string s = cmd + "\n";
                    visa32.viWrite(_visaVi, s, s.Length, out _);
                    System.Threading.Thread.Sleep(100);
                }

                Send("*RST");
                System.Threading.Thread.Sleep(2000);
                Send(":INIT:CONT ON");

                if (!string.IsNullOrWhiteSpace(textBox1.Text) &&
                    double.TryParse(textBox1.Text.Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double span))
                    Send($":SENS:FREQ:SPAN {span}MHZ");

                if (!string.IsNullOrWhiteSpace(textBox2.Text) &&
                    double.TryParse(textBox2.Text.Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double rbw))
                {
                    if (rbw <= 0) Send(":SENS:BWID:RES:AUTO ON");
                    else { Send(":SENS:BWID:RES:AUTO OFF"); Send($":SENS:BWID:RES {rbw}HZ"); }
                }

                if (!string.IsNullOrWhiteSpace(textBox3.Text))
                {
                    string vbwRaw = textBox3.Text.Trim();
                    if (vbwRaw.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                        Send(":SENS:BWID:VID:AUTO ON");
                    else if (double.TryParse(vbwRaw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double vbw))
                    { Send(":SENS:BWID:VID:AUTO OFF"); Send($":SENS:BWID:VID {vbw}MHZ"); }
                }

                if (!string.IsNullOrWhiteSpace(textBox4.Text))
                {
                    string swtRaw = textBox4.Text.Trim();
                    if (swtRaw.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                        Send(":SENS:SWE:TIME:AUTO ON");
                    else if (double.TryParse(swtRaw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double swt))
                    { Send(":SENS:SWE:TIME:AUTO OFF"); Send($":SENS:SWE:TIME {swt}MS"); }
                }

                if (!string.IsNullOrWhiteSpace(textBox5.Text))
                {
                    string attRaw = textBox5.Text.Trim();
                    if (attRaw.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                        Send(":SENS:POW:ATT:AUTO ON");
                    else if (double.TryParse(attRaw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double att))
                    { Send(":SENS:POW:ATT:AUTO OFF"); Send($":SENS:POW:ATT {att}DB"); }
                }

                if (!string.IsNullOrWhiteSpace(textBox6.Text) &&
                    double.TryParse(textBox6.Text.Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double refLvl))
                    Send($":DISP:WIND:TRAC:Y:RLEV {refLvl}DBM");

                if (!string.IsNullOrWhiteSpace(textBox7.Text) &&
                    double.TryParse(textBox7.Text.Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double rxLoss))
                {
                    Send(":SENS:CORR:LOSS:INP1:STAT ON");
                    Send($":SENS:CORR:LOSS:INP1 {rxLoss}DB");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"⚠️ Error sending SCPI commands:\n{ex.Message}",
                    "SCPI Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Truyền dữ liệu sang Form2
            var f2 = new Form2();
            f2.ConnectedDevice = _connectedDevice;
            f2.ConnType = _connectedDevice.TypeConnection.ToUpper();
            f2.ViSession = _visaVi;
            f2.FreqLabels = new[]
            {
        textBox8.Text.Trim(),  textBox9.Text.Trim(),
        textBox10.Text.Trim(), textBox11.Text.Trim(),
        textBox12.Text.Trim(), textBox13.Text.Trim(),
        textBox14.Text.Trim(), textBox15.Text.Trim()
    };

            // Tắt monitor khi Form2 đang scan
            _reconnectTimer?.Dispose();
            _reconnectTimer = null;

            f2.FormClosed += (s2, e2) => StartAutoReconnect();
            f2.RmSession = _visaRm;
            f2.Show();
        }
    }
}
