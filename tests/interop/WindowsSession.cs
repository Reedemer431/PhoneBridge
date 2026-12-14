using System;
using System.Collections.Concurrent;
using System.Globalization;
using PhoneBridge.Interop;

internal static class WindowsSession
{
    private static int Main()
    {
        using (var events = new BlockingCollection<string>())
        {
            DesktopSession session;
            int opened = DesktopSession.Open("b-47", (kind, link, path, bytes) =>
                events.Add(String.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3}",
                    kind, link, path, Convert.ToBase64String(bytes))), out session);
            Console.WriteLine(opened);
            if (opened != 0)
            {
                return 1;
            }
            using (session)
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    var parts = line.Split(' ');
                    if (parts[0] == "event")
                    {
                        string value;
                        Console.WriteLine(events.TryTake(out value, 3000) ? value : "timeout");
                        continue;
                    }
                    if (parts[0] == "close")
                    {
                        Console.WriteLine("{0} {1}", session.Unregister(), session.Disconnect(1, 1));
                        return 0;
                    }
                    uint link = UInt32.Parse(parts[1], CultureInfo.InvariantCulture);
                    long path = Int64.Parse(parts[2], CultureInfo.InvariantCulture);
                    switch (parts[0])
                    {
                        case "auth": Console.WriteLine(session.Authenticated(link, path)); break;
                        case "receive": Console.WriteLine(session.Receive(link, path, Convert.FromBase64String(parts[3]))); break;
                        case "disconnect": Console.WriteLine(session.Disconnect(link, path)); break;
                        default: throw new ArgumentException("Unknown interop test command");
                    }
                }
            }
        }
        return 0;
    }
}
