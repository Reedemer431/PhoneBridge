using System;
using System.Runtime.InteropServices;

namespace PhoneBridge.Interop
{
    public sealed class NativeProbeResult
    {
        internal NativeProbeResult(ulong value)
        {
            Received = (byte)value;
            Displayed = (byte)(value >> 8);
            Acknowledgments = (byte)(value >> 16);
            Pending = (byte)(value >> 24);
            LeadingZeroOk = (value & (1UL << 32)) != 0;
            VersionRejected = (value & (1UL << 33)) != 0;
        }

        public int Received { get; private set; }
        public int Displayed { get; private set; }
        public int Acknowledgments { get; private set; }
        public int Pending { get; private set; }
        public bool LeadingZeroOk { get; private set; }
        public bool VersionRejected { get; private set; }

        public bool Passed
        {
            get
            {
                return Received == 2 && Displayed == 1 && Acknowledgments == 2 && Pending == 0
                    && LeadingZeroOk && VersionRejected;
            }
        }
    }

    public static class NativeProbe
    {
        [DllImport("phonebridge_windows.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern ulong pb_platform_probe_v1();

        public static NativeProbeResult RunLocal()
        {
            return new NativeProbeResult(pb_platform_probe_v1());
        }
    }
}
