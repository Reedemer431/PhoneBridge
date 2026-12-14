using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Input;
using System.Windows.Interop;
#if PHONEBRIDGE_INTEROP
using PhoneBridge.Interop;
#endif
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.ViewModels;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Deterministic headless verification suite for M0-G WPF prototype invariants,
    /// aligned with contracts/ui/ui-v1.schema.json and Plan B (2026-12-02).
    /// Invoked via: PhoneBridge.Desktop.exe --self-test [--dump-ui-json <dir>]
    /// </summary>
    public static class SelfTestRunner
    {
        private sealed class FakeClipboardHost : IClipboardHost
        {
            public string LastCopiedText { get; private set; }

            public bool TryCopySensitiveOtp(string otpText, out string errorMessage)
            {
                LastCopiedText = otpText;
                errorMessage = string.Empty;
                return true;
            }
        }

        private sealed class FakeCardHost : INonActivatingCardHost
        {
            private readonly IntPtr _fixedHwnd = new IntPtr(0x123456);

            public void AttachNonActivatingBehavior(IntPtr hwnd) { }
            public void ShowNoActivate(IntPtr hwnd) { }
            public void MoveNoActivate(IntPtr hwnd, int x, int y, int width, int height) { }
            public IntPtr GetForegroundWindowHandle() { return _fixedHwnd; }
            public string DescribeHostImplementation() { return "FakeCardHost (SelfTest)"; }
        }

        private sealed class FakeConnectedLiveGateway : IPhoneBridgeUiGateway, IPhoneBridgeTransferUiGateway
        {
            private readonly IClipboardHost _clipboard;
            private readonly Dictionary<string, string> _liveOtps = new Dictionary<string, string>();
            private readonly HashSet<string> _committedReceivedIds = new HashSet<string>(StringComparer.Ordinal);
            private readonly UiStateSnapshot _snap;
            private int _opSeq;
            public bool LastOverwriteFlag { get; private set; }
            public PermissionKey? LastOpenedPermission { get; private set; }
            public string LastOpenedFileTransferId { get; private set; }
            public string LastOpenedFolderTransferId { get; private set; }
            public string[] LastSentFiles { get; private set; }
            public bool ClearedVolatile { get; private set; }

            public event EventHandler<UiStateSnapshot> StateChanged;
            public event EventHandler<NotificationCardEventArgs> CardArrived;
            public event EventHandler DismissAllCardsRequested;
            public event EventHandler<TransferTerminalResultEventArgs> TransferTerminalResultArrived;

            public FakeConnectedLiveGateway(IClipboardHost clipboard)
            {
                _clipboard = clipboard;
                _snap = new UiStateSnapshot
                {
                    UiVersion = 1,
                    Revision = 1,
                    Platform = PlatformKind.WINDOWS,
                    SourceMode = DataSourceMode.LIVE,
                    HostConnected = true,
                    HostStatusText = "LIVE 实时会话已连接",
                    Binding = new BindingState
                    {
                        Phase = BindingPhase.BOUND,
                        BindingId = "b-live-1",
                        PeerDeviceName = "测试手机-A",
                        LocalFingerprintShort = "PC-FP-1122",
                        PeerFingerprintShort = "PH-FP-3344",
                        ProtocolCompatible = true,
                        RemainingManualAttempts = 5
                    },
                    Link = new LinkState
                    {
                        Mode = LinkMode.LAN_FULL,
                        ActiveCapabilities = new List<string>
                        {
                            UiProtocolConstants.CapabilityNotificationAck,
                            UiProtocolConstants.CapabilityLanTransfer
                        }
                    },
                    Permissions = new PermissionState
                    {
                        OtpVisibility = OtpVisibilityMode.TIMELY,
                        Items = new List<PermissionItemState>
                        {
                            new PermissionItemState
                            {
                                Key = PermissionKey.LOCAL_NETWORK,
                                Granted = true,
                                Severity = PermissionSeverity.OK,
                                CanOpenSystemEntry = true,
                                Title = "局域网防火墙",
                                StatusLabel = "已放行",
                                ActionLabel = "打开设置"
                            }
                        }
                    },
                    Audio = new AudioState { DesiredEnabled = false, Actual = AudioActualState.OFF },
                    Windows = new WindowsStateSection { DoNotDisturb = false }
                };
            }

            public UiStateSnapshot GetSnapshot() { return _snap; }
            public UiCommandResult ApplyScenario(PrototypeScenario scenario) { return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE"); }
            public UiCommandResult SetSimulatedClipboardMode(SimulatedClipboardMode mode) { return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE"); }
            public UiCommandResult SimulateLinkDrop() { return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE"); }

            public UiCommandResult StartQrPairing(bool overwriteExisting)
            {
                LastOverwriteFlag = overwriteExisting;
                _snap.Binding.Phase = BindingPhase.PAIRING_QR;
                _snap.Binding.IsOverwritePending = overwriteExisting;
                _snap.Binding.QrPayload = "pb://v1?sid=live-s1&fp=PC-FP-1122&addr=192.168.137.1:49152&tok=0123456789abcdef0123456789abcdef&exp=120";
                _snap.Binding.ExpiresInSeconds = 120;
                Publish();
                return UiCommandResult.Ok("live-qr", "LIVE 二维码已开启");
            }

            public UiCommandResult StartManualPairing(bool overwriteExisting)
            {
                LastOverwriteFlag = overwriteExisting;
                _snap.Binding.Phase = BindingPhase.PAIRING_MANUAL;
                _snap.Binding.IsOverwritePending = overwriteExisting;
                _snap.Binding.ManualPairingCode = "87654321";
                _snap.Binding.ExpiresInSeconds = 120;
                Publish();
                return UiCommandResult.Ok("live-manual", "LIVE 配对码已开启");
            }

            public UiCommandResult ConfirmSimulatedPairing(string manualCodeInput) { return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE"); }

            public UiCommandResult CancelPairing()
            {
                _snap.Binding.Phase = string.IsNullOrEmpty(_snap.Binding.BindingId) ? BindingPhase.UNBOUND : BindingPhase.BOUND;
                _snap.Binding.IsOverwritePending = false;
                _snap.Binding.QrPayload = string.Empty;
                _snap.Binding.ManualPairingCode = string.Empty;
                _snap.Binding.ExpiresInSeconds = null;
                Publish();
                return UiCommandResult.Ok("live-cancel", "已取消配对，保留原绑定");
            }

            public UiCommandResult CompleteBluetoothAssociation() { return UiCommandResult.Ok("bt", "ok"); }
            public UiCommandResult UnbindDevice() { return UiCommandResult.Ok("unbind", "ok"); }

            public UiCommandResult OpenPermissionEntry(PermissionKey key)
            {
                LastOpenedPermission = key;
                return UiCommandResult.Ok("perm", "已打开系统入口");
            }

            public UiCommandResult SendFiles(string[] sourceRefs)
            {
                if (_snap.Link.Mode == LinkMode.LAN_FULL && !_snap.Link.SupportsLanTransfer)
                {
                    return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "对端尚不支持局域网文件与剪贴板传输");
                }
                LastSentFiles = sourceRefs;
                _opSeq += 1;
                string opId = "op-live-files-" + _opSeq;
                _snap.Transfers.Insert(0, new TransferState
                {
                    Id = "tx-live-" + _opSeq,
                    OperationId = opId,
                    DisplayName = Path.GetFileName(sourceRefs[0]),
                    IsClipboard = false,
                    Direction = TransferDirection.OUTBOUND,
                    BytesTransferred = 4294967296L,
                    TotalBytes = 4294967313L,
                    Phase = TransferPhase.IN_PROGRESS,
                    CanCancel = true,
                    Reason = UiErrorCode.NONE
                });
                Publish();
                return UiCommandResult.Ok(opId, "正在发送");
            }

            public UiCommandResult SendFilesWithBatchSizes(string[] sourceRefs, long?[] knownSizes) { return SendFiles(sourceRefs); }

            public UiCommandResult SendClipboard()
            {
                if (_snap.Link.Mode == LinkMode.LAN_FULL && !_snap.Link.SupportsLanTransfer)
                {
                    return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "对端尚不支持局域网文件与剪贴板传输");
                }
                _opSeq += 1;
                string opId = "op-live-clip-" + _opSeq;
                _snap.Transfers.Insert(0, new TransferState
                {
                    Id = "clip-live-" + _opSeq,
                    OperationId = opId,
                    DisplayName = "文本",
                    IsClipboard = true,
                    Direction = TransferDirection.OUTBOUND,
                    BytesTransferred = 0L,
                    TotalBytes = 256L,
                    Phase = TransferPhase.IN_PROGRESS,
                    CanCancel = false,
                    Reason = UiErrorCode.NONE
                });
                Publish();
                return UiCommandResult.Ok(opId, "正在发送");
            }

            public void CompleteAsyncOperation(string operationId, bool succeeded, UiErrorCode failReason,
                string userMessage, bool receiptFirst = false)
            {
                foreach (TransferState tx in _snap.Transfers)
                {
                    if (string.Equals(tx.OperationId, operationId, StringComparison.Ordinal))
                    {
                        tx.Phase = succeeded ? TransferPhase.COMPLETED : TransferPhase.FAILED;
                        tx.BytesTransferred = succeeded && tx.TotalBytes.HasValue ? tx.TotalBytes.Value : tx.BytesTransferred;
                        tx.CanCancel = false;
                        tx.Reason = succeeded ? UiErrorCode.NONE : failReason;
                    }
                }
                if (!receiptFirst) Publish();
                EventHandler<TransferTerminalResultEventArgs> term = TransferTerminalResultArrived;
                if (term != null)
                {
                    UiCommandResult res = succeeded
                        ? UiCommandResult.Ok(operationId, userMessage)
                        : UiCommandResult.Fail(failReason, userMessage);
                    term(this, new TransferTerminalResultEventArgs(operationId, res));
                }
                if (receiptFirst) Publish();
            }

            public void SetCapabilities(IList<string> caps)
            {
                _snap.Link.ActiveCapabilities = new List<string>(caps);
                Publish();
            }

            public void RebindPeer(string newBindingId)
            {
                _snap.Binding.BindingId = newBindingId;
                _committedReceivedIds.Clear();
                Publish();
            }

            public NotificationCardModel PushCommittedInboundFile(string transferId, string fileName, long totalBytes)
            {
                _committedReceivedIds.Add(transferId);
                _snap.Transfers.Insert(0, new TransferState
                {
                    Id = transferId,
                    OperationId = "op-" + transferId,
                    DisplayName = fileName,
                    IsClipboard = false,
                    Direction = TransferDirection.INBOUND,
                    BytesTransferred = totalBytes,
                    TotalBytes = totalBytes,
                    Phase = TransferPhase.COMPLETED,
                    CanCancel = false,
                    Reason = UiErrorCode.NONE
                });
                Publish();
                if (_snap.Windows.DoNotDisturb)
                {
                    return null;
                }
                NotificationCardModel card = new NotificationCardModel
                {
                    MessageId = Guid.NewGuid().ToString("D").ToLowerInvariant(),
                    Seq = 1,
                    AppName = "文件已接收",
                    Sender = _snap.Binding.PeerDeviceName,
                    Preview = fileName + " 已校验提交",
                    IsFileComplete = true,
                    TransferId = transferId,
                    LinkLabel = "局域网数据流"
                };
                EventHandler<NotificationCardEventArgs> handler = CardArrived;
                if (handler != null) handler(this, new NotificationCardEventArgs(card));
                return card;
            }

            public void RevokeCommittedInboundFile(string transferId)
            {
                _committedReceivedIds.Remove(transferId);
            }

            public UiCommandResult CancelTransfer(string transferId)
            {
                foreach (TransferState tx in _snap.Transfers)
                {
                    if (string.Equals(tx.Id, transferId, StringComparison.Ordinal) && tx.CanCancel)
                    {
                        tx.Phase = TransferPhase.CANCELED;
                        tx.CanCancel = false;
                        tx.Reason = UiErrorCode.CANCELED;
                        Publish();
                        return UiCommandResult.Ok("cancel-" + transferId, "已取消传输");
                    }
                }
                return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "不可取消");
            }

            public UiCommandResult DeleteTransferRecord(string transferId)
            {
                var record = _snap.Transfers.FirstOrDefault(tx => tx.Id == transferId);
                if (record == null) return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "该传输记录已不存在。");
                if (!record.CanDeleteRecord) return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "只能删除已结束的传输记录。");
                _snap.Transfers.Remove(record);
                Publish();
                return UiCommandResult.Ok("delete-" + transferId, "已删除传输记录");
            }

            public UiCommandResult OpenReceivedFile(string transferId)
            {
                if (string.IsNullOrEmpty(transferId) || transferId.IndexOf('\\') >= 0 || transferId.IndexOf('/') >= 0 || transferId.IndexOf(':') >= 0)
                {
                    return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "禁止传入路径或 URI");
                }
                if (_snap.Binding.Phase != BindingPhase.BOUND || !_committedReceivedIds.Contains(transferId))
                {
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或对象已失效");
                }
                LastOpenedFileTransferId = transferId;
                return UiCommandResult.Ok("open-file-" + transferId, "已打开接收文件");
            }

            public UiCommandResult OpenReceivedFolder(string transferId)
            {
                if (string.IsNullOrEmpty(transferId) || transferId.IndexOf('\\') >= 0 || transferId.IndexOf('/') >= 0 || transferId.IndexOf(':') >= 0)
                {
                    return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "禁止传入路径或 URI");
                }
                if (_snap.Binding.Phase != BindingPhase.BOUND || !_committedReceivedIds.Contains(transferId))
                {
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或对象已失效");
                }
                LastOpenedFolderTransferId = transferId;
                return UiCommandResult.Ok("open-dir-" + transferId, "已打开所在目录");
            }

            public NotificationCardModel PushLiveNotification(string messageId, string otp)
            {
                if (_snap.Windows.HistorySummaries.Count >= UiProtocolConstants.MaxHistoryItems)
                {
                    _snap.Windows.HistorySummaries.RemoveAt(_snap.Windows.HistorySummaries.Count - 1);
                }
                _snap.Windows.HistorySummaries.Insert(0, new HistorySummaryItem
                {
                    ReceivedAt = DateTimeOffset.Now.ToString("o"),
                    AppName = "短信",
                    RedactedSummary = "验证码 ••••"
                });
                Publish();
                if (_snap.Windows.DoNotDisturb)
                {
                    return null;
                }
                if (!string.IsNullOrEmpty(otp))
                {
                    _liveOtps[messageId] = otp;
                }
                NotificationCardModel card = new NotificationCardModel
                {
                    MessageId = messageId,
                    Seq = 1,
                    AppName = "短信",
                    Sender = "示例服务",
                    Preview = "验证码 " + otp,
                    OtpDisplayText = otp,
                    LinkLabel = "局域网 TLS"
                };
                EventHandler<NotificationCardEventArgs> handler = CardArrived;
                if (handler != null) handler(this, new NotificationCardEventArgs(card));
                return card;
            }

            public UiCommandResult CopyOtp(string messageId)
            {
                string digits;
                if (string.IsNullOrEmpty(messageId) || !_liveOtps.TryGetValue(messageId, out digits))
                {
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或过期");
                }
                string err;
                return _clipboard.TryCopySensitiveOtp(digits, out err)
                    ? UiCommandResult.Ok(messageId, "已复制")
                    : UiCommandResult.Fail(UiErrorCode.CLIPBOARD_BUSY, err);
            }

            public void NotifyCardClosed(string messageId)
            {
                if (!string.IsNullOrEmpty(messageId))
                {
                    _liveOtps.Remove(messageId);
                }
            }

            public UiCommandResult SetDoNotDisturb(bool enabled)
            {
                _snap.Windows.DoNotDisturb = enabled;
                if (enabled)
                {
                    _liveOtps.Clear();
                    EventHandler dismiss = DismissAllCardsRequested;
                    if (dismiss != null) dismiss(this, EventArgs.Empty);
                }
                Publish();
                return UiCommandResult.Ok("dnd", enabled ? "勿扰已开" : "勿扰已关");
            }

            public UiCommandResult SetAudioEnabled(bool enabled) { return UiCommandResult.Ok("aud", "ok"); }
            public UiCommandResult SetAudioVolume(int volumePercent) { return UiCommandResult.Fail(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, "n/a"); }
            public UiCommandResult SetAudioMuted(bool muted) { return UiCommandResult.Fail(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, "n/a"); }
            public UiCommandResult TriggerSyntheticNotification(SyntheticNotificationKind kind) { return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE"); }

            public void ClearVolatileMemory()
            {
                ClearedVolatile = true;
                _liveOtps.Clear();
                _snap.Windows.HistorySummaries.Clear();
                EventHandler dismiss = DismissAllCardsRequested;
                if (dismiss != null) dismiss(this, EventArgs.Empty);
                Publish();
            }

            private void Publish()
            {
                _snap.Revision += 1;
                EventHandler<UiStateSnapshot> handler = StateChanged;
                if (handler != null) handler(this, _snap);
            }
        }

        public static int Run(string dumpJsonDir, out string report)
        {
            List<string> lines = new List<string>();
            int passed = 0;
            int failed = 0;

            bool dumpJson = !string.IsNullOrEmpty(dumpJsonDir);
            if (dumpJson)
            {
                Directory.CreateDirectory(dumpJsonDir);
            }

            FakeClipboardHost clipboard = new FakeClipboardHost();
            FakeCardHost cardHost = new FakeCardHost();
            SimulatedPhoneBridgeGateway sim = new SimulatedPhoneBridgeGateway(clipboard);
            LiveHostUnavailableGateway live = new LiveHostUnavailableGateway(false);
            MainViewModel vm = new MainViewModel(sim, live, false);

            List<NotificationCardModel> receivedCards = new List<NotificationCardModel>();
            int dismissCount = 0;
            vm.NotificationCardRequested += delegate(object s, NotificationCardModel c) { receivedCards.Add(c); };
            vm.DismissAllCardsRequested += delegate { dismissCount += 1; };

            RunCheck("1. 扫码/手输配对、错码计数与窗口结束清除敏感字段", delegate
            {
                vm.ApplyScenarioCommand.Execute("UnboundPairingQr");
                Assert(vm.IsPairingQrVisible, "Expected QR pairing view visible");
                Assert(!string.IsNullOrEmpty(vm.Binding.QrPayload), "Expected QR payload during pairing window");
                DumpIfRequested(dumpJsonDir, "snapshot_pairing_qr.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));

                vm.StartManualPairingCommand.Execute(null);
                Assert(vm.IsPairingManualVisible, "Expected Manual pairing view visible");
                Assert(vm.Binding.RemainingManualAttempts == 5, "Expected 5 manual attempts");

                UiCommandResult wrong = sim.ConfirmSimulatedPairing("00000000");
                Assert(!wrong.Accepted && wrong.ErrorCode == UiErrorCode.INVALID_PAIRING_CODE, "Expected INVALID_PAIRING_CODE");
                Assert(vm.Binding.RemainingManualAttempts == 4, "Expected remaining attempts = 4");

                UiCommandResult ok = sim.ConfirmSimulatedPairing("48291073");
                Assert(ok.Accepted && vm.IsBoundSummaryVisible, "Expected bound state after valid manual code");
                Assert(string.IsNullOrEmpty(vm.Binding.ManualPairingCode) && string.IsNullOrEmpty(vm.Binding.QrPayload),
                    "Pairing window sensitive fields must be cleared after commit");
            }, lines, ref passed, ref failed);

            RunCheck("2. 方案 B 仅蓝牙小额传输：≤5,242,880 B 成功，5,242,881 B 拒收 (BLUETOOTH_SIZE_LIMIT_EXCEEDED)", delegate
            {
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                Assert(vm.ShowBluetoothOnlyBanner, "Expected Bluetooth banner visible");
                vm.DismissBluetoothBannerCommand.Execute(null);
                Assert(!vm.ShowBluetoothOnlyBanner, "Expected the Bluetooth banner to close without changing routes");
                sim.SetDoNotDisturb(true);
                Assert(!vm.ShowBluetoothOnlyBanner && vm.CurrentSnapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY,
                    "An update on the same route must not show the dismissed banner");
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                Assert(vm.ShowBluetoothOnlyBanner, "A new Bluetooth-only connection must show the banner");
                Assert(vm.CanSendFile && vm.CanSendClipboard, "Plan B: SEND_FILES & SEND_CLIPBOARD must be clickable in BLUETOOTH_ONLY");
                DumpIfRequested(dumpJsonDir, "snapshot_bluetooth_plan_b.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));

                // Verify paused in-flight >5 MiB LAN batch has reason=LAN_REQUIRED (never BLUETOOTH_SIZE_LIMIT_EXCEEDED)
                bool foundPausedLan = false;
                foreach (TransferState tx in vm.Transfers)
                {
                    if (tx.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY)
                    {
                        Assert(tx.Reason == UiErrorCode.LAN_REQUIRED, "PAUSED_BLUETOOTH_ONLY must have reason=LAN_REQUIRED");
                        foundPausedLan = true;
                    }
                }
                Assert(foundPausedLan, "Expected paused LAN batch entry");

                // Exact 5,242,880 B multi-file batch succeeds
                UiCommandResult smallBatch = sim.SendFilesWithBatchSizes(
                    new string[] { "a.jpg", "b.jpg" },
                    new long?[] { 2621440L, 2621440L });
                Assert(smallBatch.Accepted && smallBatch.ErrorCode == UiErrorCode.NONE, "Exact 5,242,880 B batch should succeed over Bluetooth");
                DumpIfRequested(dumpJsonDir, "result_accepted.json", UiV1JsonSerializer.SerializeResult(smallBatch));

                // 5,242,881 B batch fails with BLUETOOTH_SIZE_LIMIT_EXCEEDED
                UiCommandResult overBatch = sim.SendFilesWithBatchSizes(
                    new string[] { "a.jpg", "b.jpg" },
                    new long?[] { 2621440L, 2621441L });
                Assert(!overBatch.Accepted && overBatch.ErrorCode == UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED,
                    "5,242,881 B batch must fail with BLUETOOTH_SIZE_LIMIT_EXCEEDED");
                DumpIfRequested(dumpJsonDir, "result_bt_over_limit.json", UiV1JsonSerializer.SerializeResult(overBatch));
            }, lines, ref passed, ref failed);

            RunCheck("3. 仅蓝牙旧对端无 RFCOMM_SMALL_TRANSFER 能力返回 UNSUPPORTED_FEATURE", delegate
            {
                vm.ApplyScenarioCommand.Execute("BluetoothLegacyNotifyOnly");
                Assert(vm.CanSendFile && vm.CanSendClipboard, "Button stays clickable in BLUETOOTH_ONLY and host enforces capability");

                UiCommandResult legacyFile = sim.SendFiles(new string[] { "small.txt" });
                Assert(!legacyFile.Accepted && legacyFile.ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE, "Expected UNSUPPORTED_FEATURE on legacy Bluetooth");

                UiCommandResult legacyClip = sim.SendClipboard();
                Assert(!legacyClip.Accepted && legacyClip.ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE, "Expected UNSUPPORTED_FEATURE on legacy Bluetooth clipboard");
            }, lines, ref passed, ref failed);

            RunCheck("4. 托盘 SEND_CLIPBOARD 异常路径：空剪贴板 / 不支持格式 / 占用 / 菜单弹出后断线", delegate
            {
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                receivedCards.Clear();

                // Normal exact 5,242,880 B PNG from tray -> non-activating feedback card (main panel closed)
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.NormalPngSmall);
                UiCommandResult pngOk = vm.SendClipboardFromTray();
                Assert(pngOk.Accepted, "Exact 5,242,880 B PNG clipboard should succeed");
                Assert(receivedCards.Count == 1 && receivedCards[0].IsStatusFeedback && receivedCards[0].FeedbackSucceeded,
                    "Expected non-activating success feedback card from tray");

                // Over-limit PNG over BT
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.OverLimitPng);
                UiCommandResult pngOver = vm.SendClipboardFromTray();
                Assert(!pngOver.Accepted && pngOver.ErrorCode == UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, "Expected BLUETOOTH_SIZE_LIMIT_EXCEEDED");

                // Empty clipboard
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.Empty);
                UiCommandResult empty = vm.SendClipboardFromTray();
                Assert(!empty.Accepted && empty.ErrorCode == UiErrorCode.CLIPBOARD_EMPTY, "Expected CLIPBOARD_EMPTY");
                DumpIfRequested(dumpJsonDir, "result_clipboard_empty.json", UiV1JsonSerializer.SerializeResult(empty));

                // Unsupported format (file ref / HTML)
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.UnsupportedFormat);
                UiCommandResult unsup = vm.SendClipboardFromTray();
                Assert(!unsup.Accepted && unsup.ErrorCode == UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, "Expected CLIPBOARD_UNSUPPORTED_FORMAT");
                DumpIfRequested(dumpJsonDir, "result_clipboard_unsupported.json", UiV1JsonSerializer.SerializeResult(unsup));

                // Clipboard busy
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.Busy);
                UiCommandResult busy = vm.SendClipboardFromTray();
                Assert(!busy.Accepted && busy.ErrorCode == UiErrorCode.CLIPBOARD_BUSY, "Expected CLIPBOARD_BUSY");

                // Link drops after tray menu opened -> LINK_UNAVAILABLE
                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.NormalText);
                sim.SimulateLinkDrop();
                UiCommandResult dropped = vm.SendClipboardFromTray();
                Assert(!dropped.Accepted && dropped.ErrorCode == UiErrorCode.LINK_UNAVAILABLE, "Expected LINK_UNAVAILABLE after link drop");
                DumpIfRequested(dumpJsonDir, "result_link_unavailable.json", UiV1JsonSerializer.SerializeResult(dropped));
            }, lines, ref passed, ref failed);

            RunCheck("5. 勿扰模式下托盘 SEND_CLIPBOARD 不弹窗，更新托盘提示文字", delegate
            {
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                vm.DoNotDisturb = true;
                receivedCards.Clear();

                sim.SetSimulatedClipboardMode(SimulatedClipboardMode.Empty);
                UiCommandResult dndRes = vm.SendClipboardFromTray();
                Assert(!dndRes.Accepted && dndRes.ErrorCode == UiErrorCode.CLIPBOARD_EMPTY, "Expected CLIPBOARD_EMPTY");
                Assert(receivedCards.Count == 0, "DND must NOT show feedback card for tray SEND_CLIPBOARD");
                Assert(vm.TrayTooltipText.IndexOf("剪贴板为空", StringComparison.Ordinal) >= 0,
                    "DND must update tray tooltip text with operation result");
            }, lines, ref passed, ref failed);

            RunCheck("6. UI v1 COPY_OTP 仅传 messageId：保留前导零 002718，关窗后返回 CARD_EXPIRED", delegate
            {
                receivedCards.Clear();
                vm.ApplyScenarioCommand.Execute("NoFocusCopyShowcase");
                Assert(receivedCards.Count == 1, "Expected 1 OTP card displayed");
                NotificationCardModel card = receivedCards[0];
                Assert(string.Equals(card.OtpDisplayText, "002718", StringComparison.Ordinal), "Expected leading-zero OTP 002718 preserved");
                Assert(card.CanCopyOtp, "Expected copy button enabled for timely OTP");
                DumpIfRequested(dumpJsonDir, "cmd_copy_otp.json", UiV1JsonSerializer.SerializeCopyOtpCommand(card.MessageId));

                UiCommandResult copyRes = vm.CopyOtpFromCard(card.MessageId);
                Assert(copyRes.Accepted, "Expected CopyOtp(messageId) succeeded");
                Assert(string.Equals(clipboard.LastCopiedText, "002718", StringComparison.Ordinal), "Expected clipboard received exact 002718");
                Assert(vm.LastCommandFeedback.IndexOf("002718", StringComparison.Ordinal) < 0, "Raw OTP must NOT appear in feedback");

                foreach (HistorySummaryItem h in vm.HistoryItems)
                {
                    Assert(h.RedactedSummary.IndexOf("002718", StringComparison.Ordinal) < 0, "Raw OTP must NOT appear in RAM history");
                }

                // Close card -> synchronously revoke live ID -> late COPY_OTP returns CARD_EXPIRED
                vm.NotifyCardClosed(card.MessageId);
                UiCommandResult lateCopy = vm.CopyOtpFromCard(card.MessageId);
                Assert(!lateCopy.Accepted && lateCopy.ErrorCode == UiErrorCode.CARD_EXPIRED, "Late COPY_OTP after card close must return CARD_EXPIRED");
            }, lines, ref passed, ref failed);

            RunCheck("7. 丢 ACK 同 ID 重发去重（收 2 次，展 1 次，待发清空）", delegate
            {
                int beforeCards = receivedCards.Count;
                UiCommandResult resend = sim.TriggerSyntheticNotification(SyntheticNotificationKind.DuplicateLastOtpResend);
                Assert(resend.Accepted, "Expected duplicate resend handled");
                Assert(receivedCards.Count == beforeCards, "Duplicate messageId must NOT trigger second card");
                Assert((vm.Link.ReceivedFrameCount ?? 0) == 2, "Expected 2 received frames");
                Assert((vm.Link.DisplayedNotificationCount ?? 0) == 1, "Expected 1 displayed notification");
                Assert((vm.Link.DeduplicatedCount ?? 0) == 1, "Expected 1 deduplicated frame");
                Assert(vm.Link.PendingAckCount == 0, "Expected pending ACK queue empty");
            }, lines, ref passed, ref failed);

            RunCheck("8. 平台遮盖 OTP 隐藏复制按钮与权限拒绝反馈", delegate
            {
                receivedCards.Clear();
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                sim.TriggerSyntheticNotification(SyntheticNotificationKind.PlatformRedactedOtp);
                Assert(receivedCards.Count == 1 && !receivedCards[0].CanCopyOtp, "Platform-redacted OTP must hide copy button");

                vm.ApplyScenarioCommand.Execute("PermissionDeniedDegraded");
                Assert(vm.ShowPermissionDegradedBanner, "Expected permission degraded banner");
                UiCommandResult blocked = sim.TriggerSyntheticNotification(SyntheticNotificationKind.NormalMessage);
                Assert(!blocked.Accepted && blocked.ErrorCode == UiErrorCode.PERMISSION_REQUIRED, "Expected PERMISSION_REQUIRED");
            }, lines, ref passed, ref failed);

            RunCheck("9. 音量不可控禁用滑块但保留音频开关 (AUDIO_SESSION_UNAVAILABLE)", delegate
            {
                vm.ApplyScenarioCommand.Execute("AudioVolumeUnavailable");
                Assert(vm.Audio.Actual == AudioActualState.PLAYING_READY, "Expected PLAYING_READY state");
                Assert(!vm.CanControlAudioVolume, "Expected volume slider disabled");
                Assert(vm.ShowAudioVolumeUnavailableNotice, "Expected unavailable notice visible");
                Assert(vm.CanToggleAudio, "Expected audio toggle remains enabled");
                DumpIfRequested(dumpJsonDir, "snapshot_audio_unavailable.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));

                UiCommandResult volRes = sim.SetAudioVolume(40);
                Assert(!volRes.Accepted && volRes.ErrorCode == UiErrorCode.AUDIO_SESSION_UNAVAILABLE, "Expected AUDIO_SESSION_UNAVAILABLE");

                UiCommandResult offRes = sim.SetAudioEnabled(false);
                Assert(offRes.Accepted && vm.Audio.Actual == AudioActualState.OFF, "Expected audio toggle still works");
            }, lines, ref passed, ref failed);

            RunCheck("10. 勿扰立即撤卡、40 条内存环形历史与退出清空", delegate
            {
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                int dismissBefore = dismissCount;
                vm.DoNotDisturb = true;
                Assert(dismissCount > dismissBefore, "Expected DND to dismiss open cards immediately");

                receivedCards.Clear();
                for (int i = 0; i < 45; i++)
                {
                    sim.TriggerSyntheticNotification(SyntheticNotificationKind.NormalMessage);
                }
                Assert(receivedCards.Count == 0, "Expected zero cards shown during DND");
                Assert(vm.HistoryItems.Count == UiProtocolConstants.MaxHistoryItems, "Expected RAM history capped at 40");
                DumpIfRequested(dumpJsonDir, "snapshot_lan_history_40.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));

                vm.ShutdownCleanup();
                Assert(vm.HistoryItems.Count == 0, "Expected RAM history cleared on shutdown cleanup");
            }, lines, ref passed, ref failed);

            RunCheck("11. 协议主版本不兼容与 LIVE 真机宿主未接入诚实隔离", delegate
            {
                vm.ApplyScenarioCommand.Execute("ProtocolVersionMismatch");
                Assert(vm.ShowVersionIncompatibleBanner && !vm.CanSendFile, "Expected version mismatch banner & disabled transfers");

                vm.SwitchToLiveHostCommand.Execute(null);
                Assert(vm.IsLiveMode && vm.ShowLiveHostDisconnectedBanner, "Expected truthful LIVE disconnected state");
                Assert(vm.CurrentSnapshot.SourceMode == DataSourceMode.LIVE && !vm.CurrentSnapshot.HostConnected, "Expected sourceMode=LIVE, hostConnected=false");
                Assert(vm.Link.Mode == LinkMode.DISCONNECTED, "Expected link.mode=DISCONNECTED in detached LIVE mode");
                Assert(!vm.CanSendFile && !vm.CanControlAudioVolume, "Expected LIVE controls disabled while host detached");
                DumpIfRequested(dumpJsonDir, "snapshot_live_detached.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));
                DumpIfRequested(dumpJsonDir, "cmd_send_clipboard.json", UiV1JsonSerializer.SerializeSendClipboardCommand());
                DumpIfRequested(dumpJsonDir, "cmd_send_files.json", UiV1JsonSerializer.SerializeSendFilesCommand(new string[] { "C:\\demo\\a.bin" }));

                UiCommandResult liveCmd = live.StartQrPairing(false);
                Assert(!liveCmd.Accepted && liveCmd.ErrorCode == UiErrorCode.HOST_NOT_CONNECTED, "Expected HOST_NOT_CONNECTED in detached LIVE");
            }, lines, ref passed, ref failed);

            RunCheck("12. WPF 主窗口与无焦点悬浮卡片 XAML 实例化校验", delegate
            {
                vm.SwitchToSimulatedCommand.Execute(null);
                vm.ApplyScenarioCommand.Execute("NoFocusCopyShowcase");
                PhoneBridge.Desktop.Views.MainWindow mainWindow = new PhoneBridge.Desktop.Views.MainWindow(vm);
                Assert(mainWindow.DataContext == vm, "MainWindow DataContext mismatch");

                NotificationCardModel sampleCard = new NotificationCardModel
                {
                    MessageId = Guid.NewGuid().ToString("D").ToLowerInvariant(),
                    Seq = 1,
                    AppName = "短信",
                    Sender = "示例服务",
                    Preview = "本次登录验证码 002718",
                    OtpDisplayText = "002718",
                    LinkLabel = "局域网 TLS"
                };
                PhoneBridge.Desktop.Views.FloatingCardWindow cardWindow =
                    new PhoneBridge.Desktop.Views.FloatingCardWindow(sampleCard, cardHost, vm.CopyOtpFromCard, vm.NotifyCardClosed);
                Assert(!cardWindow.ShowActivated && !cardWindow.ShowInTaskbar && cardWindow.Topmost, "FloatingCardWindow non-activating properties mismatch");
                mainWindow.AllowExit();
            }, lines, ref passed, ref failed);

            RunCheck("13. ISO/IEC 18004 二维码编码器验证（含定位符、定时线、暗模块与长载荷）", delegate
            {
                string payload = "pb://v1?sid=9f8e7d6c5b4a3210&fp=A1B2C3D4E5F60718&addr=192.168.137.1:49152&tok=0123456789abcdef0123456789abcdef&exp=120";
                QrCodeEncoder.QrMatrix qr = QrCodeEncoder.EncodeText(payload);
                Assert(qr.Version >= 1 && qr.Version <= 20, "QR version out of range");
                Assert(qr.Size == qr.Version * 4 + 17, "QR module size mismatch");
                // Verify top-left 7x7 finder center & border
                Assert(qr.GetModule(0, 0) && qr.GetModule(3, 3) && !qr.GetModule(1, 1), "Top-left finder pattern invalid");
                // Verify top-right & bottom-left finder centers
                Assert(qr.GetModule(3, qr.Size - 4) && qr.GetModule(qr.Size - 4, 3), "Secondary finder patterns invalid");
                // Verify fixed dark module at (size - 8, 8)
                Assert(qr.GetModule(qr.Size - 8, 8), "Fixed dark module missing");
                // Verify timing pattern alternating on row 6
                Assert(qr.GetModule(6, 8) && !qr.GetModule(6, 9) && qr.GetModule(6, 10), "Timing pattern invalid");
                // Verify high-capacity UTF-8 payload (Version >= 7 with version info bits)
                string longPayload = payload + "&extra=" + new string('x', 180);
                QrCodeEncoder.QrMatrix qrLong = QrCodeEncoder.EncodeText(longPayload);
                Assert(qrLong.Version >= 7 && qrLong.Size == qrLong.Version * 4 + 17, "Long payload QR version >= 7 expected");
            }, lines, ref passed, ref failed);

            RunCheck("14. 换机确认、提交前取消保留旧绑定，以及跨模式保持 overwriteExisting", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);

                Assert(liveVm.IsLiveMode && liveVm.CurrentSnapshot.HostConnected, "Expected connected LIVE mode");
                Assert(liveVm.IsBoundSummaryVisible && !liveVm.ShowOverwriteConfirm, "Expected initial BOUND state");

                // Clicking StartQrPairing while BOUND asks for overwrite confirmation first
                liveVm.StartQrPairingCommand.Execute(null);
                Assert(liveVm.ShowOverwriteConfirm, "Expected overwrite confirmation prompt while BOUND");

                // Confirm overwrite -> enters PAIRING_QR with overwriteExisting=true
                liveVm.ConfirmOverwriteQrCommand.Execute(null);
                Assert(!liveVm.ShowOverwriteConfirm && liveVm.IsPairingQrVisible, "Expected PAIRING_QR after overwrite confirm");
                Assert(liveGw.LastOverwriteFlag && liveVm.IsOverwriteInProgressBannerVisible, "Expected overwriteExisting=true active");

                // Switching to manual mid-overwrite MUST preserve overwriteExisting=true
                liveVm.StartManualPairingCommand.Execute(null);
                Assert(liveVm.IsPairingManualVisible && liveGw.LastOverwriteFlag, "Manual fallback mid-overwrite must preserve overwriteExisting=true");

                // Cancelling before commit restores old BOUND device cleanly
                liveVm.CancelPairingCommand.Execute(null);
                Assert(liveVm.IsBoundSummaryVisible && liveVm.Binding.BindingId == "b-live-1", "Cancel before commit must preserve old binding");
            }, lines, ref passed, ref failed);

            RunCheck("15. 权限入口命令与无发送者历史标题格式化（对接 NotificationInbox）", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);

                liveVm.OpenPermissionEntryCommand.Execute(PermissionKey.LOCAL_NETWORK);
                Assert(liveGw.LastOpenedPermission == PermissionKey.LOCAL_NETWORK, "OpenPermissionEntryCommand must dispatch to LIVE gateway");

                HistorySummaryItem noSender = new HistorySummaryItem { AppName = "短信", Sender = string.Empty, RedactedSummary = "验证码 ••••" };
                HistorySummaryItem withSender = new HistorySummaryItem { AppName = "短信", Sender = "示例服务", RedactedSummary = "验证码 ••••" };
                Assert(string.Equals(noSender.HeaderTitle, "短信", StringComparison.Ordinal), "Empty sender must not render trailing separator");
                Assert(string.Equals(withSender.HeaderTitle, "短信 · 示例服务", StringComparison.Ordinal), "Non-empty sender must render App · Sender");
            }, lines, ref passed, ref failed);

            RunCheck("16. LIVE 宿主活卡复制 002718、关窗 CARD_EXPIRED、勿扰撤卡与 40 条 RAM 历史退出清空", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);
                List<NotificationCardModel> liveCards = new List<NotificationCardModel>();
                int liveDismiss = 0;
                liveVm.NotificationCardRequested += delegate(object s, NotificationCardModel c) { liveCards.Add(c); };
                liveVm.DismissAllCardsRequested += delegate { liveDismiss += 1; };

                string msgId = "25a40d7b-4123-4f50-a709-5528adff1ef6";
                liveGw.PushLiveNotification(msgId, "002718");
                Assert(liveCards.Count == 1 && liveCards[0].CanCopyOtp, "Expected LIVE OTP card arrived");

                UiCommandResult copied = liveVm.CopyOtpFromCard(msgId);
                Assert(copied.Accepted && string.Equals(liveClip.LastCopiedText, "002718", StringComparison.Ordinal), "Expected LIVE leading-zero copy");

                liveVm.NotifyCardClosed(msgId);
                UiCommandResult expired = liveVm.CopyOtpFromCard(msgId);
                Assert(!expired.Accepted && expired.ErrorCode == UiErrorCode.CARD_EXPIRED, "Expected CARD_EXPIRED after LIVE card close");

                // DND dismisses open cards and records only RAM summaries (capped at 40)
                liveVm.ToggleDoNotDisturbCommand.Execute(null);
                Assert(liveVm.DoNotDisturb && liveDismiss > 0, "Expected LIVE DND to dismiss cards");
                Assert(liveVm.TrayTooltipText.IndexOf("勿扰", StringComparison.Ordinal) >= 0, "Expected tray tooltip reflects DND");

                int cardsBefore = liveCards.Count;
                for (int i = 0; i < 45; i++)
                {
                    liveGw.PushLiveNotification(Guid.NewGuid().ToString("D").ToLowerInvariant(), "002718");
                }
                Assert(liveCards.Count == cardsBefore, "DND must suppress new LIVE cards");
                Assert(liveVm.HistoryItems.Count == UiProtocolConstants.MaxHistoryItems, "LIVE RAM history must cap at 40");

                liveVm.ShutdownCleanup();
                Assert(liveGw.ClearedVolatile && liveVm.HistoryItems.Count == 0, "ShutdownCleanup must clear LIVE volatile RAM history");
            }, lines, ref passed, ref failed);

            RunCheck("17. 正常与托盘启动默认 LIVE、宿主故障展示与显式 --simulated 入口校验", delegate
            {
                Assert(App.ShouldStartInLiveMode(new string[0]), "No-arg launch must default to LIVE mode");
                Assert(App.ShouldStartInLiveMode(new string[] { "--tray" }), "--tray launch must default to LIVE mode");
                Assert(App.ShouldStartInLiveMode(new string[] { "--live" }), "--live launch must enter LIVE mode");
                Assert(!App.ShouldStartInLiveMode(new string[] { "--simulated" }), "--simulated must enter SIMULATED mode");
                Assert(!App.ShouldStartInLiveMode(new string[] { "--SIMULATED" }), "--SIMULATED case-insensitive check");

                LiveHostUnavailableGateway faulted = new LiveHostUnavailableGateway(true);
                UiStateSnapshot faultSnap = faulted.GetSnapshot();
                faultSnap.HostStatusText = "无法启动局域网通知宿主。请检查 PhoneBridge 是否已在运行。";
                faultSnap.LastCommandFeedback = faultSnap.HostStatusText;

                MainViewModel faultVm = new MainViewModel(sim, faulted, App.ShouldStartInLiveMode(new string[0]));
                Assert(faultVm.IsLiveMode && faultVm.ShowLiveHostDisconnectedBanner, "Faulted LIVE launch must show LIVE fault banner");
                Assert(!faultVm.CanStartPairing && !faultVm.CanSendFile && !faultVm.CanSendClipboard, "Faulted LIVE launch must disable pairing & transfer actions");
                Assert(string.Equals(faultVm.LinkBadgeText, "宿主不可用", StringComparison.Ordinal), "Expected host-unavailable link badge");
                Assert(string.Equals(faultVm.TrayTooltipText, "PhoneBridge - LIVE 宿主不可用", StringComparison.Ordinal), "Expected host-unavailable tray tooltip");
                Assert(faultVm.PairingUnavailableHint.IndexOf("无法启动局域网通知宿主", StringComparison.Ordinal) >= 0, "Expected exact host fault text in pairing hint");

                faultVm.SwitchToSimulatedCommand.Execute(null);
                Assert(faultVm.IsSimulatedMode && faultVm.CanStartPairing, "Explicit switch to SIMULATED must remain usable");
            }, lines, ref passed, ref failed);

            RunCheck("18. M2 本机接收文件完成卡片 OPEN_RECEIVED_FILE/FOLDER 仅传 transferId、>4 GiB 计数与勿扰收件", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);
                List<NotificationCardModel> cards = new List<NotificationCardModel>();
                liveVm.NotificationCardRequested += delegate(object s, NotificationCardModel c) { cards.Add(c); };

                const long over4GiB = 4294967313L;
                liveGw.PushCommittedInboundFile("local-7", "archive_4gib.bin", over4GiB);
                Assert(cards.Count == 1 && cards[0].CanOpenReceivedFile, "Expected inbound file completion card");
                Assert(string.Equals(cards[0].TransferId, "local-7", StringComparison.Ordinal), "Expected TransferId=local-7 on card");
                Assert(liveVm.Transfers.Count == 1 && liveVm.Transfers[0].CanOpenReceivedObject, "Expected completed inbound file row openable");
                Assert(liveVm.Transfers[0].BytesTransferred == over4GiB && liveVm.Transfers[0].ProgressPercent == 100.0, "Expected exact >4 GiB 64-bit progress");

                DumpIfRequested(dumpJsonDir, "snapshot_m2_inbound_4gib.json", UiV1JsonSerializer.SerializeSnapshot(liveVm.CurrentSnapshot));
                DumpIfRequested(dumpJsonDir, "cmd_open_received_file.json", UiV1JsonSerializer.SerializeOpenReceivedFileCommand("local-7"));
                DumpIfRequested(dumpJsonDir, "cmd_open_received_folder.json", UiV1JsonSerializer.SerializeOpenReceivedFolderCommand("local-7"));

                UiCommandResult openFile = liveVm.OpenReceivedFileFromCard("local-7");
                UiCommandResult openDir = liveVm.OpenReceivedFolderFromCard("local-7");
                Assert(openFile.Accepted && string.Equals(liveGw.LastOpenedFileTransferId, "local-7", StringComparison.Ordinal), "OPEN_RECEIVED_FILE must pass transferId");
                Assert(openDir.Accepted && string.Equals(liveGw.LastOpenedFolderTransferId, "local-7", StringComparison.Ordinal), "OPEN_RECEIVED_FOLDER must pass transferId");

                // Raw path or URI MUST be rejected
                UiCommandResult rawPath = liveVm.OpenReceivedFileFromCard("C:\\Users\\test\\Downloads\\sample.bin");
                Assert(!rawPath.Accepted && rawPath.ErrorCode == UiErrorCode.INVALID_ARGUMENT, "Raw path must be rejected");

                // Expired/revoked receipt or rebind MUST return CARD_EXPIRED
                liveGw.RevokeCommittedInboundFile("local-7");
                UiCommandResult expired = liveVm.OpenReceivedFileFromCard("local-7");
                Assert(!expired.Accepted && expired.ErrorCode == UiErrorCode.CARD_EXPIRED, "Revoked receipt must return CARD_EXPIRED");

                // Under DND, inbound file STILL commits into queue without popping card or auto-launching viewer
                liveVm.ToggleDoNotDisturbCommand.Execute(null);
                int cardCountBefore = cards.Count;
                liveGw.PushCommittedInboundFile("local-dnd-8", "silent.pdf", 1048593L);
                Assert(cards.Count == cardCountBefore, "DND must suppress file completion popup card");
                Assert(liveVm.Transfers[0].Id == "local-dnd-8" && liveVm.Transfers[0].CanOpenReceivedObject, "DND must still commit inbound file into queue");
                Assert(liveVm.Transfers[0].CanDeleteRecord, "Completed inbound transfer must be deletable");
                liveVm.DeleteTransferRecordCommand.Execute("local-dnd-8");
                Assert(liveVm.Transfers.All(tx => tx.Id != "local-dnd-8"), "Delete command must remove the selected row");
                Assert(liveVm.OpenReceivedFileFromCard("local-dnd-8").Accepted, "Deleting history must keep the receipt usable");
            }, lines, ref passed, ref failed);

            RunCheck("19. M2 选择器绑定代际校验、LAN_TRANSFER 能力协商展示与断线 PAUSED_DISCONNECTED", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);

                // Picker binding generation matches -> succeeds; 4 GiB - 17 B shows <= 99% before COMPLETED
                UiCommandResult okPick = liveVm.SendPickedFilesFromUi(
                    new string[] { "D:\\sample\\big.bin" },
                    DataSourceMode.LIVE,
                    "b-live-1");
                Assert(okPick.Accepted && liveVm.Transfers[0].ProgressPercent <= 99.0, "In-progress 4 GiB transfer must not round to 100% before COMPLETED");
                DumpIfRequested(dumpJsonDir, "cmd_cancel_transfer.json", UiV1JsonSerializer.SerializeCancelTransferCommand(liveVm.Transfers[0].Id));

                // Rebind while picker open -> SESSION_MISMATCH, does not forward to new peer
                liveGw.RebindPeer("b-live-2");
                UiCommandResult stalePick = liveVm.SendPickedFilesFromUi(
                    new string[] { "D:\\sample\\secret.bin" },
                    DataSourceMode.LIVE,
                    "b-live-1");
                Assert(!stalePick.Accepted && stalePick.ErrorCode == UiErrorCode.SESSION_MISMATCH, "Stale binding token from picker must return SESSION_MISMATCH");

                // LAN_FULL without LAN_TRANSFER capability -> accurate guidance & UNSUPPORTED_FEATURE
                liveGw.SetCapabilities(new List<string> { UiProtocolConstants.CapabilityNotificationAck });
                Assert(liveVm.CanSendFile && liveVm.DropzoneSubtitleText.IndexOf("UNSUPPORTED_FEATURE", StringComparison.Ordinal) >= 0,
                    "LAN_FULL without LAN_TRANSFER must stay clickable and show accurate unsupported guidance");
                UiCommandResult noCap = liveVm.SendFilesFromUi(new string[] { "D:\\sample\\a.txt" });
                Assert(!noCap.Accepted && noCap.ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE, "Missing LAN_TRANSFER must return UNSUPPORTED_FEATURE");

                // Link drop transitions in-flight simulated file to PAUSED_DISCONNECTED + LINK_UNAVAILABLE
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                sim.SimulateLinkDrop();
                Assert(vm.Transfers[0].Phase == TransferPhase.PAUSED_DISCONNECTED && vm.Transfers[0].Reason == UiErrorCode.LINK_UNAVAILABLE,
                    "In-flight file must enter PAUSED_DISCONNECTED + LINK_UNAVAILABLE on link drop");
                DumpIfRequested(dumpJsonDir, "snapshot_m2_paused_disconnected.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));
            }, lines, ref passed, ref failed);

            RunCheck("20. M2 托盘与闭窗异步发送：正在发送 -> COMMITTED 已发送到手机 及勿扰提示更新", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);
                liveVm.SetMainWindowVisibilityProbe(delegate { return false; }); // Main panel closed

                List<NotificationCardModel> feedbackCards = new List<NotificationCardModel>();
                liveVm.NotificationCardRequested += delegate(object s, NotificationCardModel c) { feedbackCards.Add(c); };

                // Tray SEND_CLIPBOARD -> initial OFFER accepted ("正在发送") -> COMMITTED ("已发送到手机")
                UiCommandResult offerRes = liveVm.SendClipboardFromTray();
                Assert(offerRes.Accepted && feedbackCards.Count == 1 && feedbackCards[0].Sender == "正在发送"
                    && feedbackCards[0].IsSendPending && !feedbackCards[0].FeedbackSucceeded,
                    "Expected initial non-activating card after OFFER");

                liveGw.CompleteAsyncOperation(offerRes.OperationId, true, UiErrorCode.NONE, "已发送到手机");
                Assert(feedbackCards.Count == 2 && feedbackCards[1].FeedbackSucceeded && feedbackCards[1].Preview == "已发送到手机"
                    && feedbackCards[1].MessageId == feedbackCards[0].MessageId && !feedbackCards[1].IsSendPending,
                    "Expected COMMITTED non-activating feedback card delivered exactly once while panel stays closed");

                // Under DND, async tray SEND_CLIPBOARD failure updates TrayTooltipText without popping cards
                liveVm.ToggleDoNotDisturbCommand.Execute(null);
                feedbackCards.Clear();
                UiCommandResult dndOffer = liveVm.SendClipboardFromTray();
                Assert(feedbackCards.Count == 0 && liveVm.TrayTooltipText.IndexOf("正在发送", StringComparison.Ordinal) >= 0,
                    "Expected DND tray tooltip updated on OFFER without popup card");

                liveGw.CompleteAsyncOperation(dndOffer.OperationId, false, UiErrorCode.LINK_UNAVAILABLE, "设备未连接");
                Assert(feedbackCards.Count == 0 && liveVm.TrayTooltipText.IndexOf("LINK_UNAVAILABLE", StringComparison.Ordinal) >= 0,
                    "Expected DND tray tooltip updated on async failure without popup card");
            }, lines, ref passed, ref failed);

            RunCheck("21. M3 扩展订阅 subscribeDirectV1 与旧 v1 投影兼容、旧宿主隐藏直连入口与 33 项错误码", delegate
            {
                Assert(Enum.GetValues(typeof(UiErrorCode)).Length == 33, "Expected exactly 33 UiErrorCode values matching M3 schema");

                // Legacy LIVE gateway lacking IPhoneBridgeDirectUiGateway hides Wi-Fi Direct UI and returns UNSUPPORTED_FEATURE
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway legacyLiveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel legacyVm = new MainViewModel(sim, legacyLiveGw, true);
                Assert(!legacyVm.ShowWifiDirectSection && legacyVm.Link.Direct == null,
                    "Legacy gateway omitting link.direct must hide Wi-Fi Direct UI section");
                string legacyJson = UiV1JsonSerializer.SerializeSnapshot(legacyVm.CurrentSnapshot);
                Assert(legacyJson.IndexOf("\"direct\"", StringComparison.Ordinal) < 0,
                    "Legacy snapshot JSON must omit link.direct");
                UiCommandResult legacyDirectCmd = legacyVm.SetWifiDirectEnabledFromUi(true);
                Assert(!legacyDirectCmd.Accepted && legacyDirectCmd.ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE,
                    "Legacy gateway must return UNSUPPORTED_FEATURE for SET_WIFI_DIRECT_ENABLED");

                // Simulated gateway supports BOTH strict legacy GetSnapshot() and SubscribeDirectV1()
                vm.SwitchToSimulatedCommand.Execute(null);
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                Assert(vm.ShowWifiDirectSection && vm.Link.Direct != null && vm.Link.Direct.Phase == WifiDirectPhase.OFF,
                    "Direct-subscribed ViewModel must receive link.direct");
                UiStateSnapshot strictLegacy = sim.GetSnapshot();
                Assert(strictLegacy.Link.Direct == null && !strictLegacy.Link.SupportsWifiDirectBootstrap,
                    "Legacy GetSnapshot() must project strict M1/M2 schema without link.direct or WIFI_DIRECT_BOOTSTRAP");
            }, lines, ref passed, ref failed);

            RunCheck("22. M3 无线直连建链时序、禁止提前 READY、省略 peerAddress、原 ID 恢复与幂等关闭", delegate
            {
                vm.SwitchToSimulatedCommand.Execute(null);

                // Regular LAN already active (even without Bluetooth capability strings) -> keeps regular LAN without opening GO
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                UiCommandResult keepLan = vm.SetWifiDirectEnabledFromUi(true);
                Assert(keepLan.Accepted && vm.Link.Mode == LinkMode.LAN_FULL && vm.Link.Direct.Phase == WifiDirectPhase.OFF,
                    "Regular LAN_FULL must stay active without starting a redundant Wi-Fi Direct GO");

                // Bluetooth-only with paused >5 MiB batch (id=file-1)
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                Assert(vm.Transfers[0].Id == "file-1" && vm.Transfers[0].Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY,
                    "Expected initial paused >5 MiB transfer file-1");

                // Start -> NEGOTIATING -> JOINING -> AUTHENTICATING must NOT prematurely report LAN_FULL / READY
                UiCommandResult startRes = vm.SetWifiDirectEnabledFromUi(true);
                Assert(startRes.Accepted && vm.Link.Direct.Phase == WifiDirectPhase.NEGOTIATING && vm.Link.Mode == LinkMode.BLUETOOTH_ONLY,
                    "NEGOTIATING must keep link.mode=BLUETOOTH_ONLY");
                Assert(vm.Transfers[0].StatusReason.IndexOf("正在建立无线直连", StringComparison.Ordinal) >= 0,
                    "Paused batch must indicate Wi-Fi Direct bootstrap in progress");

                sim.SimulateDirectTransition(WifiDirectPhase.JOINING, UiErrorCode.NONE, true);
                Assert(vm.Link.Mode == LinkMode.BLUETOOTH_ONLY && !vm.Link.IsDirectReady, "JOINING must not prematurely show READY");
                sim.SimulateDirectTransition(WifiDirectPhase.AUTHENTICATING, UiErrorCode.NONE, true);
                Assert(vm.Link.Mode == LinkMode.BLUETOOTH_ONLY && !vm.Link.IsDirectReady, "AUTHENTICATING must not prematurely show READY");

                // Authenticated READY -> LAN_FULL + LAN_TRANSFER, peerAddress omitted, file-1 resumed under original ID!
                sim.SimulateDirectTransition(WifiDirectPhase.READY, UiErrorCode.NONE, true);
                Assert(vm.Link.IsDirectReady && vm.Link.Mode == LinkMode.LAN_FULL && vm.Link.SupportsLanTransfer,
                    "READY must publish LAN_FULL with LAN_TRANSFER");
                Assert(string.IsNullOrEmpty(vm.Link.PeerAddress), "READY must omit peerAddress");
                Assert(vm.Transfers[0].Id == "file-1" && vm.Transfers[0].Phase == TransferPhase.IN_PROGRESS && vm.Transfers[0].Reason == UiErrorCode.NONE,
                    "Paused batch must resume under original transfer ID file-1");

                string directReadyJson = UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot);
                Assert(directReadyJson.IndexOf("\"peerAddress\"", StringComparison.Ordinal) < 0,
                    "Serialized direct READY snapshot must not contain peerAddress");
                Assert(directReadyJson.IndexOf("DIRECT-PB-", StringComparison.Ordinal) < 0
                    && directReadyJson.IndexOf("passphrase", StringComparison.OrdinalIgnoreCase) < 0,
                    "Snapshot JSON must never contain Wi-Fi Direct SSID or passphrase");
                DumpIfRequested(dumpJsonDir, "snapshot_m3_direct_ready.json", directReadyJson);
                DumpIfRequested(dumpJsonDir, "cmd_set_wifi_direct_on.json", UiV1JsonSerializer.SerializeSetWifiDirectEnabledCommand(true));
                DumpIfRequested(dumpJsonDir, "cmd_set_wifi_direct_off.json", UiV1JsonSerializer.SerializeSetWifiDirectEnabledCommand(false));

                // Legacy consumer sees ordinary LAN_FULL without direct object or peerAddress
                UiStateSnapshot legacyReady = sim.GetSnapshot();
                Assert(legacyReady.Link.Mode == LinkMode.LAN_FULL && legacyReady.Link.Direct == null && string.IsNullOrEmpty(legacyReady.Link.PeerAddress),
                    "Legacy projection of READY must appear as ordinary LAN_FULL without peerAddress");

                // User stop -> immediate OFF + NONE; repeated stop is idempotent
                UiCommandResult stop1 = vm.SetWifiDirectEnabledFromUi(false);
                UiCommandResult stop2 = vm.SetWifiDirectEnabledFromUi(false);
                Assert(stop1.Accepted && stop2.Accepted && vm.Link.Direct.Phase == WifiDirectPhase.OFF && vm.Link.Direct.ErrorCode == UiErrorCode.NONE,
                    "SET_WIFI_DIRECT_ENABLED(false) must return to OFF + NONE and be idempotent");
            }, lines, ref passed, ref failed);

            RunCheck("23. M3 硬件/运行时错误映射、旧对端 UNSUPPORTED_FEATURE 与拒绝后不自动重弹", delegate
            {
                vm.SwitchToSimulatedCommand.Execute(null);

                // Legacy Bluetooth peer lacking WIFI_DIRECT_BOOTSTRAP -> UNSUPPORTED_FEATURE
                vm.ApplyScenarioCommand.Execute("BluetoothLegacyNotifyOnly");
                UiCommandResult oldPeer = vm.SetWifiDirectEnabledFromUi(true);
                Assert(!oldPeer.Accepted && oldPeer.ErrorCode == UiErrorCode.UNSUPPORTED_FEATURE,
                    "Peer without WIFI_DIRECT_BOOTSTRAP must return UNSUPPORTED_FEATURE");

                // Decline / unavailable -> FAILED + localized retryable message, paused transfer shows 等待直连或局域网恢复
                vm.ApplyScenarioCommand.Execute("BluetoothSmallTransferReady");
                sim.SimulateDirectTransition(WifiDirectPhase.FAILED, UiErrorCode.DIRECT_JOIN_DECLINED, true);
                Assert(vm.Link.Direct.Phase == WifiDirectPhase.FAILED && vm.Link.Direct.ErrorCode == UiErrorCode.DIRECT_JOIN_DECLINED,
                    "Expected FAILED + DIRECT_JOIN_DECLINED");
                Assert(vm.Transfers[0].StatusReason.IndexOf("等待直连或局域网恢复", StringComparison.Ordinal) >= 0,
                    "Paused batch after direct failure must prompt 等待直连或局域网恢复");
                Assert(vm.CanTriggerWifiDirectAction && vm.WifiDirectActionButtonText == "重试直连",
                    "Declined direct state must keep manual retry available without auto-reopening");
                DumpIfRequested(dumpJsonDir, "snapshot_m3_direct_declined.json", UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot));

                sim.SimulateDirectTransition(WifiDirectPhase.FAILED, UiErrorCode.DIRECT_JOIN_UNAVAILABLE, true);
                Assert(vm.WifiDirectStatusText.IndexOf("可能已取消或网络不可用", StringComparison.Ordinal) >= 0,
                    "DIRECT_JOIN_UNAVAILABLE must explain cancelled-or-unavailable ambiguity");

                // Missing permission surfaces quick permission entry button
                sim.SimulateDirectTransition(WifiDirectPhase.FAILED, UiErrorCode.PERMISSION_REQUIRED, true);
                Assert(vm.ShowWifiDirectPermissionAction, "PERMISSION_REQUIRED must expose permission shortcut");

                // Hardware no-adapter: supported=false, action button disabled, command returns DIRECT_NO_ADAPTER
                sim.SimulateDirectTransition(WifiDirectPhase.OFF, UiErrorCode.NONE, false);
                Assert(!vm.CanTriggerWifiDirectAction, "Unsupported hardware must disable start button");
                UiCommandResult noAdapterRes = vm.SetWifiDirectEnabledFromUi(true);
                Assert(!noAdapterRes.Accepted && noAdapterRes.ErrorCode == UiErrorCode.DIRECT_NO_ADAPTER,
                    "Unsupported adapter must fail with DIRECT_NO_ADAPTER");
                DumpIfRequested(dumpJsonDir, "result_direct_no_adapter.json", UiV1JsonSerializer.SerializeResult(noAdapterRes));
            }, lines, ref passed, ref failed);

            RunCheck("24. M3 蓝牙音频托盘与主面板一致性、空权限列表就绪判定与输出设备展示", delegate
            {
                FakeClipboardHost liveClip = new FakeClipboardHost();
                FakeConnectedLiveGateway liveGw = new FakeConnectedLiveGateway(liveClip);
                MainViewModel liveVm = new MainViewModel(sim, liveGw, true);

                // Healthy LIVE snapshot without explicit WINDOWS_BLUETOOTH denial must allow toggling audio when BOUND
                Assert(liveVm.CanToggleAudio, "BOUND LIVE host without explicit WINDOWS_BLUETOOTH denial must allow audio toggle");
                Assert(liveVm.PermissionsPageSummary.Contains("手机 PhoneBridge"), "Blank LIVE permission summary should guide the user to the phone");
                var bluetooth = new PermissionItemState
                {
                    Key = PermissionKey.WINDOWS_BLUETOOTH,
                    Granted = false,
                    Severity = PermissionSeverity.DEGRADED
                };
                liveGw.GetSnapshot().Permissions.Items.Add(bluetooth);
                Assert(liveVm.CanToggleAudio, "Unconfirmed RFCOMM readiness must not block the independent audio service");
                bluetooth.Severity = PermissionSeverity.BLOCKED;
                Assert(!liveVm.CanToggleAudio, "Explicit Bluetooth denial must still block starting audio");

                // Simulated tray + main panel share identical audio desired & actual state + output endpoint display
                vm.SwitchToSimulatedCommand.Execute(null);
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                using (TrayIconController tray = new TrayIconController(vm, delegate { }, delegate { }))
                {
                    Assert(vm.AudioDesiredEnabled && vm.Audio.Actual == AudioActualState.PLAYING_READY, "Expected initial PLAYING_READY");
                    Assert(vm.AudioFriendlyStatusText.IndexOf("Realtek USB Audio", StringComparison.Ordinal) >= 0,
                        "Expected OutputDeviceName surfaced in AudioFriendlyStatusText");

                    vm.ToggleAudioEnabledCommand.Execute(null);
                    Assert(!vm.AudioDesiredEnabled && vm.Audio.Actual == AudioActualState.OFF,
                        "Audio toggle off must release to OFF");

                    vm.ToggleAudioEnabledCommand.Execute(null);
                    Assert(vm.AudioDesiredEnabled && vm.Audio.Actual == AudioActualState.PLAYING_READY,
                        "Audio toggle on must restore PLAYING_READY");
                }
            }, lines, ref passed, ref failed);

            RunCheck("25. 手动断开与重新连接（保留绑定、暂停音频与在途文件并同步 UI 状态）", delegate
            {
                vm.SwitchToSimulatedCommand.Execute(null);
                vm.ApplyScenarioCommand.Execute("LanFullNormal");
                string bindingBefore = vm.Binding.BindingId;
                Assert(vm.CanToggleManualConnection && vm.ManualConnectionActionLabel == "断开连接",
                    "Expected initial manual action label '断开连接' while connected");

                vm.ToggleManualConnectionCommand.Execute(null);
                Assert(vm.Binding.Phase == BindingPhase.BOUND && vm.Binding.BindingId == bindingBefore,
                    "Manual disconnect must preserve active binding");
                Assert(vm.Link.Mode == LinkMode.DISCONNECTED && vm.IsManuallyDisconnected,
                    "Manual disconnect must mark link DISCONNECTED and ManuallyDisconnected=true");
                Assert(vm.ManualConnectionActionLabel == "连接" && vm.IsManualConnectAction,
                    "Manual disconnect must flip button label to '连接'");
                Assert(vm.AudioDesiredEnabled && vm.Audio.Actual == AudioActualState.OFF,
                    "Manual disconnect must pause audio while preserving desired intent");
                Assert(!vm.CanSendFile, "File transfer must be disabled while manually disconnected");

                string disconnectedJson = UiV1JsonSerializer.SerializeSnapshot(vm.CurrentSnapshot);
                Assert(disconnectedJson.IndexOf("\"manuallyDisconnected\":true", StringComparison.Ordinal) >= 0,
                    "Serialized snapshot must emit manuallyDisconnected:true");
                DumpIfRequested(dumpJsonDir, "snapshot_manual_disconnected.json", disconnectedJson);
                DumpIfRequested(dumpJsonDir, "command_set_connection_disabled.json", UiV1JsonSerializer.SerializeSetConnectionEnabledCommand(false));
                DumpIfRequested(dumpJsonDir, "command_set_connection_enabled.json", UiV1JsonSerializer.SerializeSetConnectionEnabledCommand(true));

                vm.ToggleManualConnectionCommand.Execute(null);
                Assert(vm.Link.Mode == LinkMode.LAN_FULL && !vm.IsManuallyDisconnected,
                    "Manual reconnect must restore link and clear ManuallyDisconnected");
                Assert(vm.ManualConnectionActionLabel == "断开连接",
                    "Manual reconnect must flip button label back to '断开连接'");
                Assert(vm.Audio.Actual == AudioActualState.PLAYING_READY,
                    "Manual reconnect must restore audio when desiredEnabled=true");
            }, lines, ref passed, ref failed);

            RunCheck("26. 弹窗四角堆叠、皮肤与设置恢复", delegate
            {
                var path = Path.Combine(Path.GetTempPath(), "pb-popup-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var prefs = new PopupPreferences(path);
                    Assert(prefs.Corner == PopupCorner.BottomRight && prefs.Skin == PopupSkin.White, "Unexpected popup defaults");
                    var settings = new Views.MainWindow(vm, prefs);
                    var card = new Views.FloatingCardWindow(new NotificationCardModel(), cardHost, null, null);
                    var work = new System.Windows.Rect(-1920, 40, 1920, 1040);
                    foreach (System.Windows.Controls.RadioButton position in settings.PopupCornerOptions.Children)
                    {
                        position.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        var corner = (PopupCorner)position.Tag;
                        bool left = corner == PopupCorner.TopLeft || corner == PopupCorner.BottomLeft;
                        bool top = corner == PopupCorner.TopLeft || corner == PopupCorner.TopRight;
                        var first = FloatingCardManager.CardPosition(corner, work, 356, 124, 14, 14, 0);
                        var next = FloatingCardManager.CardPosition(corner, work, 356, 100, 14, 14, 132);
                        Assert(first.X == (left ? -1906 : -370) && first.Y == (top ? 54 : 942), "Incorrect first card position");
                        Assert(next.X == first.X && next.Y == (top ? 186 : 834), "Incorrect card order or spacing");
                        foreach (System.Windows.Controls.RadioButton skinButton in settings.PopupSkinOptions.Children)
                        {
                            skinButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            var skin = (PopupSkin)skinButton.Tag;
                            var restored = new PopupPreferences(path);
                            Assert(restored.Corner == corner && restored.Skin == skin, "Settings selection did not persist");
                            card.ApplyAppearance(corner, skin);
                            var color = ((System.Windows.Media.SolidColorBrush)card.CardRoot.Background).Color;
                            var expected = (System.Windows.Media.Color)ThemeManager.LoadPalette(skin == PopupSkin.Black)["BgSurfaceColor"];
                            Assert(color == expected, "Card background does not match selected skin");
                        }
                    }
                    card.Close();
                    settings.AllowExit();
                    settings.Close();
                }
                finally { File.Delete(path); }
            }, lines, ref passed, ref failed);

            RunCheck("27. 剪贴板全局快捷键注册、换键冲突、重启与停用", delegate
            {
                var path = Path.Combine(Path.GetTempPath(), "pb-hotkey-" + Guid.NewGuid().ToString("N"));
                const ModifierKeys mods = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
                const int first = 0x85, second = 0x86; // F22 and F23
                var gateway = new FakeConnectedLiveGateway(new FakeClipboardHost());
                var hotKeyVm = new MainViewModel(sim, gateway, true);
                try {
                    var previous = System.Windows.PresentationSource.CurrentSources.OfType<HwndSource>().ToList();
                    using (var key = new ClipboardHotKey(() => hotKeyVm.SendClipboardFromTray(), path))
                    using (var other = new ClipboardHotKey(() => { }, path + ".other")) {
                        Assert(key.KeyCode == 0, "Fresh installs should wait for opt-in");
                        var settings = new Views.MainWindow(hotKeyVm, new PopupPreferences(path + ".popup"), key);
                        settings.HotKeyCtrl.IsChecked = settings.HotKeyAlt.IsChecked = settings.HotKeyShift.IsChecked = true;
                        settings.HotKeyMainKey.SelectedItem = settings.HotKeyMainKey.Items
                            .Cast<System.Windows.Controls.ComboBoxItem>().Single(x => (int)x.Tag == first);
                        settings.SaveHotKey.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        settings.AllowExit();
                        settings.Close();
                        other.Apply(mods, second);
                        Assert(key.KeyCode == first && other.KeyCode == second, key.Status + " " + other.Status);
                        key.Apply(mods, second);
                        Assert(key.KeyCode == first && key.Status.Contains("占用"), "Conflict lost previous hotkey");
                        var windows = System.Windows.PresentationSource.CurrentSources.OfType<HwndSource>()
                            .Except(previous).ToList();
                        foreach (var window in windows)
                            SendMessage(window.Handle, 0x0312, new IntPtr(1), new IntPtr((first << 16) | (int)mods));
                        Assert(hotKeyVm.Transfers.Count == 1 && hotKeyVm.Transfers[0].IsClipboard,
                            "One hotkey message should enqueue one clipboard transfer");
                        other.Apply(ModifierKeys.None, 0);
                        key.Apply(mods, second);
                        Assert(key.KeyCode == second, "Could not take the released hotkey");
                        other.Apply(mods, first);
                        Assert(other.KeyCode == first, "Old hotkey still registered after reassignment");
                    }
                    using (var restored = new ClipboardHotKey(() => { }, path)) {
                        Assert(restored.Modifiers == mods && restored.KeyCode == second && restored.Status.Contains("已启用"),
                            "Hotkey did not survive restart");
                        restored.Apply(ModifierKeys.None, 'X');
                        Assert(restored.KeyCode == second, "Invalid input replaced the saved hotkey");
                        restored.Apply(ModifierKeys.None, 0);
                        Assert(!File.Exists(path) && restored.KeyCode == 0, "Disable did not clear the hotkey");
                    }
                } finally { File.Delete(path); File.Delete(path + ".other"); }
            }, lines, ref passed, ref failed);

            RunCheck("28. 长文件名、胶囊收展和图文安全间距", delegate
            {
                var message = new NotificationCardModel {
                    AppName = new string('长', 100), Sender = new string('海', 120) + ".pdf",
                    Preview = "2.4 MB · 来自手机", IsFileComplete = true, TransferId = "layout-check",
                    ReceivedAt = DateTimeOffset.Now
                };
                var window = new Views.FloatingCardWindow(message, cardHost, null, null);
                var root = (System.Windows.FrameworkElement)window.Content;
                Action layout = delegate {
                    root.Measure(new System.Windows.Size(window.Width, double.PositiveInfinity));
                    root.Arrange(new System.Windows.Rect(0, 0, window.Width, root.DesiredSize.Height));
                    root.UpdateLayout();
                    var icon = window.MessageTile.TranslatePoint(new System.Windows.Point(), root);
                    var title = window.SenderText.TranslatePoint(new System.Windows.Point(), root);
                    var app = window.AppNameText.TranslatePoint(new System.Windows.Point(), root);
                    var clock = window.TimeText.TranslatePoint(new System.Windows.Point(), root);
                    Assert(icon.X + window.MessageTile.ActualWidth <= title.X && window.SenderText.ActualWidth > 0,
                        "File icon overlaps title or title collapsed");
                    Assert(app.X + window.AppNameText.ActualWidth <= clock.X, "App name covers timestamp");
                };
                foreach (var skin in new[] { PopupSkin.White, PopupSkin.Black }) {
                    window.ApplyAppearance(PopupCorner.BottomRight, skin);
                    layout();
                    double initial = root.ActualHeight;
                    window.SetExpanded(true, false);
                    layout();
                    Assert(window.ActionArea.ActualHeight > 0 && window.ActionArea.IsHitTestVisible, "Missing file actions");
                    if (skin == PopupSkin.Black) Assert(root.ActualHeight > initial, "Island did not expand");
                    window.SetExpanded(false, false);
                    layout();
                    Assert(!window.ActionArea.IsHitTestVisible && window.ActionArea.MaxHeight == 0, "Hidden actions still clickable");
                    if (skin == PopupSkin.Black) Assert(Math.Abs(root.ActualHeight - initial) < 1, "Collapsed height changed");
                    else {
                        Assert(root.ActualHeight < initial, "Glass card did not collapse");
                        window.SetExpanded(true, false);
                        layout();
                        Assert(Math.Abs(root.ActualHeight - initial) < 1, "Glass height changed on reopening");
                    }
                }
                window.Close();
            }, lines, ref passed, ref failed);

            RunCheck("29. 右键关闭当前弹窗，不触发文件操作或重复回执", delegate
            {
                foreach (var skin in new[] { PopupSkin.White, PopupSkin.Black })
                {
                    int closed = 0, opened = 0;
                    var message = new NotificationCardModel {
                        MessageId = "dismiss-only", Sender = "路线.pdf", AppName = "文件已接收",
                        Preview = "来自手机", IsFileComplete = true, TransferId = "right-click"
                    };
                    var card = new Views.FloatingCardWindow(message, cardHost, null,
                        id => { if (id == message.MessageId) closed++; }, id => { opened++; return null; });
                    card.ApplyAppearance(PopupCorner.BottomRight, skin);
                    card.SetExpanded(true, false);
                    var click = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
                        Environment.TickCount, System.Windows.Input.MouseButton.Right) {
                        RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent
                    };
                    card.OpenFileButton.RaiseEvent(click);
                    Assert(click.Handled && closed == 1 && opened == 0, "Right-click must only dismiss this card");
                    if (System.Windows.SystemParameters.ClientAreaAnimation) card.Close();
                    Assert(closed == 1, "Duplicate dismissal");
                }
            }, lines, ref passed, ref failed);

#if PHONEBRIDGE_INTEROP
            RunCheck("30. 暂停保活帧需双端协商，校验任务和断点", delegate
            {
                var id = PhoneBridge.Interop.TransferMessage.UuidBytes("12345678-9abc-4def-8123-456789abcdef");
                var frame = new byte[PhoneBridge.Interop.TransferMessage.BlockHeaderSize];
                PhoneBridge.Interop.TransferMessage.WriteBlockHeader(frame, id, 42, 0);
                Func<bool, long, int> decode = (enabled, offset) => {
                    using (var input = new MemoryStream(frame))
                        return PhoneBridge.Interop.TransferMessage.ReadBlock(input, new byte[frame.Length],
                            id, offset, new byte[1024], enabled);
                };
                Action<bool, long> reject = (enabled, offset) => {
                    try { decode(enabled, offset); } catch (InvalidDataException) { return; }
                    throw new InvalidDataException("Invalid pause heartbeat accepted");
                };
                Assert(decode(true, 42) == -1, "Pause incorrectly treated as EOF");
                reject(false, 42);
                reject(true, 41);
                frame[5] ^= 1;
                reject(true, 42);
            }, lines, ref passed, ref failed);
#endif
            RunCheck("31. 并发发送各自原位更新，已关闭的卡片单独提示结果", delegate
            {
                var gateway = new FakeConnectedLiveGateway(new FakeClipboardHost());
                var screen = new MainViewModel(sim, gateway, true);
                var manager = new FloatingCardManager(cardHost, null, null);
                screen.NotificationCardRequested += (s, card) => manager.ShowCard(card);
                Func<Views.FloatingCardWindow[]> visible = () => System.Windows.Application.Current.Windows
                    .OfType<Views.FloatingCardWindow>().Where(w => w.IsVisible).ToArray();
                try
                {
                    var first = screen.SendClipboardFromTray();
                    var original = visible().Single();
                    var second = screen.SendClipboardFromTray();
                    var other = visible().Single(w => w != original);
                    var third = screen.SendFilesFromExplorer(new[] { "test.txt" });
                    var file = visible().Single(w => w != original && w != other);

                    gateway.CompleteAsyncOperation(first.OperationId, true, UiErrorCode.NONE, "已发送到手机");
                    Assert(visible().Length == 3 && original.IsVisible && original.SenderText.Text == "发送成功"
                        && original.PreviewText.Text == "已发送到手机" && other.SenderText.Text == "正在发送",
                        "Receipt must update only the matching window, even at the stack limit");
                    gateway.CompleteAsyncOperation(second.OperationId, false, UiErrorCode.LINK_UNAVAILABLE, "设备未连接",
                        receiptFirst: true);
                    Assert(visible().Length == 3 && other.IsVisible && other.SenderText.Text.Contains("LINK_UNAVAILABLE"),
                        "Failure must replace the matching pending send");

                    file.DismissImmediately();
                    gateway.CompleteAsyncOperation(third.OperationId, true, UiErrorCode.NONE, "已发送到手机");
                    var receipt = visible().Single(w => w != original && w != other);
                    Assert(receipt != file && receipt.SenderText.Text == "发送成功",
                        "A dismissed send should get a fresh result window");
                }
                finally { manager.DismissAll(); }
            }, lines, ref passed, ref failed);

            RunCheck("32. 资源管理器发送保留单文件，多选及文件夹生成单个 ZIP", delegate
            {
                var root = Path.Combine(Path.GetTempPath(), "pb-selection-" + Guid.NewGuid().ToString("N"));
                var folder = Path.Combine(root, "资料 甲");
                var nested = Path.Combine(folder, "文件.txt");
                var single = Path.Combine(root, "文件.txt");
                var token = System.Threading.CancellationToken.None;
                Directory.CreateDirectory(Path.Combine(folder, "空目录"));
                try {
                    File.WriteAllText(single, "first");
                    File.WriteAllText(nested, "第二份");
                    Assert(ExplorerArchive.Prepare(new[] { single }, token) == null, "Single file was packed");
                    string temp;
                    using (var archive = ExplorerArchive.Prepare(new[] { folder }, token)) {
                        temp = archive.FilePath;
                        Assert(Path.GetFileName(temp) == "资料 甲.zip", "Wrong folder archive name");
                        using (var zip = new System.IO.Compression.ZipArchive(File.OpenRead(temp))) {
                            Assert(zip.GetEntry("资料 甲/空目录/") != null, "Empty directory lost");
                            using (var reader = new StreamReader(zip.GetEntry("资料 甲/文件.txt").Open()))
                                Assert(reader.ReadToEnd() == "第二份", "Folder content mismatch");
                        }
                    }
                    Assert(!File.Exists(temp), "Temporary ZIP leaked");
                    using (var archive = ExplorerArchive.Prepare(new[] { folder, nested, single }, token))
                    using (var zip = new System.IO.Compression.ZipArchive(File.OpenRead(archive.FilePath))) {
                        Assert(zip.GetEntry("资料 甲/文件.txt") != null && zip.GetEntry("文件.txt") != null &&
                            zip.GetEntry("文件 (2).txt") != null, "Mixed selection lost a same-name file");
                    }
                    try {
                        ExplorerArchive.Prepare(new[] { single, Path.Combine(root, "missing") }, token);
                        Assert(false, "Partial archive was accepted");
                    } catch (FileNotFoundException) { }
#if PHONEBRIDGE_INTEROP
                    using (var service = new PhoneBridge.Interop.DesktopTransfer("test", 0, () => root,
                        (type, bytes) => UiErrorCode.NONE, () => { }, (id, result) => { }, item => { })) {
                        service.Ready(1, new PhoneBridge.Interop.WireHeader { Capabilities = new[] { "LAN_TRANSFER" } },
                            frame => 0, () => { });
                        Assert(service.Files(new[] { single }).Accepted, "Original file was rejected");
                        using (var archive = ExplorerArchive.Prepare(new[] { single, nested }, token)) {
                            temp = archive.FilePath;
                            var result = service.Files(new[] { temp }, archive);
                            var queued = service.Snapshot().Single(x => x.OperationId == result.OperationId);
                            Assert(result.Accepted && queued.DisplayName.EndsWith(".zip") && File.Exists(temp),
                                "Queued archive must remain available");
                            Assert(service.Cancel(queued.Id).Accepted && !File.Exists(temp), "Canceled ZIP was not removed");
                        }
                    }
#endif
                    Assert(File.Exists(single) && File.Exists(nested), "Source files must be retained");
                } finally { Directory.Delete(root, true); }
            }, lines, ref passed, ref failed);

#if PHONEBRIDGE_INTEROP
            RunCheck("33. 蓝牙名称、备注重启与恢复、换绑隔离", delegate
            {
                var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
                try
                {
                    var prefs = new DesktopPreferences(root.FullName);
                    prefs.Bind("a");
                    Assert(prefs.Display("a") == "我的手机", "fallback");
                    prefs.Observe("a", "手机 A");
                    Assert(!prefs.Rename("a", "\r\n") && !prefs.Rename("a", new string('A', 33)), "invalid alias");
                    Assert(prefs.Rename("a", new string('a', 32)), "32 characters");
                    Assert(prefs.Rename("a", "工作\r手机"), "alias");
                    prefs = new DesktopPreferences(root.FullName);
                    prefs.Bind("a");
                    Assert(prefs.Display("a") == "工作手机", "persistence");
                    Assert(prefs.Rename("a", null) && prefs.Display("a") == "手机 A", "restore");
                    prefs.Bind("b");
                    prefs.Observe("a", "late");
                    Assert(!prefs.Rename("a", "late") && prefs.Display("b") == "我的手机", "isolation");
                    prefs.Bind(null);
                    Assert(prefs.Display(null) == "未绑定手机", "unbind");
                }
                finally { root.Delete(true); }
            }, lines, ref passed, ref failed);

            RunCheck("34. 切换目录、检查点恢复、同名文件与记录定位", delegate
            {
                var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
                try
                {
                    var a = root.CreateSubdirectory("a").FullName;
                    var b = root.CreateSubdirectory("b").FullName;
                    var prefs = new DesktopPreferences(root.FullName);
                    var binding = Guid.NewGuid().ToString();
                    var batch = Guid.NewGuid().ToString();
                    var id = Guid.NewGuid();
                    prefs.SetDirectory(a);
                    var stage = new DesktopReceiveFile(prefs.Route(binding, batch, id.ToString(), true), id, "x.txt", binding, batch);
                    stage.Write(0, new byte[] { 1 }, 0, 1);
                    prefs.SetDirectory(b);
                    stage.Suspend();
                    prefs = new DesktopPreferences(root.FullName);
                    try { prefs.SetDirectory(Path.Combine(b, "missing")); throw new Exception("invalid folder"); }
                    catch (IOException) { }
                    Assert(prefs.DirectoryPath == b, "keep previous");
                    File.WriteAllText(Path.Combine(a, "x.txt"), "other");
                    using (var resume = new DesktopReceiveFile(prefs.Route(binding, batch, id.ToString(), false), id, "x.txt", binding, batch))
                    {
                        Assert(resume.Length == 1, "checkpoint");
                        var file = resume.Publish(1, resume.Prefix());
                        Assert(file == Path.Combine(a, "x (1).txt") && DesktopReceiveFile.IsPublished(file, resume.PublishedIdentity, 1), "destination");
                        File.Move(file, Path.Combine(b, "x.txt"));
                        Assert(!DesktopReceiveFile.IsPublished(file, resume.PublishedIdentity, 1), "moved");
                    }
                }
                finally { root.Delete(true); }
            }, lines, ref passed, ref failed);
#endif
            lines.Add(string.Format("SUMMARY: passed={0}, failed={1}", passed, failed));
            report = string.Join(Environment.NewLine, lines.ToArray());
            return failed == 0 ? 0 : 1;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        private static void DumpIfRequested(string dir, string fileName, string json)
        {
            if (string.IsNullOrEmpty(dir)) return;
            File.WriteAllText(Path.Combine(dir, fileName), json, new UTF8Encoding(false));
        }

        private static void RunCheck(string name, Action body, List<string> lines, ref int passed, ref int failed)
        {
            try
            {
                body();
                passed += 1;
                lines.Add("[PASS] " + name);
            }
            catch (Exception ex)
            {
                failed += 1;
                lines.Add("[FAIL] " + name + " -> " + ex.Message);
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
