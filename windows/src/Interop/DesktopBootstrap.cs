using System;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows.Threading;
using PhoneBridge.Desktop;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Interop
{
    public static class DesktopBootstrap
    {
        [STAThread]
        public static int Main(string[] args)
        {
#if !PHONEBRIDGE_TEST_FEATURES
            if (args.Length > 0 && args[0] == ExplorerCommand.Switch)
            {
                args = ExplorerCommand.Receive();
                if (args == null) {
                    System.Windows.MessageBox.Show("请选择 1 至 64 个本地文件或文件夹。路径过长时请分批发送。", "PhoneBridge");
                    return 1;
                }
            }
            // A normal launch after login should reopen the resident host, which owns the radio listeners.
            bool first;
            var name = @"Local\PhoneBridge.OpenWindow." + System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            using (var openWindow = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, name, out first))
            {
                if (!first)
                {
                    if (ExplorerSend.IsSend(args)) {
                        if (ExplorerSend.Forward(args)) return 0;
                        System.Windows.MessageBox.Show("无法提交发送请求。请确认一次最多选择 64 个文件或文件夹，并检查托盘程序是否为当前版本。", "PhoneBridge");
                        return 1;
                    }
                    if (!Array.Exists(args, arg => String.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase)))
                        openWindow.Set();
                    return 0;
                }
                var dispatcher = Dispatcher.CurrentDispatcher;
                var registration = System.Threading.ThreadPool.RegisterWaitForSingleObject(openWindow,
                    (state, timedOut) => dispatcher.BeginInvoke(new Action(() => (System.Windows.Application.Current as App)?.ShowMainWindow())),
                    null, -1, false);
                try { return Run(args); }
                finally { registration.Unregister(null); }
            }
#else
            return Run(args);
#endif
        }

        private static int Run(string[] args)
        {
#if PHONEBRIDGE_TEST_FEATURES
            bool probeOnly = HasSwitch(args, "--native-probe");
#endif
            string fault = "无法校验原生通知会话。";
            bool protocolCompatible = true;
            bool nativeReady = false;
            try
            {
                nativeReady = DesktopSession.SupportsRequiredAbi;
                if (!nativeReady)
                {
                    fault = "原生通知会话版本与当前应用不兼容。";
                    protocolCompatible = false;
                    Trace.TraceError("Native PhoneBridge session ABI is incompatible.");
                }
#if PHONEBRIDGE_TEST_FEATURES
                if (probeOnly) return !nativeReady ? 73 : NativeProbe.RunLocal().Passed ? 0 : 72;
#endif
            }
            catch (Exception error) when (error is DllNotFoundException || error is EntryPointNotFoundException
                || error is BadImageFormatException)
            {
                fault = "无法载入原生通知会话。请检查 PhoneBridge 安装包。";
                Trace.TraceError("Native PhoneBridge probe could not load: {0}", error.GetType().Name);
#if PHONEBRIDGE_TEST_FEATURES
                if (probeOnly) return 71;
#endif
            }

            NativeCardHost cardHost = null;
            if (nativeReady)
            {
                cardHost = new NativeCardHost();
                App.InjectedCardHost = cardHost;
                App.InjectedClipboardHost = cardHost;
            }

#if PHONEBRIDGE_TEST_FEATURES
            if (!HasSwitch(args, "--simulated") && !HasSwitch(args, "--self-test"))
#endif
            {
                if (nativeReady)
                {
                    try { App.InjectedLiveGateway = new DesktopLiveGateway(Dispatcher.CurrentDispatcher, cardHost); }
                    catch (Exception error) when (error is IOException || error is SocketException ||
                        error is CryptographicException || error is UnauthorizedAccessException ||
                        error is NetworkInformationException || error is InvalidOperationException)
                    {
                        fault = FailureMessage(error);
                        Trace.TraceError("LIVE host initialization failed: {0}", error.GetType().Name);
                    }
                }
                if (App.InjectedLiveGateway == null)
                {
                    var unavailable = new LiveHostUnavailableGateway(nativeReady);
                    var status = unavailable.GetSnapshot();
                    status.HostStatusText = fault;
                    status.LastCommandFeedback = fault;
                    status.Binding.ProtocolCompatible = protocolCompatible;
                    status.Binding.ProtocolNotice = protocolCompatible ? String.Empty : fault;
                    App.InjectedLiveGateway = unavailable;
                }
            }
            var application = new App();
#if !PHONEBRIDGE_TEST_FEATURES
            if (ExplorerSend.IsSend(args)) application.ExplorerArguments = args;
#endif
            application.InitializeComponent();
            return application.Run();
        }

#if PHONEBRIDGE_TEST_FEATURES
        private static bool HasSwitch(string[] args, string flag) =>
            Array.Exists(args, value => String.Equals(flag, value, StringComparison.OrdinalIgnoreCase));
#endif

        private static string FailureMessage(Exception error)
        {
            if (error is SocketException) return "无法启动局域网通知宿主。请检查 PhoneBridge 是否已在运行。";
            if (error is CryptographicException) return "无法打开本机身份密钥，局域网通知宿主未启动。";
            if (error is IOException || error is UnauthorizedAccessException)
                return "无法读取本机绑定状态，局域网通知宿主未启动。";
            return "局域网通知宿主启动失败。";
        }
    }
}
