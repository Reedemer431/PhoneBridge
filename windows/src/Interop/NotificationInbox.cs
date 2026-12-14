using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    // Owned by the desktop dispatcher along with the rest of the live snapshot.
    internal sealed class NotificationInbox
    {
        private const int MaxHistory = 40;
        private const long CardLifetimeSeconds = 60;
        private static readonly Regex Digits = new Regex(@"\p{Nd}+", RegexOptions.CultureInvariant);
        private static readonly Regex Otp = new Regex(@"\A[0-9]{4,8}\z", RegexOptions.CultureInvariant);
        private readonly IClipboardHost _clipboard;
        private readonly Queue<HistorySummaryItem> _history = new Queue<HistorySummaryItem>(MaxHistory);
        private readonly Dictionary<string, LiveOtp> _live = new Dictionary<string, LiveOtp>();

        internal bool DoNotDisturb { get; private set; }
        internal bool DetailedHistoryEnabled { get; private set; }

        internal void SetDetailedHistory(bool enabled)
        {
            DetailedHistoryEnabled = enabled;
            if (!enabled)
                foreach (var item in _history) item.DetailText = null;
        }

        internal NotificationInbox(IClipboardHost clipboard)
        {
            _clipboard = clipboard;
        }

        internal WindowsStateSection Snapshot(bool includeDetails = false)
        {
            var history = _history.ToArray();
            Array.Reverse(history);
            for (int i = 0; i < history.Length; i++)
            {
                var item = history[i];
                history[i] = new HistorySummaryItem
                {
                    ReceivedAt = item.ReceivedAt,
                    AppName = item.AppName,
                    RedactedSummary = item.RedactedSummary,
                    DetailText = includeDetails ? item.DetailText : null
                };
            }
            return new WindowsStateSection { DoNotDisturb = DoNotDisturb, HistorySummaries = history };
        }

        internal NotificationCardModel Record(byte[] firstNotification) => Record(firstNotification, out _);

        internal NotificationCardModel Record(byte[] firstNotification, out Dictionary<string, object> testAck)
        {
            Receipt message;
            using (var json = new MemoryStream(firstNotification, false))
            {
                message = (Receipt)new DataContractJsonSerializer(typeof(Receipt)).ReadObject(json);
            }

            var body = message.Body;
            testAck = null;
            if ((body.AppId == "org.phonebridge.app" || body.AppId == "org.phonebridge.m0") && Guid.TryParseExact(body.TestId, "D", out var testId) && testId != Guid.Empty)
                testAck = new Dictionary<string, object> {
                    ["v"] = 1, ["type"] = "ACK", ["bindingId"] = message.BindingId,
                    ["senderEpoch"] = message.SenderEpoch, ["receiverEpoch"] = message.ReceiverEpoch,
                    ["messageId"] = message.MessageId, ["seq"] = message.Seq, ["testId"] = body.TestId,
                    ["popupResult"] = DoNotDisturb ? "DESKTOP_DND" : body.SuppressPopup ? "PHONE_UNLOCKED" : "CARD_REQUESTED"
                };
            var now = DateTimeOffset.Now;
            if (_history.Count == MaxHistory) _history.Dequeue();
            _history.Enqueue(new HistorySummaryItem
            {
                ReceivedAt = now.ToString("o", CultureInfo.InvariantCulture),
                AppName = Redact(body.AppName, 64),
                RedactedSummary = Redact(body.Sender ?? body.Preview ?? "收到新通知", 32),
                DetailText = DetailedHistoryEnabled ? Detail(body) : null
            });
            if (DoNotDisturb || body.SuppressPopup) return null;

            var otp = body.Otp != null && Otp.IsMatch(body.Otp) ? body.Otp : String.Empty;
            PurgeExpired();
            if (otp.Length > 0)
            {
                _live[message.MessageId] = new LiveOtp(otp, Stopwatch.GetTimestamp());
            }
            return new NotificationCardModel
            {
                MessageId = message.MessageId,
                Seq = message.Seq <= Int64.MaxValue ? (long)message.Seq : 0,
                AppName = body.AppName,
                Sender = body.Sender ?? String.Empty,
                Preview = body.Preview ?? "收到新通知",
                OtpDisplayText = otp,
                ReceivedAt = now,
                LinkLabel = "局域网 TLS"
            };
        }

        internal UiCommandResult Copy(string messageId)
        {
            PurgeExpired();
            LiveOtp otp;
            if (messageId == null || !_live.TryGetValue(messageId, out otp))
                return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或已过期。");
            string error;
            return _clipboard.TryCopySensitiveOtp(otp.Digits, out error)
                ? UiCommandResult.Ok(messageId, "验证码已复制。")
                : UiCommandResult.Fail(UiErrorCode.CLIPBOARD_BUSY, error);
        }

        internal void Close(string messageId)
        {
            if (messageId != null) _live.Remove(messageId);
        }

        internal void SetDoNotDisturb(bool enabled)
        {
            DoNotDisturb = enabled;
            if (enabled) _live.Clear();
        }

        internal void Clear()
        {
            _history.Clear();
            _live.Clear();
        }

        internal void PurgeExpired()
        {
            long now = Stopwatch.GetTimestamp();
            var expired = new List<string>();
            foreach (var entry in _live)
                if (now - entry.Value.Created >= Stopwatch.Frequency * CardLifetimeSeconds)
                    expired.Add(entry.Key);
            foreach (var id in expired) _live.Remove(id);
        }

        private static string Detail(NotificationBody body)
        {
            var preview = Redact(body.Preview ?? "收到新通知", 2048);
            return String.IsNullOrWhiteSpace(body.Sender) ? preview : Redact(body.Sender, 512) + "\n" + preview;
        }

        private static string Redact(string value, int limit)
        {
            string scrubbed = Digits.Replace(value, "••••");
            if (scrubbed.Length <= limit) return scrubbed;
            if (Char.IsHighSurrogate(scrubbed[limit - 1])) limit--;
            return scrubbed.Substring(0, limit);
        }

        private sealed class LiveOtp
        {
            internal readonly string Digits;
            internal readonly long Created;

            internal LiveOtp(string digits, long created)
            {
                Digits = digits;
                Created = created;
            }
        }

        [DataContract]
        private sealed class Receipt
        {
            [DataMember(Name = "bindingId")] public string BindingId { get; set; }
            [DataMember(Name = "senderEpoch")] public string SenderEpoch { get; set; }
            [DataMember(Name = "receiverEpoch")] public string ReceiverEpoch { get; set; }
            [DataMember(Name = "messageId", IsRequired = true)] public string MessageId { get; set; }
            [DataMember(Name = "seq", IsRequired = true)] public ulong Seq { get; set; }
            [DataMember(Name = "body", IsRequired = true)] public NotificationBody Body { get; set; }
        }

        [DataContract]
        private sealed class NotificationBody
        {
            [DataMember(Name = "appId")] public string AppId { get; set; }
            [DataMember(Name = "testId")] public string TestId { get; set; }
            [DataMember(Name = "appName", IsRequired = true)] public string AppName { get; set; }
            [DataMember(Name = "sender")] public string Sender { get; set; }
            [DataMember(Name = "preview")] public string Preview { get; set; }
            [DataMember(Name = "otp")] public string Otp { get; set; }
            [DataMember(Name = "suppressPopup", IsRequired = true)] public bool SuppressPopup { get; set; }
        }
    }
}
