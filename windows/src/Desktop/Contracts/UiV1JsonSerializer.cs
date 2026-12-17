using System;
using System.Collections.Generic;
using System.Text;

namespace PhoneBridge.Desktop.Contracts
{
    /// <summary>
    /// Zero-dependency JSON serializer emitting strict contracts/ui/ui-v1.schema.json payloads
    /// for snapshots, commands, and command results.
    /// </summary>
    public static class UiV1JsonSerializer
    {
        public static string SerializeSnapshot(UiStateSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{");
            AppendInt(sb, "uiVersion", s.UiVersion, false);
            AppendLong(sb, "revision", s.Revision, true);
            AppendString(sb, "platform", s.Platform.ToString(), true);
            AppendString(sb, "sourceMode", s.SourceMode.ToString(), true);
            AppendBool(sb, "hostConnected", s.HostConnected, true);

            sb.Append(",\"binding\":");
            WriteBinding(sb, s.Binding);

            sb.Append(",\"link\":");
            WriteLink(sb, s.Link);

            sb.Append(",\"permissions\":");
            WritePermissions(sb, s.Permissions);

            sb.Append(",\"transfers\":");
            WriteTransfers(sb, s.Transfers);

            if (s.Audio != null)
            {
                sb.Append(",\"audio\":");
                WriteAudio(sb, s.Audio);
            }

            if (s.Platform == PlatformKind.WINDOWS && s.Windows != null)
            {
                sb.Append(",\"windows\":");
                WriteWindowsSection(sb, s.Windows);
            }

            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeResult(UiCommandResult r)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{");
            AppendBool(sb, "accepted", r.Accepted, false);
            if (r.Accepted)
            {
                AppendString(sb, "operationId", r.OperationId, true);
            }
            AppendString(sb, "errorCode", r.ErrorCode.ToString(), true);
            AppendString(sb, "userMessage", r.UserMessage, true);
            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeSendClipboardCommand()
        {
            return "{\"command\":\"SEND_CLIPBOARD\"}";
        }

        public static string SerializeSendFilesCommand(string[] sourceRefs)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"command\":\"SEND_FILES\",\"sourceRefs\":[");
            if (sourceRefs != null)
            {
                for (int i = 0; i < sourceRefs.Length; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append(Quote(sourceRefs[i]));
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static string SerializeCopyOtpCommand(string messageId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"command\":\"COPY_OTP\",\"messageId\":");
            sb.Append(Quote(messageId));
            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeOpenReceivedFileCommand(string transferId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"command\":\"OPEN_RECEIVED_FILE\",\"transferId\":");
            sb.Append(Quote(transferId));
            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeOpenReceivedFolderCommand(string transferId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"command\":\"OPEN_RECEIVED_FOLDER\",\"transferId\":");
            sb.Append(Quote(transferId));
            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeCancelTransferCommand(string transferId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"command\":\"CANCEL_TRANSFER\",\"transferId\":");
            sb.Append(Quote(transferId));
            sb.Append("}");
            return sb.ToString();
        }

        public static string SerializeSetWifiDirectEnabledCommand(bool enabled)
        {
            return enabled
                ? "{\"command\":\"SET_WIFI_DIRECT_ENABLED\",\"enabled\":true}"
                : "{\"command\":\"SET_WIFI_DIRECT_ENABLED\",\"enabled\":false}";
        }

        public static string SerializeSetConnectionEnabledCommand(bool enabled)
        {
            return enabled
                ? "{\"command\":\"SET_CONNECTION_ENABLED\",\"enabled\":true}"
                : "{\"command\":\"SET_CONNECTION_ENABLED\",\"enabled\":false}";
        }

        private static void WriteBinding(StringBuilder sb, BindingState b)
        {
            sb.Append("{");
            AppendString(sb, "phase", b.Phase.ToString(), false);
            if (b.Phase == BindingPhase.BOUND && !string.IsNullOrEmpty(b.BindingId))
            {
                AppendString(sb, "bindingId", b.BindingId, true);
            }
            if (!string.IsNullOrEmpty(b.PeerDeviceName))
            {
                AppendString(sb, "peerDeviceName", b.PeerDeviceName, true);
            }
            if (!string.IsNullOrEmpty(b.LocalFingerprintShort))
            {
                AppendString(sb, "localFingerprintShort", b.LocalFingerprintShort, true);
            }
            if (!string.IsNullOrEmpty(b.PeerFingerprintShort))
            {
                AppendString(sb, "peerFingerprintShort", b.PeerFingerprintShort, true);
            }
            AppendBool(sb, "companionAssociated", b.CompanionAssociated, true);
            AppendBool(sb, "bluetoothPaired", b.BluetoothPaired, true);
            if (b.BluetoothPairingAvailable.HasValue)
                AppendBool(sb, "bluetoothPairingAvailable", b.BluetoothPairingAvailable.Value, true);
            AppendBool(sb, "rfcommIdentityVerified", b.RfcommIdentityVerified, true);
            AppendInt(sb, "remainingManualAttempts", b.RemainingManualAttempts, true);
            AppendBool(sb, "protocolCompatible", b.ProtocolCompatible, true);
            AppendBool(sb, "isOverwritePending", b.IsOverwritePending, true);

            bool inPairingWindow = b.Phase == BindingPhase.PAIRING_QR || b.Phase == BindingPhase.PAIRING_MANUAL;
            if (inPairingWindow)
            {
                if (!string.IsNullOrEmpty(b.ActiveSessionId))
                {
                    AppendString(sb, "activeSessionId", b.ActiveSessionId, true);
                }
                if (!string.IsNullOrEmpty(b.ManualPairingCode))
                {
                    AppendString(sb, "manualPairingCode", b.ManualPairingCode, true);
                }
                if (!string.IsNullOrEmpty(b.QrPayload))
                {
                    AppendString(sb, "qrPayload", b.QrPayload, true);
                }
                if (b.LanCandidates != null && b.LanCandidates.Count > 0)
                {
                    sb.Append(",\"lanCandidates\":[");
                    for (int i = 0; i < b.LanCandidates.Count; i++)
                    {
                        if (i > 0) sb.Append(",");
                        sb.Append(Quote(b.LanCandidates[i]));
                    }
                    sb.Append("]");
                }
                if (b.ExpiresInSeconds.HasValue)
                {
                    AppendInt(sb, "expiresInSeconds", b.ExpiresInSeconds.Value, true);
                }
            }
            sb.Append("}");
        }

        private static void WriteLink(StringBuilder sb, LinkState l)
        {
            sb.Append("{");
            AppendString(sb, "mode", l.Mode.ToString(), false);
            if (l.Direct != null)
            {
                sb.Append(",\"direct\":{");
                AppendBool(sb, "supported", l.Direct.Supported, false);
                AppendString(sb, "phase", l.Direct.Phase.ToString(), true);
                AppendString(sb, "errorCode", l.Direct.ErrorCode.ToString(), true);
                sb.Append("}");
            }
            if (l.ActiveCapabilities != null && l.ActiveCapabilities.Count > 0)
            {
                sb.Append(",\"activeCapabilities\":[");
                for (int i = 0; i < l.ActiveCapabilities.Count; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append(Quote(l.ActiveCapabilities[i]));
                }
                sb.Append("]");
            }
            AppendBool(sb, "bluetoothStandbyReady", l.BluetoothStandbyReady, true);
            if (l.ManuallyDisconnected)
            {
                AppendBool(sb, "manuallyDisconnected", true, true);
            }
            bool omitPeerAddressForDirectReady = l.Direct != null && l.Direct.Phase == WifiDirectPhase.READY;
            if (!omitPeerAddressForDirectReady && !string.IsNullOrEmpty(l.PeerAddress))
            {
                AppendString(sb, "peerAddress", l.PeerAddress, true);
            }
            if (!string.IsNullOrEmpty(l.SenderEpoch))
            {
                AppendString(sb, "senderEpoch", l.SenderEpoch, true);
            }
            if (!string.IsNullOrEmpty(l.ReceiverEpoch))
            {
                AppendString(sb, "receiverEpoch", l.ReceiverEpoch, true);
            }
            if (l.RttMs.HasValue) AppendInt(sb, "rttMs", l.RttMs.Value, true);
            AppendInt(sb, "pendingAckCount", l.PendingAckCount, true);
            if (l.SentFrameCount.HasValue) AppendInt(sb, "sentFrameCount", l.SentFrameCount.Value, true);
            if (l.AckedCount.HasValue) AppendInt(sb, "ackedCount", l.AckedCount.Value, true);
            if (l.ResentCount.HasValue) AppendInt(sb, "resentCount", l.ResentCount.Value, true);
            if (l.ReceivedFrameCount.HasValue) AppendInt(sb, "receivedFrameCount", l.ReceivedFrameCount.Value, true);
            if (l.DisplayedNotificationCount.HasValue) AppendInt(sb, "displayedNotificationCount", l.DisplayedNotificationCount.Value, true);
            if (l.DeduplicatedCount.HasValue) AppendInt(sb, "deduplicatedCount", l.DeduplicatedCount.Value, true);
            sb.Append("}");
        }

        private static void WritePermissions(StringBuilder sb, PermissionState p)
        {
            sb.Append("{\"items\":[");
            if (p.Items != null)
            {
                for (int i = 0; i < p.Items.Count; i++)
                {
                    PermissionItemState item = p.Items[i];
                    if (i > 0) sb.Append(",");
                    sb.Append("{");
                    AppendString(sb, "key", item.Key.ToString(), false);
                    AppendBool(sb, "granted", item.Granted, true);
                    AppendString(sb, "severity", item.Severity.ToString(), true);
                    AppendBool(sb, "canOpenSystemEntry", item.CanOpenSystemEntry, true);
                    sb.Append("}");
                }
            }
            sb.Append("]");
            if (p.OtpVisibility.HasValue)
            {
                AppendString(sb, "otpVisibility", p.OtpVisibility.Value.ToString(), true);
            }
            sb.Append("}");
        }

        private static void WriteTransfers(StringBuilder sb, IList<TransferState> transfers)
        {
            sb.Append("[");
            if (transfers != null)
            {
                for (int i = 0; i < transfers.Count; i++)
                {
                    TransferState tx = transfers[i];
                    if (i > 0) sb.Append(",");
                    sb.Append("{");
                    AppendString(sb, "id", tx.Id, false);
                    AppendString(sb, "operationId", tx.OperationId, true);
                    AppendString(sb, "displayName", tx.DisplayName, true);
                    AppendBool(sb, "isClipboard", tx.IsClipboard, true);
                    AppendString(sb, "direction", tx.Direction.ToString(), true);
                    AppendLong(sb, "bytesTransferred", tx.BytesTransferred, true);
                    if (tx.BatchCount > 1)
                    {
                        sb.Append(",\"batch\":{");
                        AppendLong(sb, "count", tx.BatchCount, false);
                        AppendLong(sb, "completed", tx.BatchCompleted, true);
                        AppendLong(sb, "bytes", tx.BatchBytes, true);
                        if (tx.BatchTotal.HasValue) AppendLong(sb, "total", tx.BatchTotal.Value, true);
                        if (tx.BatchElapsedMs.HasValue) AppendLong(sb, "elapsedMs", tx.BatchElapsedMs.Value, true);
                        sb.Append("}");
                    }
                    sb.Append(",\"totalBytes\":");
                    if (tx.TotalBytes.HasValue)
                    {
                        sb.Append(tx.TotalBytes.Value);
                    }
                    else
                    {
                        sb.Append("null");
                    }
                    AppendString(sb, "phase", tx.Phase.ToString(), true);
                    AppendBool(sb, "canCancel", tx.CanCancel, true);
                    AppendString(sb, "reason", tx.Reason.ToString(), true);
                    sb.Append("}");
                }
            }
            sb.Append("]");
        }

        private static void WriteAudio(StringBuilder sb, AudioState a)
        {
            sb.Append("{");
            AppendBool(sb, "desiredEnabled", a.DesiredEnabled, false);
            AppendString(sb, "actual", a.Actual.ToString(), true);
            AppendBool(sb, "canSetVolume", a.CanSetVolume, true);
            AppendInt(sb, "volume", a.Volume, true);
            AppendBool(sb, "muted", a.Muted, true);
            AppendString(sb, "reason", a.Reason.ToString(), true);
            if (!string.IsNullOrEmpty(a.OutputDeviceName))
            {
                AppendString(sb, "outputDeviceName", a.OutputDeviceName, true);
            }
            sb.Append("}");
        }

        private static void WriteWindowsSection(StringBuilder sb, WindowsStateSection w)
        {
            sb.Append("{");
            AppendBool(sb, "doNotDisturb", w.DoNotDisturb, false);
            sb.Append(",\"historySummaries\":[");
            if (w.HistorySummaries != null)
            {
                int limit = Math.Min(w.HistorySummaries.Count, UiProtocolConstants.MaxHistoryItems);
                for (int i = 0; i < limit; i++)
                {
                    HistorySummaryItem h = w.HistorySummaries[i];
                    if (i > 0) sb.Append(",");
                    sb.Append("{");
                    AppendString(sb, "receivedAt", h.ReceivedAt, false);
                    AppendString(sb, "appName", h.AppName, true);
                    if (!string.IsNullOrEmpty(h.IconRef))
                    {
                        AppendString(sb, "iconRef", h.IconRef, true);
                    }
                    if (!string.IsNullOrEmpty(h.Sender))
                    {
                        AppendString(sb, "sender", h.Sender, true);
                    }
                    AppendString(sb, "redactedSummary", h.RedactedSummary, true);
                    sb.Append("}");
                }
            }
            sb.Append("]}");
        }

        private static void AppendString(StringBuilder sb, string key, string value, bool leadingComma)
        {
            if (leadingComma) sb.Append(",");
            sb.Append(Quote(key));
            sb.Append(":");
            sb.Append(Quote(value ?? string.Empty));
        }

        private static void AppendInt(StringBuilder sb, string key, int value, bool leadingComma)
        {
            if (leadingComma) sb.Append(",");
            sb.Append(Quote(key));
            sb.Append(":");
            sb.Append(value);
        }

        private static void AppendLong(StringBuilder sb, string key, long value, bool leadingComma)
        {
            if (leadingComma) sb.Append(",");
            sb.Append(Quote(key));
            sb.Append(":");
            sb.Append(value);
        }

        private static void AppendBool(StringBuilder sb, string key, bool value, bool leadingComma)
        {
            if (leadingComma) sb.Append(",");
            sb.Append(Quote(key));
            sb.Append(":");
            sb.Append(value ? "true" : "false");
        }

        private static string Quote(string text)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("\"");
            if (text != null)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    switch (c)
                    {
                        case '\\': sb.Append("\\\\"); break;
                        case '"': sb.Append("\\\""); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                            {
                                sb.AppendFormat("\\u{0:x4}", (int)c);
                            }
                            else
                            {
                                sb.Append(c);
                            }
                            break;
                    }
                }
            }
            sb.Append("\"");
            return sb.ToString();
        }
    }
}
