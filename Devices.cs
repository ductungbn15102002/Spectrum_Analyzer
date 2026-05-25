using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Spectrum_Analyzer
{
    public class Devices
    {
        public string Model { get; set; }
        public string TypeConnection { get; set; }  // "GPIB" | "LAN"
        public string Address { get; set; }  // GPIB addr hoặc IP
        public string Resource { get; set; }  // Full VISA resource string
        public int Port { get; set; }  // LAN port, 0 nếu GPIB
        public int BoardIndex { get; set; }  // GPIB board index, -1 nếu LAN

        // Trạng thái kết nối
        public bool IsConnected { get; set; } = false;
        public DateTime? LastConnectedAt { get; set; }   // Thời điểm kết nối thành công gần nhất
        public DateTime? LastDisconnectedAt { get; set; } // Thời điểm ngắt kết nối gần nhất
        public string ConnectionStatus { get; set; } = "Disconnected"; // "Connected" | "Disconnected" | "Error" | "Connecting"
        public string LastErrorMessage { get; set; }     // Lỗi gần nhất nếu có
    }
}