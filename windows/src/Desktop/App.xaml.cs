using System;
using System.Linq;
using System.Windows.Interop;
#if PHONEBRIDGE_TEST_FEATURES
using System.IO;
using System.Text;
#endif
using System.Windows;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Desktop.Views;

namespace PhoneBridge.Desktop
{
    public partial class App : Application
    {
        private MainViewModel _viewModel;
        private MainWindow _mainWindow;
#if PHONEBRIDGE_INTEROP && !PHONEBRIDGE_TEST_FEATURES
        private HwndSource _explorerListener;
#endif
        private FloatingCardManager _cardManager;
        private TrayIconController _trayController;
        private ClipboardHotKey _clipboardHotKey;
        internal string[] ExplorerArguments { get; set; }

        /// <summary>
        /// Integration seams for M0-S / Sol's windows/src/Interop/ launcher.
        /// </summary>
        public static IPhoneBridgeUiGateway InjectedLiveGateway { get; set; }
        public static INonActivatingCardHost InjectedCardHost { get; set; }
        public static IClipboardHost InjectedClipboardHost { get; set; }

#if PHONEBRIDGE_TEST_FEATURES
        /// <summary>
        /// Formal desktop entry defaults to LIVE mode for both normal and --tray launches,
        /// even if host initialization failed (InjectedLiveGateway == null), so users never
        /// silently land in simulated demo pairing. Only explicit --simulated enters prototype mode.
        /// </summary>
        public static bool ShouldStartInLiveMode(string[] args)
        {
            return !HasArg(args, "--simulated");
        }
#endif

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ThemeManager.EnsureInitialized();

#if PHONEBRIDGE_TEST_FEATURES
            if (HasArg(e.Args, "--self-test"))
            {
                string dumpDir = GetArgValue(e.Args, "--dump-ui-json");
                string report;
                int exitCode = SelfTestRunner.Run(dumpDir, out report);
                string outputPath = GetArgValue(e.Args, "--report-file");
                if (!string.IsNullOrEmpty(outputPath))
                {
                    File.WriteAllText(outputPath, report, new UTF8Encoding(true));
                }
                else
                {
                    Console.WriteLine(report);
                }
                Shutdown(exitCode);
                return;
            }

#endif
            var sendArgs = ExplorerArguments ?? e.Args;
            ExplorerArguments = null;
            bool shellSend = ExplorerSend.IsSend(sendArgs);
            bool startMinimized = shellSend || HasArg(e.Args, "--tray");

            PrototypeWin32Bridge fallbackBridge = new PrototypeWin32Bridge();
            INonActivatingCardHost cardHost = InjectedCardHost ?? (INonActivatingCardHost)fallbackBridge;
            IPhoneBridgeUiGateway liveGateway = InjectedLiveGateway ?? (IPhoneBridgeUiGateway)new LiveHostUnavailableGateway(InjectedCardHost != null);

#if PHONEBRIDGE_TEST_FEATURES
            IClipboardHost clipboardHost = InjectedClipboardHost ?? (IClipboardHost)fallbackBridge;
            var simulatedGateway = new SimulatedPhoneBridgeGateway(clipboardHost);
            _viewModel = new MainViewModel(simulatedGateway, liveGateway, ShouldStartInLiveMode(e.Args));
#else
            _viewModel = new MainViewModel(liveGateway);
#endif
            var popupPreferences = new PopupPreferences();
            _cardManager = new FloatingCardManager(
                cardHost,
                _viewModel.CopyOtpFromCard,
                _viewModel.NotifyCardClosed,
                _viewModel.OpenReceivedFileFromCard,
                _viewModel.OpenReceivedFolderFromCard,
                popupPreferences);

            _viewModel.NotificationCardRequested += delegate(object s, NotificationCardModel card)
            {
                _cardManager.ShowCard(card);
            };
            _viewModel.DismissAllCardsRequested += delegate
            {
                _cardManager.DismissAll();
            };

            _clipboardHotKey = new ClipboardHotKey(() => _viewModel.SendClipboardFromTray(),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PhoneBridge", "clipboard-hotkey.txt"));
            _mainWindow = new MainWindow(_viewModel, popupPreferences, _clipboardHotKey);
            _mainWindow.PreviewRequested += delegate
            {
                _cardManager.ShowCard(new NotificationCardModel {
                    MessageId = "preview-" + Guid.NewGuid().ToString("N"),
                    AppName = "PhoneBridge", Sender = "消息弹窗预览",
                    Preview = "将鼠标停在这里可暂停倒计时。", ReceivedAt = DateTimeOffset.Now
                });
            };
            MainWindow = _mainWindow;
            _viewModel.SetMainWindowVisibilityProbe(delegate { return _mainWindow != null && _mainWindow.IsVisible; });

            _trayController = new TrayIconController(
                _viewModel,
                ShowMainWindow,
                ExitCleanly);

#if PHONEBRIDGE_INTEROP && !PHONEBRIDGE_TEST_FEATURES
            _explorerListener = ExplorerSend.Listen(HandleExplorerSend);
            try { ExplorerSend.UpgradeIfEnabled(); }
            catch (Exception error) {
                System.Diagnostics.Trace.TraceWarning("Explorer menu upgrade failed: {0}", error.GetType().Name);
            }
#endif
            if (shellSend)
            {
                if (!ExplorerSend.Valid(sendArgs)) {
                    MessageBox.Show("请选择 1 至 64 个文件或文件夹，或使用发送剪贴板菜单。", "PhoneBridge");
                    return;
                }
                SendAfterStartup(sendArgs);
            }
            if (!startMinimized)
            {
                ShowMainWindow();
            }
        }

        // A cold launch may need a few seconds to restore the existing binding's link.
        private async void SendAfterStartup(string[] args)
        {
            string binding = _viewModel.Binding.BindingId;
            uint clipboardVersion = GetClipboardSequenceNumber();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!_cleanedUp && !string.IsNullOrEmpty(binding) && binding == _viewModel.Binding.BindingId &&
                   _viewModel.Binding.Phase == BindingPhase.BOUND && !_viewModel.IsManuallyDisconnected &&
                   !_viewModel.CanSendFile && timer.Elapsed < TimeSpan.FromSeconds(12))
                await System.Threading.Tasks.Task.Delay(250);
            if (_cleanedUp) return;
            if (binding != _viewModel.Binding.BindingId ||
                (args[0] == ExplorerSend.Clipboard && clipboardVersion != GetClipboardSequenceNumber())) {
                _viewModel.RejectChangedExplorerRequest();
                return;
            }
            HandleExplorerSend(args);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        private async void HandleExplorerSend(string[] args)
        {
            if (_cleanedUp) return;
            if (args[0] == ExplorerSend.Clipboard) _viewModel.SendClipboardFromTray();
            else await _viewModel.SendExplorerSelectionAsync(args.Skip(1).ToArray());
        }

        internal void ShowMainWindow()
        {
            if (_mainWindow == null)
            {
                return;
            }
            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        }

        private bool _cleanedUp;

        protected override void OnExit(ExitEventArgs e)
        {
            PerformShutdownCleanup();
            base.OnExit(e);
        }

        private void PerformShutdownCleanup()
        {
            if (_cleanedUp)
            {
                return;
            }
            _cleanedUp = true;
            _clipboardHotKey?.Dispose();
#if PHONEBRIDGE_INTEROP && !PHONEBRIDGE_TEST_FEATURES
            _explorerListener?.Dispose();
#endif

            if (_cardManager != null)
            {
                _cardManager.DismissAll();
            }
            if (_viewModel != null)
            {
                _viewModel.ShutdownCleanup();
            }
            if (_trayController != null)
            {
                _trayController.Dispose();
            }
            IDisposable disposableGateway = InjectedLiveGateway as IDisposable;
            if (disposableGateway != null)
            {
                try
                {
                    disposableGateway.Dispose();
                }
                catch
                {
                }
            }
        }

        private void ExitCleanly()
        {
            PerformShutdownCleanup();
            if (_mainWindow != null)
            {
                _mainWindow.AllowExit();
                _mainWindow.Close();
            }
            Shutdown(0);
        }

        private static bool HasArg(string[] args, string flag)
        {
            if (args == null) return false;
            foreach (string arg in args)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

#if PHONEBRIDGE_TEST_FEATURES
        private static string GetArgValue(string[] args, string flag)
        {
            if (args == null) return string.Empty;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return string.Empty;
        }
#endif
    }
}
