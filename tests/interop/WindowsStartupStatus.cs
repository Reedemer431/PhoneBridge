using System;
using System.Net.Sockets;
using PhoneBridge.Desktop;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Interop;

internal static class WindowsStartupStatus
{
    [STAThread]
    private static int Main()
    {
        try
        {
            CheckLiveFailure(Array.Empty<string>(), true);
            CheckLiveFailure(new[] { "--tray" }, true);
            CheckLiveFailure(Array.Empty<string>(), false);
            Reset(true);
            DesktopBootstrap.Main(new[] { "--SIMULATED" });
            Require(App.InjectedLiveGateway == null && !DesktopLiveGateway.Attempted, "explicit simulation skips LIVE initialization");
            Console.WriteLine("default=LIVE_DISCONNECTED tray=LIVE_DISCONNECTED missingNative=LIVE_DISCONNECTED explicitSimulated=SIMULATED");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().FullName);
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(error.StackTrace);
            return 1;
        }
    }

    private static void CheckLiveFailure(string[] args, bool nativeReady)
    {
        Reset(nativeReady);
        DesktopBootstrap.Main(args);
        var gateway = App.InjectedLiveGateway as IPhoneBridgeUiGateway;
        Require(gateway != null, "normal entry must receive LIVE status even when initialization fails");
        var snapshot = gateway.GetSnapshot();
        Require(snapshot.SourceMode == DataSourceMode.LIVE && !snapshot.HostConnected &&
            snapshot.Link.Mode == LinkMode.DISCONNECTED, "failed host must expose a disconnected LIVE snapshot");
        Require(snapshot.HostStatusText.Contains(nativeReady ? "无法启动局域网" : "无法载入原生"), "actionable failure description");
        Require(gateway.StartQrPairing(false).ErrorCode == UiErrorCode.HOST_NOT_CONNECTED, "LIVE failure cannot create a QR");
    }

    private static void Reset(bool nativeReady)
    {
        App.InjectedLiveGateway = null;
        DesktopLiveGateway.Attempted = false;
        DesktopSession.NativeReady = nativeReady;
    }

    private static void Require(bool check, string message)
    {
        if (!check) throw new InvalidOperationException(message);
    }
}

namespace PhoneBridge.Desktop
{
    internal sealed class App
    {
        internal static object InjectedLiveGateway;
        internal static object InjectedCardHost;
        internal static object InjectedClipboardHost;
        internal void InitializeComponent() { }
        internal int Run() => 0;
    }
}

namespace System.Windows.Threading
{
    internal sealed class Dispatcher
    {
        internal static Dispatcher CurrentDispatcher => new Dispatcher();
    }
}

namespace PhoneBridge.Interop
{
    internal static class DesktopSession
    {
        internal static bool NativeReady;
        internal static bool SupportsRequiredAbi => NativeReady ? true : throw new DllNotFoundException();
    }

    public sealed class NativeProbeResult { internal bool Passed => true; }
    internal static class NativeProbe { internal static NativeProbeResult RunLocal() => new NativeProbeResult(); }
    internal sealed class NativeCardHost { }
    internal sealed class DesktopLiveGateway
    {
        internal static bool Attempted;
        internal DesktopLiveGateway(System.Windows.Threading.Dispatcher dispatcher, NativeCardHost cardHost)
        {
            Attempted = true;
            throw new SocketException(10048);
        }
    }
}
