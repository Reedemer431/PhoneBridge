using System;
using System.Net;
using System.Runtime.InteropServices;

namespace PhoneBridge.Interop
{
    internal sealed class LanAdvertisement : IDisposable
    {
        private const uint RequestPending = 9506;
        private static readonly Completion Completed = OnComplete;
        private readonly object _gate = new object();
        private IntPtr _instance;
        private IntPtr _request;
        private GCHandle _anchor;
        private bool _registered;
        private bool _closing;
        private bool _removing;

        internal LanAdvertisement(string name, string host, IPAddress address, uint interfaceIndex, ushort port)
        {
            uint ipv4 = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
            _instance = DnsServiceConstructInstance(name, host, ref ipv4, IntPtr.Zero, port, 0, 0, 0, IntPtr.Zero, IntPtr.Zero);
            if (_instance == IntPtr.Zero) return;
            _anchor = GCHandle.Alloc(this);
            _request = Marshal.AllocHGlobal(Marshal.SizeOf<RegisterRequest>());
            var request = new RegisterRequest
            {
                Version = 1, InterfaceIndex = interfaceIndex, Instance = _instance,
                Callback = Marshal.GetFunctionPointerForDelegate(Completed), Context = GCHandle.ToIntPtr(_anchor)
            };
            Marshal.StructureToPtr(request, _request, false);
            if (DnsServiceRegister(_request, IntPtr.Zero) != RequestPending) Release();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _closing = true;
                if (_registered) Remove();
            }
        }

        private void Remove()
        {
            if (_removing || _request == IntPtr.Zero) return;
            _removing = true;
            if (DnsServiceDeRegister(_request, IntPtr.Zero) != RequestPending) Release();
        }

        private static void OnComplete(uint status, IntPtr context, IntPtr result)
        {
            var advertisement = (LanAdvertisement)GCHandle.FromIntPtr(context).Target;
            lock (advertisement._gate)
            {
                if (result != IntPtr.Zero && result != advertisement._instance) DnsServiceFreeInstance(result);
                if (advertisement._removing || status != 0)
                {
                    advertisement.Release();
                    return;
                }
                advertisement._registered = true;
                if (advertisement._closing) advertisement.Remove();
            }
        }

        private void Release()
        {
            if (_instance != IntPtr.Zero)
            {
                DnsServiceFreeInstance(_instance);
                _instance = IntPtr.Zero;
            }
            if (_request != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_request);
                _request = IntPtr.Zero;
            }
            if (_anchor.IsAllocated) _anchor.Free();
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void Completion(uint status, IntPtr context, IntPtr instance);

        [StructLayout(LayoutKind.Sequential)]
        private struct RegisterRequest
        {
            public uint Version, InterfaceIndex;
            public IntPtr Instance, Callback, Context, Credentials;
            public int UnicastEnabled;
        }

        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr DnsServiceConstructInstance(string name, string host, ref uint ipv4, IntPtr ipv6,
            ushort port, ushort priority, ushort weight, uint count, IntPtr keys, IntPtr values);
        [DllImport("dnsapi.dll", ExactSpelling = true)]
        private static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);
        [DllImport("dnsapi.dll", ExactSpelling = true)]
        private static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);
        [DllImport("dnsapi.dll", ExactSpelling = true)]
        private static extern void DnsServiceFreeInstance(IntPtr instance);
    }
}
