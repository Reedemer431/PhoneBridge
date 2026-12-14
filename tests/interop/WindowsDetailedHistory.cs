using System;
using System.Linq;
using System.Text;
using PhoneBridge.Interop;

internal static class WindowsDetailedHistory
{
    private static void Main()
    {
        var inbox = new NotificationInbox(null);
        var receipt = Encoding.UTF8.GetBytes("{\"messageId\":\"sample\",\"seq\":1,\"body\":{" +
            "\"appName\":\"Mail\",\"sender\":\"Alice\",\"preview\":\"Meeting room 002718\",\"suppressPopup\":true}}");
        inbox.Record(receipt);
        inbox.SetDetailedHistory(true);
        Require(inbox.Snapshot(true).HistorySummaries.Single().DisplaySummary == "Alice");
        inbox.Record(receipt);
        Require(inbox.Snapshot().HistorySummaries[0].DisplaySummary == "Alice");
        var item = inbox.Snapshot(true).HistorySummaries[0];
        Require(item.DisplaySummary == "Alice\nMeeting room ••••" && item.RedactedSummary == "Alice");
        for (int i = 0; i < 40; ++i) inbox.Record(receipt);
        Require(inbox.Snapshot().HistorySummaries.Count == 40);
        inbox.SetDetailedHistory(false);
        inbox.SetDetailedHistory(true);
        Require(inbox.Snapshot(true).HistorySummaries.All(row => row.DisplaySummary == "Alice"));
        inbox.Clear();
        Require(inbox.Snapshot().HistorySummaries.Count == 0);
        string testId = Guid.NewGuid().ToString("D");
        string messageId = Guid.NewGuid().ToString("D");
        string sample = "{\"messageId\":\"" + messageId + "\",\"seq\":9,\"bindingId\":\"b-test\",\"body\":{" +
            "\"appId\":\"org.phonebridge.m0\",\"testId\":\"" + testId + "\",\"appName\":\"PhoneBridge\",\"suppressPopup\":false}}";
        var normal = inbox.Record(Encoding.UTF8.GetBytes(sample), out var ack);
        Require(normal != null && (string)ack["popupResult"] == "CARD_REQUESTED" &&
            (string)ack["messageId"] == messageId && (string)ack["testId"] == testId);
        Require(inbox.Record(Encoding.UTF8.GetBytes(sample.Replace("false", "true")), out ack) == null &&
            (string)ack["popupResult"] == "PHONE_UNLOCKED");
        inbox.SetDoNotDisturb(true);
        Require(inbox.Record(Encoding.UTF8.GetBytes(sample), out ack) == null && (string)ack["popupResult"] == "DESKTOP_DND");
        inbox.Record(receipt, out ack);
        Require(ack == null);
        Console.WriteLine("Passed correlated popup request, phone suppression, desktop DND and ordinary receipt.");
        Console.WriteLine("Passed opt-in, masked preview, silent notification, history limit, disable and clear.");
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Detailed history regression");
    }
}
