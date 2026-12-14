using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PhoneBridge.Desktop;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.ViewModels;
using PhoneBridge.Desktop.Views;
using PhoneBridge.Interop;
using Forms = System.Windows.Forms;

internal static partial class WindowsLiveDesktop
{
    private static void CheckTransfer(Dispatcher dispatcher, string binding, string marker,
        X509Certificate2 peer, byte[] pin)
    {
        var gateway = App.InjectedLiveGateway;
        var receive = (IPhoneBridgeTransferUiGateway)gateway;
        Func<UiStateSnapshot> snapshot = () => dispatcher.Invoke(gateway.GetSnapshot);
        var initial = snapshot();
        Require(initial.HostConnected && initial.SourceMode == DataSourceMode.LIVE &&
            initial.Binding.BindingId == binding && initial.Transfers.Count == 0, "production LIVE transfer gateway");
        Require(dispatcher.Invoke(gateway.SendClipboard).ErrorCode == UiErrorCode.LINK_UNAVAILABLE, "offline clipboard");

        string name = "pb-m2-fixture-" + Guid.NewGuid().ToString("N") + ".txt";
        string directory = DesktopReceiveFile.DefaultDirectory();
        string first = Path.Combine(directory, name);
        string second = Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + " (1).txt");
        string sourceOne = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "one-" + name);
        string sourceTwo = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "two-" + name);
        string sourceFault = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "source-fault-" + name);
        string resumedName = "resume-" + name;
        string resumedPath = Path.Combine(directory, resumedName);
        string dangerName = "danger-" + name;
        string dangerPath = Path.Combine(directory, "_" + dangerName);
        var pixels = new byte[] { 9, 17, 189, 255 };
        var png = dispatcher.Invoke(() =>
        {
            var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = new MemoryStream()) { encoder.Save(output); return output.ToArray(); }
        });
        var written = new List<(string Batch, string Id)>();
        try
        {
            using (var phone = new TlsPhone(binding, marker, peer, pin, true))
            {
                WaitFor(() => snapshot().Link.SupportsLanTransfer, "LAN_TRANSFER LIVE negotiation");
                var firstBody = Encoding.UTF8.GetBytes("收件第一项");
                var secondBody = Encoding.UTF8.GetBytes("收件第二项 ☃");
                var batch = Guid.NewGuid().ToString("D");
                long total = firstBody.LongLength + secondBody.LongLength;
                string firstId = phone.SendTransferItem(batch, name, "text/plain", firstBody, 0, 2, total);
                written.Add((batch, firstId));
                WaitFor(() => snapshot().Transfers.Any(x => x.Id == firstId && x.Phase == TransferPhase.COMPLETED), "first file completed");
                WaitFor(() => dispatcher.Invoke(() => Application.Current.Windows.OfType<FloatingCardWindow>()
                    .Any(x => x.IsVisible)), "completion card shown");
                dispatcher.Invoke(() => gateway.SetDoNotDisturb(true));
                string secondId = phone.SendTransferItem(batch, name, "text/plain", secondBody, 1, 2, total);
                written.Add((batch, secondId));
                WaitFor(() => snapshot().Transfers.Count(x => x.OperationId == batch && x.Phase == TransferPhase.COMPLETED) == 2,
                    "second file completed under DND");
                Require(File.ReadAllBytes(first).SequenceEqual(firstBody) && File.ReadAllBytes(second).SequenceEqual(secondBody),
                    "default directory and same-name no overwrite");
                Require(!dispatcher.Invoke(() => Application.Current.Windows.OfType<FloatingCardWindow>().Any(x => x.IsVisible)),
                    "DND suppressed the completion card");
                Require(dispatcher.Invoke(() => receive.OpenReceivedFolder(first)).ErrorCode == UiErrorCode.CARD_EXPIRED &&
                    dispatcher.Invoke(() => receive.OpenReceivedFile("content://synthetic")).ErrorCode == UiErrorCode.CARD_EXPIRED,
                    "path and URI rejected");
                File.Delete(second);
                Require(dispatcher.Invoke(() => receive.OpenReceivedFile(secondId)).ErrorCode == UiErrorCode.CARD_EXPIRED,
                    "missing committed outcome rejected");
                phone.QueryReceipt(batch, firstId, firstBody);
                Console.WriteLine("WINDOWS_RECEIVED files=2 defaultDownloads=true sameName=preserved dnd=quiet query=COMMITTED stale=CARD_EXPIRED");
                string dangerBatch = Guid.NewGuid().ToString("D");
                string dangerId = phone.SendTransferItem(dangerBatch, "../" + dangerName, "text/plain",
                    firstBody, 0, 1, firstBody.Length);
                written.Add((dangerBatch, dangerId));
                Require(File.ReadAllBytes(dangerPath).SequenceEqual(firstBody), "unsafe display name stays in the receive directory");

                string clip = "  片段☃\r\n ";
                phone.SendTransferItem(Guid.NewGuid().ToString("D"), null, "text/plain;charset=utf-8",
                    Encoding.UTF8.GetBytes(clip), 0, 1, Encoding.UTF8.GetByteCount(clip));
                Require(dispatcher.Invoke(Clipboard.GetText) == clip, "inbound actual UTF-8 clipboard");
                Console.WriteLine("WINDOWS_CLIPBOARD text=exact");
                phone.SendTransferItem(Guid.NewGuid().ToString("D"), null, "image/png", png, 0, 1, png.LongLength);
                Require(dispatcher.Invoke(() => ReadPixels(Clipboard.GetImage())).SequenceEqual(pixels), "inbound actual PNG clipboard");
                Require(snapshot().Transfers.All(t => t.Direction == TransferDirection.INBOUND), "clipboard receive did not send");
                Console.WriteLine("WINDOWS_CLIPBOARD receivedText=exact receivedPngPixels=exact autoEcho=0");

                File.WriteAllBytes(sourceOne, firstBody);
                File.WriteAllBytes(sourceTwo, secondBody);
                var paths = new[] { sourceOne, sourceTwo };
                var expected = new[] { firstBody, secondBody };
                CheckFileUiBatch(phone, snapshot, expected, "system-picker", () => SelectFiles(dispatcher, paths));
                CheckFileUiBatch(phone, snapshot, expected, "wpf-drop", () => DropFiles(dispatcher, paths));
                foreach (string error in new[] { "SOURCE_CHANGED", "SOURCE_RESELECT_REQUIRED" })
                {
                    File.WriteAllBytes(sourceFault, firstBody);
                    Require(dispatcher.Invoke(() => gateway.SendFiles(new[] { sourceFault })).Accepted, "fault source offered");
                    phone.ExpectSourceFailure(error, () =>
                    {
                        if (error == "SOURCE_CHANGED") File.AppendAllText(sourceFault, "new length");
                        else File.Delete(sourceFault);
                    });
                }
                Console.WriteLine("WINDOWS_SOURCES changed=SOURCE_CHANGED removed=SOURCE_RESELECT_REQUIRED unsafeName=sanitized");
                dispatcher.Invoke(() => {
                    SetInputClipboard(Clipboard.Clear);
                    Require(gateway.SendClipboard().ErrorCode == UiErrorCode.CLIPBOARD_EMPTY, "empty clipboard");
                    SetInputClipboard(() => Clipboard.SetFileDropList(new StringCollection { sourceOne }));
                    Require(gateway.SendClipboard().ErrorCode == UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, "file references refused");
                });

                var screen = dispatcher.Invoke(() => (MainViewModel)Application.Current.MainWindow.DataContext);
                var item = dispatcher.Invoke(() =>
                {
                    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                    var tray = typeof(App).GetField("_trayController", privateInstance).GetValue(Application.Current);
                    return (Forms.ToolStripMenuItem)tray.GetType().GetField("_sendClipboardItem", privateInstance).GetValue(tray);
                });
                Action hide = () => dispatcher.Invoke(() => Application.Current.MainWindow?.Hide());
                hide();
                var whitespace = Encoding.UTF8.GetBytes(" \t ");
                phone.SendTransferItem(Guid.NewGuid().ToString("D"), null, "text/plain;charset=utf-8",
                    whitespace, 0, 1, whitespace.Length);
                WindowsFocusProbe.InIndependentEditor("text", () =>
                {
                    dispatcher.Invoke(item.PerformClick);
                    Require(Encoding.UTF8.GetString(phone.ReceiveTransferItem()) == " \t ", "tray whitespace forwarded");
                    WaitFor(() => dispatcher.Invoke(() => screen.TrayTooltipText.Contains("已发送到手机")), "DND tray result after COMMITTED");
                });
                Require(dispatcher.Invoke(() => Application.Current.MainWindow?.IsVisible != true &&
                    !Application.Current.Windows.OfType<FloatingCardWindow>().Any(x => x.IsVisible)),
                    "main panel closed and DND only updated tooltip");
                phone.SendTransferItem(Guid.NewGuid().ToString("D"), null, "image/png", png, 0, 1, png.LongLength);
                dispatcher.Invoke(() => gateway.SetDoNotDisturb(false));
                WindowsFocusProbe.InIndependentEditor("png", () =>
                {
                    dispatcher.Invoke(item.PerformClick);
                    byte[] receivedPng = phone.ReceiveTransferItem();
                    using (var data = new MemoryStream(receivedPng))
                    {
                        var frame = BitmapFrame.Create(data, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        Require(ReadPixels(frame).SequenceEqual(pixels), "tray PNG sent with exact pixels");
                    }
                    WaitFor(() => dispatcher.Invoke(() => Application.Current.Windows.OfType<FloatingCardWindow>().Any(x => x.IsVisible)),
                        "non-DND terminal card");
                });
                Require(dispatcher.Invoke(() => Application.Current.MainWindow?.IsVisible != true), "main panel remains closed");
                Console.WriteLine("WINDOWS_SENT files=2 trayMenu=production-event text=whitespace png=pixels dnd=tooltip panel=closed");
                phone.FaultChecks("m2-fault-" + Guid.NewGuid().ToString("N") + ".bin");
            }
            var resumed = new byte[5 * 1024 * 1024 + 123];
            resumed[0] = 37;
            resumed[resumed.Length - 1] = 91;
            string resumeBatch = Guid.NewGuid().ToString("D");
            string resumeId = Guid.NewGuid().ToString("D");
            written.Add((resumeBatch, resumeId));
            using (var phone = new TlsPhone(binding, marker, peer, pin, true))
                phone.Interrupt(resumeBatch, resumeId, resumedName, resumed);
            WaitFor(() => snapshot().Transfers.Any(x => x.Id == resumeId && x.Phase == TransferPhase.PAUSED_DISCONNECTED),
                "real LAN receive paused on disconnect");
            using (var phone = new TlsPhone(binding, marker, peer, pin, true))
            {
                phone.Resume(resumeBatch, resumeId, resumedName, resumed);
                WaitFor(() => snapshot().Transfers.Any(x => x.Id == resumeId && x.Phase == TransferPhase.COMPLETED),
                    "resumed file published before dropping final ACK");
            }
            using (var phone = new TlsPhone(binding, marker, peer, pin, true)) phone.QueryReceipt(resumeBatch, resumeId, resumed);
            Require(File.ReadAllBytes(resumedPath).SequenceEqual(resumed) &&
                !File.Exists(Path.Combine(directory, Path.GetFileNameWithoutExtension(resumedName) + " (1).txt")),
                "original checkpoint resumed and original ID resolves one file after losing final response");
            Console.WriteLine("WINDOWS_RECOVERY checkpoint=4194304 prefix=verified resumed=exact finalAck=discarded queried=COMMITTED published=1");
            string committedFile = written[0].Id;
            Require(dispatcher.Invoke(gateway.SendClipboard).ErrorCode == UiErrorCode.LINK_UNAVAILABLE,
                "a previously ready command re-checks the disconnected host");
            Require(dispatcher.Invoke(() => receive.OpenReceivedFile(committedFile)).Accepted &&
                dispatcher.Invoke(() => receive.OpenReceivedFolder(committedFile)).Accepted, "both host shell actions accept a committed ID");
            Console.WriteLine("WINDOWS_ACTIONS file=accepted folder=accepted disconnectedCommand=LINK_UNAVAILABLE");
            CheckTrayPathSwitch(dispatcher, binding, marker, peer, pin);
        }
        finally
        {
            File.Delete(first); File.Delete(second); File.Delete(sourceOne); File.Delete(sourceTwo);
            File.Delete(sourceFault); File.Delete(resumedPath); File.Delete(dangerPath);
            byte[] bindingHash;
            using (var hash = SHA256.Create()) bindingHash = hash.ComputeHash(Encoding.UTF8.GetBytes(binding));
            var slot = Path.Combine(directory, ".phonebridge-incoming", BitConverter.ToString(bindingHash).Replace("-", ""));
            foreach (var job in written) File.Delete(Path.Combine(slot,
                Guid.Parse(job.Batch).ToString("N") + "-" + Guid.Parse(job.Id).ToString("N") + ".receipt"));
            if (Directory.Exists(slot) && !Directory.EnumerateFileSystemEntries(slot).Any()) Directory.Delete(slot);
        }
    }

    private static void CheckFileUiBatch(TlsPhone phone, Func<UiStateSnapshot> snapshot, byte[][] expected, string entry, Action submit)
    {
        var prior = new HashSet<string>(snapshot().Transfers.Select(item => item.Id));
        submit();
        var received = new[] { phone.ReceiveTransferItem(), phone.ReceiveTransferItem() };
        Require(expected.All(body => received.Count(bytes => bytes.SequenceEqual(body)) == 1), entry + " received exact multi-file bytes");
        WaitFor(() =>
        {
            var items = snapshot().Transfers.Where(item => !prior.Contains(item.Id)).ToArray();
            return items.Length == 2 && items[0].OperationId == items[1].OperationId &&
                items.All(item => item.Phase == TransferPhase.COMPLETED);
        }, entry + " committed one batch of two");
        Console.WriteLine("WINDOWS_FILE_ENTRY entry={0} files=2 receivedBytes=exact committed=2 batch=one", entry);
    }

    private static void DropFiles(Dispatcher dispatcher, string[] paths)
    {
        var dragStarted = new ManualResetEventSlim();
        var dragStopped = new ManualResetEventSlim();
        var targetReady = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var cancel = new ManualResetEventSlim();
        DragDropEffects effect = DragDropEffects.None;
        DragEventHandler confirmTarget = (sender, args) =>
        {
            if (args.Effects == DragDropEffects.Copy) targetReady.Set();
        };
        var points = dispatcher.Invoke(() =>
        {
            var main = Application.Current.MainWindow;
            main.Topmost = true;
            main.Activate();
            var drop = (FrameworkElement)main.FindName("FileDropZone");
            Require(drop.IsVisible && drop.AllowDrop, "WPF target is visible and accepts drag");
            drop.AddHandler(DragDrop.DragOverEvent, confirmTarget, true);
            var target = drop.PointToScreen(new Point(drop.ActualWidth / 2, drop.ActualHeight / 2));
            var surface = new Border { Background = Brushes.White };
            var source = new Window { Width = 150, Height = 70, Left = main.Left + 20, Top = main.Top + 12,
                WindowStartupLocation = WindowStartupLocation.Manual, WindowStyle = WindowStyle.None, Content = surface,
                ShowInTaskbar = false, Topmost = true, Owner = main };
            surface.QueryContinueDrag += (sender, args) =>
            {
                args.Action = cancel.IsSet || args.EscapePressed ? DragAction.Cancel : release.IsSet ? DragAction.Drop : DragAction.Continue;
                args.Handled = true;
            };
            source.Show();
            return (Source: source, Surface: surface, Drop: drop, Start: surface.PointToScreen(new Point(35, 25)), Target: target);
        });
        try
        {
            Require(SetCursorPos((int)points.Start.X, (int)points.Start.Y), "position on drag source");
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            dispatcher.BeginInvoke(new Action(() =>
            {
                dragStarted.Set();
                try { effect = DragDrop.DoDragDrop(points.Surface, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy); }
                finally { dragStopped.Set(); }
            }));
            Require(dragStarted.Wait(4000), "OLE drag started");
            for (int step = 0; step < 36 && !targetReady.IsSet && !dragStopped.IsSet; step++)
            {
                Thread.Sleep(65);
                Require(SetCursorPos((int)points.Target.X + (step % 2) * 4, (int)points.Target.Y), "position on actual WPF drop zone");
            }
            Require(targetReady.IsSet, "the actual WPF drop zone advertised Copy");
            release.Set();
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            SetCursorPos((int)points.Target.X + 5, (int)points.Target.Y);
            Require(dragStopped.Wait(4000), "native drag completed");
            Require(effect == DragDropEffects.Copy, "OLE drop copied the file-list data");
        }
        finally
        {
            cancel.Set();
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
            SetCursorPos((int)points.Start.X, (int)points.Start.Y);
            dispatcher.Invoke(() => {
                points.Drop.RemoveHandler(DragDrop.DragOverEvent, confirmTarget);
                points.Source.Close();
                Application.Current.MainWindow.Topmost = false;
            });
            dragStarted.Dispose();
            dragStopped.Dispose();
            targetReady.Dispose();
            release.Dispose();
            cancel.Dispose();
        }
    }

    private static void SelectFiles(Dispatcher dispatcher, string[] paths)
    {
        uint uiThread = dispatcher.Invoke(GetCurrentThreadId);
        dispatcher.BeginInvoke(new Action(() =>
        {
            var button = (Button)Application.Current.MainWindow.FindName("PickFilesButton");
            Require(button.IsEnabled && button.IsVisible, "picker button is available");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }));
        IntPtr window = IntPtr.Zero;
        WaitFor(() =>
        {
            EnumThreadWindows(uiThread, (handle, unused) =>
            {
                var name = new StringBuilder(128);
                GetClassName(handle, name, name.Capacity);
                if (name.ToString() != "#32770" || !IsWindowVisible(handle)) return true;
                window = handle;
                return false;
            }, IntPtr.Zero);
            return window != IntPtr.Zero;
        }, "system file dialog");
        var dialog = AutomationElement.FromHandle(window);
        var filename = dialog.FindFirst(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "FileNameControlHost"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1148")));
        var editType = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        var edit = filename?.Current.ControlType == ControlType.Edit ? filename : filename?.FindFirst(TreeScope.Descendants, editType);
        if (edit == null) edit = dialog.FindFirst(TreeScope.Descendants, new AndCondition(editType,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1001")));
        var open = dialog.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "1")));
        Require(edit != null && open != null, "system filename field and Open button");
        string names = String.Join(" ", paths.Select(path => "\"" + path + "\""));
        var editWindow = new IntPtr(edit.Current.NativeWindowHandle);
        Require(editWindow != IntPtr.Zero && SendMessage(editWindow, 0x000C, IntPtr.Zero, names) != IntPtr.Zero,
            "populate the system filename edit field");
        Require(PostMessage(new IntPtr(open.Current.NativeWindowHandle), 0x00F5, IntPtr.Zero, IntPtr.Zero), "click the system Open button");
        WaitFor(() => !IsWindowVisible(window), "system picker accepted the multi-file selection");
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

    private delegate bool FindThreadWindow(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, FindThreadWindow match, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr parameter, string text);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr parameter, IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static void CheckTrayPathSwitch(Dispatcher dispatcher, string binding, string marker, X509Certificate2 peer, byte[] pin,
        bool sampleFocus = true)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var gateway = App.InjectedLiveGateway;
        var smallPath = gateway.GetType().GetMethod("RunSmallTransfer", members);
        var menuItem = dispatcher.Invoke(() =>
        {
            var tray = typeof(App).GetField("_trayController", members).GetValue(Application.Current);
            return (Forms.ToolStripMenuItem)tray.GetType().GetField("_sendClipboardItem", members).GetValue(tray);
        });
        var viewModel = dispatcher.Invoke(() => (MainViewModel)Application.Current.MainWindow.DataContext);
        var menu = (Forms.ContextMenuStrip)menuItem.Owner;
        Action openMenu = () => dispatcher.Invoke(() =>
        {
            menu.Show(Forms.Cursor.Position);
            Require(menu.Visible && menuItem.Enabled, "production menu was opened with LAN ready");
        });
        Action<LinkMode> awaitLink = mode => WaitFor(() => dispatcher.Invoke(gateway.GetSnapshot).Link.Mode == mode, mode.ToString());
        Action<string, Action> observe = (name, operation) =>
        {
            if (sampleFocus) WindowsFocusProbe.InIndependentEditor(name, operation);
            else operation();
        };
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var carrier = System.Threading.Tasks.Task.Run(() =>
        {
            using (var client = listener.AcceptTcpClient())
                smallPath.Invoke(gateway, new object[] { client });
        });
        try
        {
            dispatcher.Invoke(() => gateway.SetDoNotDisturb(true));
            using (var lan = new TlsPhone(binding, marker, peer, pin, true))
            {
                awaitLink(LinkMode.LAN_FULL);
                dispatcher.Invoke(() => SetTrayText("小额剪贴板 ☃"));
                TlsPhone smallPhone = null;
                try
                {
                    observe("small", () =>
                    {
                        openMenu();
                        lan.Dispose();
                        awaitLink(LinkMode.DISCONNECTED);
                        smallPhone = new TlsPhone(binding, marker, peer, pin, true, port, true);
                        awaitLink(LinkMode.BLUETOOTH_ONLY);
                        Console.WriteLine("TRAY_SWITCH phase=rfcomm-ready");
                        Require(dispatcher.Invoke(gateway.GetSnapshot).Link.SupportsRfcommSmallTransfer, "small-transfer HELLO capability");
                        dispatcher.Invoke(() => { menuItem.PerformClick(); menu.Close(); });
                        Console.WriteLine("TRAY_SWITCH phase=menu-clicked");
                        Require(Encoding.UTF8.GetString(smallPhone.ReceiveSmallClipboard()) == "小额剪贴板 ☃", "small path clipboard content");
                        WaitFor(() => dispatcher.Invoke(() => viewModel.TrayTooltipText.Contains("已发送到手机")), "small path receipt feedback");
                        Console.WriteLine("TRAY_SWITCH phase=committed");
                    });
                    var oversized = new string('x', 5242881);
                    var oversize = dispatcher.Invoke(() =>
                    {
                        SetTrayText(oversized);
                        var before = GetClipboardSequenceNumber();
                        var hasText = IsClipboardFormatAvailable(13); // CF_UNICODETEXT
                        var link = gateway.GetSnapshot().Link;
                        var command = CaptureTraySend(viewModel, () =>
                        {
                            menu.Show(Forms.Cursor.Position);
                            try { menuItem.PerformClick(); }
                            finally { menu.Close(); }
                        });
                        Console.WriteLine("TRAY_OVERSIZE actual={0} accepted={1} bytes={2} link={3} rfcommSmall={4} directNegotiated={5} clipboardUnicode={6} clipboardSequenceStable={7} panelClosed={8}",
                            command.ErrorCode, command.Accepted, Encoding.UTF8.GetByteCount(oversized), link.Mode,
                            link.SupportsRfcommSmallTransfer, link.ActiveCapabilities.Contains("WIFI_DIRECT_BOOTSTRAP"), hasText,
                            before == GetClipboardSequenceNumber(), !Application.Current.MainWindow.IsVisible);
                        return command;
                    });
                    smallPhone.Notify("oversize-no-offer"); // The next frame must be ACK, never OFFER.
                    Require(!oversize.Accepted && oversize.ErrorCode == UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED,
                        "exact first tray command oversize error code: " + oversize.ErrorCode);
                    Require(dispatcher.Invoke(() => viewModel.TrayTooltipText.Contains("5 MiB")),
                        "correct oversize feedback: " + dispatcher.Invoke(() => viewModel.TrayTooltipText));
                }
                finally { smallPhone?.Dispose(); }

            }
            using (var lan = new TlsPhone(binding, marker, peer, pin, true))
            {
                awaitLink(LinkMode.LAN_FULL);
                observe("offline", () =>
                {
                    openMenu();
                    lan.Dispose();
                    awaitLink(LinkMode.DISCONNECTED);
                    dispatcher.Invoke(() => { menuItem.PerformClick(); menu.Close(); });
                    Require(dispatcher.Invoke(() => viewModel.TrayTooltipText.Contains("已断开")), "correct offline feedback");
                    Require(dispatcher.Invoke(gateway.SendClipboard).ErrorCode == UiErrorCode.LINK_UNAVAILABLE, "exact host offline error code");
                });
            }
            Require(dispatcher.Invoke(() => !Application.Current.MainWindow.IsVisible &&
                !Application.Current.Windows.OfType<FloatingCardWindow>().Any(x => x.IsVisible)), "DND updates only the tray while panel remains closed");
            Console.WriteLine("WINDOWS_TRAY_SWITCH small=COMMITTED large=BLUETOOTH_SIZE_LIMIT_EXCEEDED offers=0 offline=LINK_UNAVAILABLE panel=closed dnd=tooltip focusSampled={0}", sampleFocus);
        }
        finally
        {
            dispatcher.Invoke(() => menu.Close());
            listener.Stop();
            if (carrier.IsCompleted && carrier.IsFaulted) carrier.GetAwaiter().GetResult();
        }
    }

    private static UiCommandResult CaptureTraySend(MainViewModel viewModel, Action click)
    {
        var field = typeof(MainViewModel).GetField("_activeGateway", BindingFlags.Instance | BindingFlags.NonPublic);
        var gateway = field.GetValue(viewModel);
        var recorder = new TraySendRecorder(gateway);
        field.SetValue(viewModel, recorder.GetTransparentProxy());
        try { click(); }
        finally { field.SetValue(viewModel, gateway); }
        Require(recorder.Calls == 1 && recorder.Result != null, "one formal gateway command from the real tray click");
        return recorder.Result;
    }

    private sealed class TraySendRecorder : RealProxy
    {
        private readonly object _gateway;
        internal int Calls;
        internal UiCommandResult Result;

        internal TraySendRecorder(object gateway) : base(typeof(IPhoneBridgeUiGateway)) { _gateway = gateway; }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            try
            {
                var value = call.MethodBase.Invoke(_gateway, call.Args);
                if (call.MethodName == nameof(IPhoneBridgeUiGateway.SendClipboard)) { Calls++; Result = (UiCommandResult)value; }
                return new ReturnMessage(value, null, 0, call.LogicalCallContext, call);
            }
            catch (TargetInvocationException error) { return new ReturnMessage(error.InnerException, call); }
        }
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);

    private static void CheckPublication(Dispatcher dispatcher, string binding, string marker, X509Certificate2 peer, byte[] pin, string mode)
    {
        bool after = mode.EndsWith("-after");
        bool crash = mode.StartsWith("crash-");
        string batch = binding;
        string id = after ? "00000000-0000-4000-8000-000000000002" : "00000000-0000-4000-8000-000000000001";
        string name = "pb-publish-" + binding + (after ? "-after.bin" : "-before.bin");
        string directory = DesktopReceiveFile.DefaultDirectory();
        string output = Path.Combine(directory, name);
        string slot;
        using (var sha = SHA256.Create()) slot = Path.Combine(directory, ".phonebridge-incoming",
            BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(binding))).Replace("-", ""));
        string journal = Path.Combine(slot, Guid.Parse(batch).ToString("N") + "-" + Guid.Parse(id).ToString("N"));
        string expired = Path.Combine(slot, Guid.Parse(batch).ToString("N") + "-00000000000040008000000000000003");
        var bytes = new byte[5 * 1024 * 1024 + 123];
        bytes[0] = 89;
        bytes[bytes.Length - 1] = 203;

        var gateway = App.InjectedLiveGateway;
        if (crash)
        {
            using (var phone = new TlsPhone(binding, marker, peer, pin, true)) phone.Interrupt(batch, id, name, bytes);
            WaitFor(() => File.Exists(journal + ".checkpoint"), "durable receive checkpoint before restart test");
            var transfers = gateway.GetType().GetField("_transfers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gateway);
            Action<bool> stop = published =>
            {
                if (published != after) return;
                Require(File.Exists(journal + ".receipt") && File.Exists(journal + ".checkpoint") &&
                    File.Exists(output) == after && File.Exists(journal + ".part") != after, "exact publication interruption boundary");
                foreach (var suffix in new[] { ".part", ".checkpoint", ".receipt.tmp" })
                {
                    File.WriteAllText(expired + suffix, "expired fixture");
                    File.SetLastWriteTimeUtc(expired + suffix, DateTime.UtcNow.AddDays(-2));
                }
                Console.WriteLine("WINDOWS_CRASH boundary={0} pid={1} intent=durable published={2} sentReceipt=false",
                    mode, System.Diagnostics.Process.GetCurrentProcess().Id, published);
                Console.Out.Flush();
                Environment.Exit(73);
            };
            transfers.GetType().GetProperty("PublicationBoundary", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(transfers, stop);
            using (var phone = new TlsPhone(binding, marker, peer, pin, true))
            {
                phone.Resume(batch, id, name, bytes);
                Thread.Sleep(5000);
            }
            throw new InvalidOperationException("Receiver failed to exit at the requested boundary.");
        }

        try
        {
            Require(File.Exists(output) == after && File.Exists(journal + ".part") != after, "pre-recovery filesystem state");
            Require(!Directory.EnumerateFiles(slot, Path.GetFileName(expired) + ".*").Any(), "startup removed expired staging group");
            using (var phone = new TlsPhone(binding, marker, peer, pin, true))
            {
                phone.QueryReceipt(batch, id, bytes);
                phone.QueryReceipt(batch, id, bytes);
            }
            Require(File.ReadAllBytes(output).SequenceEqual(bytes) &&
                Directory.EnumerateFiles(directory, Path.GetFileNameWithoutExtension(name) + "*.bin").Count() == 1,
                "exactly one committed result with the original bytes");
            Require(Directory.EnumerateFiles(slot, Path.GetFileName(journal) + ".*").SequenceEqual(new[] { journal + ".receipt" }),
                "only the durable receipt remains");
            Console.WriteLine("WINDOWS_RESTART boundary={0} pid={1} originalId=COMMITTED twice publicationCount=1 sha256={2} expiredStaging=0 temporaryFiles=0",
                mode, System.Diagnostics.Process.GetCurrentProcess().Id, TransferMessage.Hash(new MemoryStream(bytes, false), bytes.Length));
        }
        finally
        {
            File.Delete(output);
            File.Delete(journal + ".receipt");
            if (Directory.Exists(slot) && !Directory.EnumerateFileSystemEntries(slot).Any()) Directory.Delete(slot);
        }
    }

    private static void SetInputClipboard(Action change)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { change(); return; }
            catch (COMException error) when (attempt < 40 && error.HResult == unchecked((int)0x800401d0))
            { Thread.Sleep(25); }
        }
    }

    private static void SetTrayText(string value)
    {
        var owner = new System.Windows.Interop.WindowInteropHelper(Application.Current.MainWindow).EnsureHandle();
        for (int attempt = 0; ; attempt++)
        {
            int result = WriteTrayText(owner, value, (UIntPtr)(uint)value.Length);
            if (result == 0) return;
            if (result != -3 || attempt == 50) throw new InvalidOperationException("test clipboard write failed: " + result);
            Thread.Sleep(Math.Min(20 + attempt * 5, 100));
        }
    }

    [DllImport("phonebridge_windows.dll", EntryPoint = "pb_clipboard_write_text_v1", ExactSpelling = true,
        CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int WriteTrayText(IntPtr owner, string value, UIntPtr units);

    private static byte[] ReadPixels(BitmapSource bitmap)
    {
        Require(bitmap != null && bitmap.PixelWidth == 1 && bitmap.PixelHeight == 1, "clipboard image dimensions");
        var pixels = new byte[4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, 4, 0);
        return pixels;
    }

    private sealed partial class TlsPhone
    {
        private X509Certificate2 transferCertificate;
        private byte[] transferPin;

        internal void ExpectSourceFailure(string expected, Action change)
        {
            var offer = ReadTransfer("OFFER");
            string batch = offer.Text("batchId");
            string id = offer.Text("transferId");
            change();
            WriteTransfer(tls, "ACCEPT", batch, id, ("offset", 0));
            using (var connection = OpenTransferData(batch, id, ReadTransfer("DATA_GRANT"), out var socket))
            using (socket)
                Require(ReadTransfer("CANCEL").Error == expected, "matched source error " + expected);
        }

        internal void Interrupt(string batch, string id, string name, byte[] content)
        {
            OpenFileOffer(batch, id, name, content.Length);
            Require(ReadTransfer("ACCEPT").Size("offset") == 0, "fresh interrupted transfer offset");
            using (var data = OpenTransferData(batch, id, ReadTransfer("DATA_GRANT"), out var client))
            using (client)
            {
                WriteFileRange(data, id, content, 0, 4194304);
                Require(ReadTransfer("PROGRESS").Size("offset") == 4194304, "first checkpoint written");
                socket.Close();
            }
        }

        internal void Resume(string batch, string id, string name, byte[] content)
        {
            WriteTransfer(tls, "TRANSFER_QUERY", batch, id);
            Require(ReadTransfer("TRANSFER_STATUS").Text("status") == "PENDING", "same item pending on a new control path");
            OpenFileOffer(batch, id, name, content.Length);
            var accept = ReadTransfer("ACCEPT");
            Require(accept.Size("offset") == 4194304 && accept.Text("prefixSha256") ==
                TransferMessage.Hash(new MemoryStream(content, false), 4194304), "durable checkpoint prefix verified");
            using (var data = OpenTransferData(batch, id, ReadTransfer("DATA_GRANT"), out var client))
            using (client)
                WriteFileRange(data, id, content, 4194304, content.Length);
            Require(ReadTransfer("PROGRESS").Size("offset") == content.Length, "resume reached declared size");
            var hash = TransferMessage.Hash(new MemoryStream(content, false), content.Length);
            WriteTransfer(tls, "FINISH", batch, id, ("sizeBytes", content.Length), ("sha256", hash));
            // The caller observes the local committed object and closes the connection without reading COMMITTED.
        }

        private void OpenFileOffer(string batch, string id, string name, int length) =>
            WriteTransfer(tls, "OFFER", batch, id, ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"),
                ("displayName", name), ("mimeType", "application/octet-stream"), ("seekable", true),
                ("totalBytes", length), ("batchTotalBytes", length));

        private static void WriteFileRange(Stream output, string id, byte[] content, int start, int end)
        {
            var uuid = TransferMessage.UuidBytes(id);
            var header = new byte[29];
            var block = new byte[TransferMessage.BlockSize];
            for (int offset = start; offset < end;)
            {
                int length = Math.Min(block.Length, end - offset);
                Buffer.BlockCopy(content, offset, block, 0, length);
                TransferMessage.SendBlock(output, header, uuid, offset, block, length);
                offset += length;
            }
        }

        internal void FaultChecks(string name)
        {
            var batch = Guid.NewGuid().ToString("D");
            var id = Guid.NewGuid().ToString("D");
            var fields = new (string, object)[] { ("itemIndex", 0), ("itemCount", 1), ("kind", "FILE"),
                ("displayName", name), ("mimeType", "application/octet-stream"), ("seekable", true),
                ("totalBytes", long.MaxValue), ("batchTotalBytes", long.MaxValue) };
            WriteTransfer(tls, "OFFER", batch, id, fields);
            Require(ReadTransfer("REJECT").Error == "NO_SPACE", "declared receive size exceeds space");

            fields[6] = ("totalBytes", 4);
            fields[7] = ("batchTotalBytes", 4);
            batch = Guid.NewGuid().ToString("D"); id = Guid.NewGuid().ToString("D");
            WriteTransfer(tls, "OFFER", batch, id, fields);
            ReadTransfer("ACCEPT");
            using (var connection = OpenTransferData(batch, id, ReadTransfer("DATA_GRANT"), out var socket))
            using (socket)
                TransferMessage.SendBlock(connection, new byte[29], TransferMessage.UuidBytes(id), 0, new byte[4], 4);
            ReadTransfer("PROGRESS");
            WriteTransfer(tls, "FINISH", batch, id, ("sizeBytes", 4), ("sha256", new String('0', 64)));
            Require(ReadTransfer("CANCEL").Error == "HASH_MISMATCH", "hash failure rejected staged object");

            fields[6] = ("totalBytes", 1048576);
            fields[7] = ("batchTotalBytes", 1048576);
            batch = Guid.NewGuid().ToString("D"); id = Guid.NewGuid().ToString("D");
            WriteTransfer(tls, "OFFER", batch, id, fields);
            ReadTransfer("ACCEPT");
            using (var connection = OpenTransferData(batch, id, ReadTransfer("DATA_GRANT"), out var socket))
            using (socket)
            {
                TransferMessage.SendBlock(connection, new byte[29], TransferMessage.UuidBytes(id), 0, new byte[1024], 1024);
                Notify("传输中通知");
                WriteTransfer(tls, "CANCEL", batch, id, ("body", new { code = "CANCELED", retryable = false }));
                var status = ReadTransfer("TRANSFER_STATUS");
                Require(status.Text("status") == "CANCELED", "cancel adjudicated while file data path is active");
            }
            Require(!File.Exists(Path.Combine(DesktopReceiveFile.DefaultDirectory(), name)), "failed offers produced no file");
            Console.WriteLine("WINDOWS_FAULT noSpace=NO_SPACE wrongHash=HASH_MISMATCH cancel=CANCELED notificationAck=availableDuringTransfer");
        }

        internal string SendTransferItem(string batch, string name, string mime, byte[] bytes, int index, int count, long total)
        {
            string id = Guid.NewGuid().ToString("D");
            var fields = new List<(string, object)> { ("itemIndex", index), ("itemCount", count),
                ("kind", name == null ? "CLIPBOARD" : "FILE"), ("mimeType", mime), ("seekable", name != null),
                ("totalBytes", bytes.Length), ("batchTotalBytes", total) };
            if (name != null) fields.Add(("displayName", name));
            WriteTransfer(tls, "OFFER", batch, id, fields.ToArray());
            Require(ReadTransfer("ACCEPT").Size("offset") == 0, "new receiver accepts at zero");
            if (bytes.Length != 0)
            {
                var grant = ReadTransfer("DATA_GRANT");
                using (var data = OpenTransferData(batch, id, grant, out var client))
                using (client)
                {
                    WriteFileRange(data, id, bytes, 0, bytes.Length);
                }
                while (ReadTransfer("PROGRESS").Size("offset") < bytes.Length) { }
            }
            string hash = TransferMessage.Hash(new MemoryStream(bytes, false), bytes.Length);
            WriteTransfer(tls, "FINISH", batch, id, ("sizeBytes", bytes.Length), ("sha256", hash));
            var receipt = ReadTransfer("COMMITTED");
            Require(receipt.Size("sizeBytes") == bytes.Length && receipt.Text("sha256") == hash, "receipt hash");
            return id;
        }

        internal void QueryReceipt(string batch, string id, byte[] bytes)
        {
            WriteTransfer(tls, "TRANSFER_QUERY", batch, id);
            var receipt = ReadTransfer("COMMITTED");
            Require(receipt.Text("sha256") == TransferMessage.Hash(new MemoryStream(bytes, false), bytes.Length), "query idempotence");
        }

        internal byte[] ReceiveTransferItem()
        {
            var offer = ReadTransfer("OFFER");
            string batch = offer.Text("batchId");
            string id = offer.Text("transferId");
            long length = offer.Size("totalBytes").Value;
            WriteTransfer(tls, "ACCEPT", batch, id, ("offset", 0));
            using (var content = new MemoryStream())
            {
                if (length > 0)
                {
                    var grant = ReadTransfer("DATA_GRANT");
                    using (var data = OpenTransferData(batch, id, grant, out var client))
                    using (client)
                    {
                        var buffer = new byte[TransferMessage.BlockSize];
                        var header = new byte[29];
                        var uuid = TransferMessage.UuidBytes(id);
                        while (content.Length != length)
                        {
                            int count = TransferMessage.ReadBlock(data, header, uuid, content.Length, buffer);
                            Require(count > 0, "transfer stream completed");
                            content.Write(buffer, 0, count);
                        }
                    }
                    WriteTransfer(tls, "PROGRESS", batch, id, ("offset", length));
                }
                var finish = ReadTransfer("FINISH");
                content.Position = 0;
                string hash = TransferMessage.Hash(content, length);
                Require(finish.Size("sizeBytes") == length && finish.Text("sha256") == hash, "finish hash");
                WriteTransfer(tls, "COMMITTED", batch, id, ("sizeBytes", length), ("sha256", hash));
                return content.ToArray();
            }
        }

        internal byte[] ReceiveSmallClipboard()
        {
            var offer = ReadTransfer("OFFER");
            string batch = offer.Text("batchId"), id = offer.Text("transferId");
            int length = checked((int)offer.Size("totalBytes").Value);
            Require(offer.Text("kind") == "CLIPBOARD" && offer.Size("batchTotalBytes") == length, "small clipboard offer");
            WriteTransfer(tls, "ACCEPT", batch, id, ("offset", 0));
            using (var content = new MemoryStream())
            {
                var buffer = new byte[8192];
                while (content.Length < length)
                {
                    int count = TransferMessage.ReadBlock(tls, new byte[29], TransferMessage.UuidBytes(id), content.Length, buffer);
                    Require(count > 0, "small clipboard data block");
                    content.Write(buffer, 0, count);
                    WriteTransfer(tls, "PROGRESS", batch, id, ("offset", content.Length));
                }
                content.Position = 0;
                string hash = TransferMessage.Hash(content, length);
                var finish = ReadTransfer("FINISH");
                Require(finish.Size("sizeBytes") == length && finish.Text("sha256") == hash, "small clipboard FINISH hash");
                WriteTransfer(tls, "COMMITTED", batch, id, ("sizeBytes", length), ("sha256", hash));
                return content.ToArray();
            }
        }

        private SslStream OpenTransferData(string batch, string id, TransferMessage grant, out TcpClient client)
        {
            Require(grant.Text("transferId") == id && grant.Text("batchId") == batch, "matching grant scope");
            client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                client.Connect(IPAddress.Loopback, (int)grant.Size("port").Value);
                client.ReceiveTimeout = client.SendTimeout = 15000;
                var stream = new SslStream(client.GetStream(), false, (source, remote, chain, errors) =>
                {
                    if (remote == null) return false;
                    using (var cert = new X509Certificate2(remote))
                        return transferPin.SequenceEqual(LanIdentity.PublicKeyFingerprint(cert) ?? Array.Empty<byte>());
                });
                stream.AuthenticateAsClient("PhoneBridge Windows", new X509CertificateCollection { transferCertificate },
                    SslProtocols.None, false);
                Require(stream.IsMutuallyAuthenticated, "second pinned mTLS connection");
                WriteTransfer(stream, "DATA_OPEN", batch, id, ("token", grant.Text("token")));
                var ack = TransferMessage.Read(LanControlFrame.Read(stream));
                Require(ack.Text("type") == "DATA_OPEN_OK" && ack.Text("transferId") == id
                    && ack.Text("batchId") == batch && ack.Text("receiverEpoch") == sender
                    && ack.Text("senderEpoch") == receiver, "DATA_OPEN_OK");
                return stream;
            }
            catch { client.Dispose(); throw; }
        }

        private TransferMessage ReadTransfer(string type)
        {
            var frame = LanControlFrame.Read(tls);
            Require(frame != null, "transfer control stream disconnected while waiting for " + type);
            var message = TransferMessage.Read(frame);
            Require(message.Text("type") == type, "expected " + type + " got " + message.Text("type") + " " + message.Error);
            return message;
        }

        private void WriteTransfer(Stream stream, string type, string batch, string id, params (string Key, object Value)[] fields)
        {
            byte[] buffer = TransferMessage.Frame(type, binding, sender, receiver, batch, id, fields);
            stream.Write(buffer, 0, buffer.Length);
        }
    }
}
