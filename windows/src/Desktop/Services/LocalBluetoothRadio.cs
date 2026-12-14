using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PhoneBridge.Desktop.Services
{
    internal static class LocalBluetoothRadio
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FindRadioParams
        {
            internal uint Size;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RadioInfo
        {
            internal uint Size;
            internal ulong Address;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
            internal string Name;
            internal uint ClassOfDevice;
            internal ushort LmpSubversion;
            internal ushort Manufacturer;
        }

        [DllImport("bthprops.cpl", ExactSpelling = true)]
        private static extern IntPtr BluetoothFindFirstRadio(ref FindRadioParams parameters, out SafeFileHandle radio);

        [DllImport("bthprops.cpl", ExactSpelling = true)]
        private static extern bool BluetoothFindNextRadio(IntPtr search, out SafeFileHandle radio);

        [DllImport("bthprops.cpl", ExactSpelling = true)]
        private static extern bool BluetoothFindRadioClose(IntPtr search);

        [DllImport("bthprops.cpl", ExactSpelling = true)]
        private static extern uint BluetoothGetRadioInfo(SafeFileHandle radio, ref RadioInfo info);

        internal static string ReadNames()
        {
            var parameters = new FindRadioParams { Size = (uint)Marshal.SizeOf<FindRadioParams>() };
            var names = new List<string>();
            try
            {
                var search = BluetoothFindFirstRadio(ref parameters, out var radio);
                if (search == IntPtr.Zero)
                {
                    radio?.Dispose();
                    return string.Empty;
                }
                try
                {
                    do
                    {
                        using (radio)
                        {
                            var info = new RadioInfo { Size = (uint)Marshal.SizeOf<RadioInfo>() };
                            if (BluetoothGetRadioInfo(radio, ref info) != 0) continue;
                            var name = info.Name?.Trim();
                            if (!string.IsNullOrEmpty(name) && !names.Contains(name)) names.Add(name);
                        }
                    } while (BluetoothFindNextRadio(search, out radio));
                    radio?.Dispose();
                }
                finally { BluetoothFindRadioClose(search); }
            }
            catch (Exception error) when (error is DllNotFoundException || error is EntryPointNotFoundException) { }
            return string.Join("、", names);
        }
    }
}
