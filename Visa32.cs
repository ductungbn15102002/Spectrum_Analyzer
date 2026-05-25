using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Form1
{
    public class visa32
    {
        public const int VI_ATTR_TMO_VALUE = 0x3FFF001F;

        [DllImport("visa32.dll", EntryPoint = "viOpenDefaultRM", CallingConvention = CallingConvention.StdCall)]
        public static extern int viOpenDefaultRM(out int sesn);

        [DllImport("visa32.dll", EntryPoint = "viOpen", CallingConvention = CallingConvention.StdCall)]
        public static extern int viOpen(int sesn, string viDesc, int mode, int timeout, out int vi);

        [DllImport("visa32.dll", EntryPoint = "viClose", CallingConvention = CallingConvention.StdCall)]
        public static extern int viClose(int vi);

        [DllImport("visa32.dll", EntryPoint = "viWrite", CallingConvention = CallingConvention.StdCall)]
        public static extern int viWrite(int vi, string buf, int count, out int retCount);

        [DllImport("visa32.dll", EntryPoint = "viRead", CallingConvention = CallingConvention.StdCall)]
        public static extern int viRead(int vi, byte[] buf, int count, out int retCount);

        [DllImport("visa32.dll", EntryPoint = "viSetAttribute", CallingConvention = CallingConvention.StdCall)]
        public static extern int viSetAttribute(int vi, int attrName, int attrValue);


        [DllImport("visa32.dll")]
        public static extern int viFindRsrc(int sesn, string expr, out int vi, out int retCnt, byte[] instrDesc);

        [DllImport("visa32.dll")]
        public static extern int viFindNext(int vi, byte[] instrDesc);
    }
}
