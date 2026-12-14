using System;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Win32;
#if PHONEBRIDGE_INTEROP
using System.Runtime.InteropServices;
using Windows.ApplicationModel;
#endif

namespace PhoneBridge.Desktop.Services
{
    internal static class DesktopStartup
    {
        private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovalPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string Entry = "PhoneBridge";

        // A null request only inspects the effective setting.
        internal static async Task<bool> Configure(bool? requested)
        {
#if PHONEBRIDGE_INTEROP
            int length = 0;
            if (GetCurrentPackageFullName(ref length, IntPtr.Zero) == 122) // ERROR_INSUFFICIENT_BUFFER
            {
                var task = await StartupTask.GetAsync("PhoneBridgeOnLogon");
                var state = task.State;
                if (requested == true && state == StartupTaskState.Disabled)
                    state = await task.RequestEnableAsync();
                if (requested == false && state == StartupTaskState.Enabled)
                {
                    task.Disable();
                    state = (await StartupTask.GetAsync("PhoneBridgeOnLogon")).State;
                }
                if (requested.HasValue && (state == StartupTaskState.DisabledByPolicy ||
                    state == StartupTaskState.EnabledByPolicy))
                    throw new InvalidOperationException("系统策略已管理此启动项。");
                if (requested == true && state != StartupTaskState.Enabled)
                    throw new InvalidOperationException("请在 Windows 设置的「应用 → 启动」中允许 PhoneBridge 启动。");
                return state == StartupTaskState.Enabled || state == StartupTaskState.EnabledByPolicy;
            }
#endif
            string command = "\"" + Assembly.GetEntryAssembly().Location + "\" --tray";
            using (var run = requested.HasValue ? Registry.CurrentUser.CreateSubKey(RunPath) : Registry.CurrentUser.OpenSubKey(RunPath))
            {
                if (requested == true) run.SetValue(Entry, command, RegistryValueKind.String);
                if (requested == false) run.DeleteValue(Entry, false);
                if (!String.Equals(run?.GetValue(Entry) as string, command, StringComparison.OrdinalIgnoreCase)) return false;
            }
            using (var approval = Registry.CurrentUser.OpenSubKey(ApprovalPath))
            {
                var flags = approval?.GetValue(Entry) as byte[];
                if (flags != null && flags.Length > 0 && (flags[0] & 1) != 0)
                {
                    if (requested == true)
                        throw new InvalidOperationException("请在 Windows 设置的「应用 → 启动」中允许 PhoneBridge 启动。");
                    return false;
                }
            }
            return await Task.FromResult(true);
        }

#if PHONEBRIDGE_INTEROP
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetCurrentPackageFullName(ref int length, IntPtr packageFullName);
#endif
    }
}
