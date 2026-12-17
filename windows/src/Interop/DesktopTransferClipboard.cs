using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Interop
{
    internal static class DesktopTransferClipboard
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const int PixelLimit = 16 * 1024 * 1024;

        internal static UiCommandResult Read(DesktopTransfer sender, Func<IDisposable> warm = null)
        {
            try
            {
                var clipboard = WithClipboard(ReadPayload);
                if (clipboard.Error != UiErrorCode.NONE) return DesktopTransfer.Failure(clipboard.Error);
                if (clipboard.Image != null)
                {
                    var image = clipboard.Image;
                    if (!Valid(image)) return DesktopTransfer.Failure(UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT);
                    using (var preparation = warm?.Invoke())
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using (var output = new MemoryStream())
                        {
                            encoder.Save(output);
                            return sender.Clipboard("image/png", output.ToArray());
                        }
                    }
                }
                return sender.Clipboard("text/plain;charset=utf-8", Utf8.GetBytes(clipboard.Text));
            }
            catch (ExternalException) { return DesktopTransfer.Failure(UiErrorCode.CLIPBOARD_BUSY); }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is IOException)
            { return DesktopTransfer.Failure(UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT); }
        }

        private static (UiErrorCode Error, BitmapSource Image, string Text) ReadPayload()
        {
            var snapshot = Clipboard.GetDataObject();
            if (snapshot == null) return (UiErrorCode.CLIPBOARD_EMPTY, null, null);
            if (snapshot.GetDataPresent(DataFormats.FileDrop, false) || snapshot.GetDataPresent("FileNameW", false) ||
                snapshot.GetDataPresent("FileName", false)) return (UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, null, null);
            if (snapshot.GetData(DataFormats.Bitmap) is BitmapSource image) return (UiErrorCode.NONE, image, null);
            if (snapshot.GetData(DataFormats.UnicodeText) is string text) return (UiErrorCode.NONE, null, text);
            return (snapshot.GetFormats().Length == 0 ? UiErrorCode.CLIPBOARD_EMPTY : UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, null, null);
        }

        internal static UiErrorCode Write(string mime, byte[] bytes)
        {
            try
            {
                IDataObject data;
                if (mime == "text/plain;charset=utf-8")
                    return WriteText(Utf8.GetString(bytes));
                else if (mime == "image/png")
                {
                    if (!PngDimensions(bytes)) return UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT;
                    using (var stream = new MemoryStream(bytes, false))
                    {
                        var image = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                        if (!Valid(image)) return UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT;
                        var frozen = new CachedBitmap(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        frozen.Freeze();
                        data = new DataObject(DataFormats.Bitmap, frozen);
                    }
                }
                else return UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT;
                return WithClipboard(() =>
                {
                    Clipboard.SetDataObject(data, true);
                    return UiErrorCode.NONE;
                });
            }
            catch (ExternalException) { return UiErrorCode.CLIPBOARD_BUSY; }
            catch (Exception error) when (error is ArgumentException ||
                error is NotSupportedException || error is IOException || error is FileFormatException)
            { return UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT; }
        }

        private static UiErrorCode WriteText(string text)
        {
            if (text.Length == 0 || text.IndexOf('\0') >= 0) return UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT;
            var window = Application.Current?.MainWindow;
            if (window == null) return UiErrorCode.CLIPBOARD_BUSY;
            var handle = new WindowInteropHelper(window).EnsureHandle();
            int result;
            for (int attempt = 0; ; attempt++)
            {
                result = WriteNativeText(handle, text, (UIntPtr)(uint)text.Length);
                if (result != -3 || attempt == 15) break;
                Thread.Sleep(25);
            }
            return result == 0 ? UiErrorCode.NONE : result == -3 ? UiErrorCode.CLIPBOARD_BUSY : UiErrorCode.PLATFORM_ERROR;
        }

        private static T WithClipboard<T>(Func<T> operation)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return operation(); }
                catch (ExternalException) when (attempt < 9) { Thread.Sleep(25); }
            }
        }

        private static bool Valid(BitmapSource image) =>
            image.PixelWidth > 0 && image.PixelHeight > 0 && (long)image.PixelWidth * image.PixelHeight <= PixelLimit;

        private static bool PngDimensions(byte[] bytes)
        {
            if (bytes.Length < 33 || bytes[0] != 137 || bytes[1] != 80 || bytes[2] != 78 || bytes[3] != 71 ||
                bytes[12] != 73 || bytes[13] != 72 || bytes[14] != 68 || bytes[15] != 82) return false;
            uint width = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
            uint height = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
            return width > 0 && height > 0 && width <= PixelLimit && height <= PixelLimit / width;
        }

        [DllImport("phonebridge_windows.dll", EntryPoint = "pb_clipboard_write_text_v1", ExactSpelling = true,
            CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        private static extern int WriteNativeText(IntPtr hwnd, string text, UIntPtr length);
    }
}
