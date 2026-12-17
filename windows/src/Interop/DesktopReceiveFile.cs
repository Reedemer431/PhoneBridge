using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PhoneBridge.Interop
{
    // The receive coordinator owns this object and calls it from its file worker.
    internal sealed class DesktopReceiveFile : IDisposable
    {
        private readonly string _directory;
        private readonly string _stagingPath;
        private readonly string _name;
        private readonly string _journal;
        private FileStream _stream;
        private string _published;
        private long _verifiedSize;
        private string _verifiedSha256;

        internal DesktopReceiveFile(string directory, Guid transferId, string safeDisplayName, string binding = null, string batch = null)
        {
            if (transferId == Guid.Empty || String.IsNullOrEmpty(safeDisplayName)
                || safeDisplayName == "." || safeDisplayName == ".." || safeDisplayName.EndsWith(".", StringComparison.Ordinal)
                || safeDisplayName.EndsWith(" ", StringComparison.Ordinal)
                || safeDisplayName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Invalid receive target.");
            _directory = Path.GetFullPath(directory);
            _name = safeDisplayName;
            string basePath = binding == null ? Path.Combine(_directory, ".phonebridge-incoming", transferId.ToString("N")) :
                StorePath(_directory, binding, batch, transferId.ToString("D"));
            Directory.CreateDirectory(Path.GetDirectoryName(basePath));
            _stagingPath = basePath + ".part";
            _journal = binding == null ? null : basePath;
            _stream = new FileStream(_stagingPath, binding == null ? FileMode.CreateNew : FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            if (_journal != null)
            {
                long offset = 0;
                try
                {
                    using (var reader = new BinaryReader(File.OpenRead(_journal + ".checkpoint")))
                    {
                        long length = reader.ReadInt64();
                        string digest = reader.ReadString();
                        long modified = reader.ReadInt64();
                        if (modified >= DateTime.UtcNow.AddDays(-1).Ticks && length > 0 && length <= _stream.Length &&
                            TransferMessage.Hash(_stream, length) == digest) offset = length;
                    }
                }
                catch (IOException) { }
                _stream.SetLength(offset);
                _stream.Position = offset;
            }
        }

        internal string PublishedIdentity { get; private set; }

        internal static string Identity(string path)
        {
            using (var file = File.OpenRead(path)) return FileIdentity(file.SafeFileHandle);
        }

        internal static bool IsPublished(string path, string expected, long size)
        {
            try
            {
                return expected != null && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                    new FileInfo(path).Length == size && Identity(path) == expected;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        internal long Length => _stream.Length;

        internal static string SafeName(string name)
        {
            var buffer = new StringBuilder();
            var invalid = Path.GetInvalidFileNameChars();
            foreach (char c in name ?? String.Empty)
            {
                if (buffer.Length >= 60) break;
                bool directional = (c >= '\u202a' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069');
                buffer.Append(Array.IndexOf(invalid, c) >= 0 || Char.IsControl(c) || directional ? '_' : c);
            }
            if (buffer.Length != 0 && Char.IsHighSurrogate(buffer[buffer.Length - 1])) buffer.Length--;
            string safe = buffer.ToString().Trim(' ', '.');
            if (safe.Length == 0) return "received-file";
            string stem = safe.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem == "CON" || stem == "NUL" || stem == "AUX" || stem == "PRN" || stem == "CONIN$" ||
                stem == "CONOUT$" || stem == "CLOCK$" || (stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                "0123456789¹²³".Contains(stem[3].ToString()))) return "_" + safe;
            return safe;
        }

        internal static string DefaultDirectory()
        {
            var downloads = new Guid("374de290-123f-4565-9164-39c4925e467b");
            var code = SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var path);
            try
            {
                Marshal.ThrowExceptionForHR(code);
                return Path.Combine(Marshal.PtrToStringUni(path), "PhoneBridge");
            }
            finally { Marshal.FreeCoTaskMem(path); }
        }

        internal static void CheckSpace(string directory, long remaining)
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (root.Length != 3 || root[1] != ':') return;
            var disk = new DriveInfo(root);
            if (disk.IsReady && remaining > disk.AvailableFreeSpace)
                throw new IOException("Insufficient receive space.", unchecked((int)0x80070070));
        }

        internal void Write(long offset, byte[] buffer, int start, int count)
        {
            if (_stream == null || offset != _stream.Position) throw new InvalidDataException("Invalid receive offset.");
            _stream.Write(buffer, start, count);
        }

        internal void Restart()
        {
            _stream.SetLength(0);
            _stream.Position = 0;
            if (_journal != null) File.Delete(_journal + ".checkpoint");
        }

        internal string Prefix()
        {
            var offset = _stream.Length;
            _stream.Flush(true);
            _stream.Position = 0;
            string hash;
            try { hash = TransferMessage.Hash(_stream, offset); }
            finally { _stream.Position = offset; }
            if (_journal != null) WriteRecord(_journal + ".checkpoint", writer => {
                writer.Write(offset); writer.Write(hash); writer.Write(DateTime.UtcNow.Ticks);
            });
            return hash;
        }

        internal string Publish(long size, string expectedSha256, Action<bool> boundary = null)
        {
            string identity = null;
            if (_stream != null)
            {
                if (_stream.Length != size) throw new InvalidDataException("Invalid receive size.");
                _stream.Flush(true);
                _stream.Position = 0;
                using (var sha = SHA256.Create())
                {
                    var actual = BitConverter.ToString(sha.ComputeHash(_stream)).Replace("-", "");
                    if (!String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid receive SHA-256.");
                }
                _stream.Dispose();
                _stream = null;
                _verifiedSize = size;
                _verifiedSha256 = expectedSha256;
            }
            if (_verifiedSha256 == null || size != _verifiedSize
                || !String.Equals(expectedSha256, _verifiedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Receive verification changed after closing the staged file.");
            if (_published != null) return _published;
            if (_journal != null)
                using (var source = File.OpenRead(_stagingPath)) identity = FileIdentity(source.SafeFileHandle);

            string stem = Path.GetFileNameWithoutExtension(_name);
            string extension = Path.GetExtension(_name);
            for (var index = 0; index < 10000; index++)
            {
                string name = index == 0 ? _name : stem + " (" + index + ")" + extension;
                string destination = Path.Combine(_directory, name);
                if (File.Exists(destination) || Directory.Exists(destination)) continue;
                try
                {
                    if (_journal != null) WriteRecord(_journal + ".receipt", writer => {
                        writer.Write(name); writer.Write(size); writer.Write(expectedSha256);
                        writer.Write(identity); writer.Write(DateTime.UtcNow.Ticks);
                    });
                    boundary?.Invoke(false);
                    File.Move(_stagingPath, destination);
                    PublishedIdentity = identity;
                    _published = destination;
                    boundary?.Invoke(true);
                    return _published;
                }
                catch (IOException error) when (IsAlreadyPresent(error)) { }
            }
            throw new IOException("No available receive filename.");
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _stream = null;
            if (_published == null) File.Delete(_stagingPath);
            if (_journal != null) File.Delete(_journal + ".checkpoint");
        }

        internal void Suspend()
        {
            try { if (_stream != null) Prefix(); }
            finally { _stream?.Dispose(); _stream = null; }
        }

        internal static void SweepExpired(string directory, string binding)
        {
            var slot = BindingDirectory(directory, binding);
            if (!Directory.Exists(slot)) return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            var journals = Directory.EnumerateFiles(slot).Where(file =>
            {
                var name = Path.GetFileName(file);
                if (name.Length < 66 || name[32] != '-' ||
                    !Guid.TryParseExact(name.Substring(0, 32), "N", out _) ||
                    !Guid.TryParseExact(name.Substring(33, 32), "N", out _)) return false;
                var suffix = name.Substring(65);
                return suffix == ".part" || suffix == ".checkpoint" || suffix == ".receipt" ||
                    suffix == ".checkpoint.tmp" || suffix == ".receipt.tmp";
            }).GroupBy(file => Path.GetFileName(file).Substring(0, 65)).ToList();
            foreach (var journal in journals)
                if (journal.All(file => File.GetLastWriteTimeUtc(file) < cutoff))
                    foreach (var file in journal) File.Delete(file);
        }

        internal static bool HasCheckpoint(string directory, string binding, string batch, string item) =>
            File.Exists(StorePath(directory, binding, batch, item) + ".part");

        internal static void DiscardPending(string directory, string binding, string batch, string item)
        {
            var path = StorePath(directory, binding, batch, item);
            if (!Directory.Exists(Path.GetDirectoryName(path))) return;
            File.Delete(path + ".part");
            File.Delete(path + ".checkpoint");
            File.Delete(path + ".receipt");
            File.Delete(path + ".checkpoint.tmp");
            File.Delete(path + ".receipt.tmp");
        }

        internal static bool TryReceipt(string directory, string binding, string batch, string item,
            out (string Path, long Size, string Digest) receipt, bool verifyContents = true)
        {
            receipt = default;
            if (!Guid.TryParseExact(batch, "D", out _) || !Guid.TryParseExact(item, "D", out _)) return false;
            try
            {
                string journal = StorePath(directory, binding, batch, item);
                using (var reader = new BinaryReader(File.OpenRead(journal + ".receipt")))
                {
                    string name = reader.ReadString();
                    long size = reader.ReadInt64();
                    string hash = reader.ReadString();
                    string id = reader.ReadString();
                    long created = reader.ReadInt64();
                    if (Path.GetFileName(name) != name || created < DateTime.UtcNow.AddDays(-1).Ticks) return false;
                    string path = Path.Combine(directory, name);
                    if (!File.Exists(path) && File.Exists(journal + ".part"))
                    {
                        // An interrupted publish retains the same staged file identity and reserved name.
                        using (var staged = File.OpenRead(journal + ".part"))
                        {
                            if (staged.Length != size || FileIdentity(staged.SafeFileHandle) != id ||
                                TransferMessage.Hash(staged, size) != hash) return false;
                        }
                        File.Move(journal + ".part", path);
                    }
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                    using (var file = File.OpenRead(path))
                        if (file.Length != size || FileIdentity(file.SafeFileHandle) != id ||
                            (verifyContents && !String.Equals(TransferMessage.Hash(file, size), hash, StringComparison.OrdinalIgnoreCase))) return false;
                    File.Delete(journal + ".checkpoint");
                    File.Delete(journal + ".checkpoint.tmp");
                    File.Delete(journal + ".receipt.tmp");
                    receipt = (path, size, hash);
                    return true;
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            { return false; }
        }

        private static string StorePath(string directory, string binding, string batch, string item)
        {
            if (!Guid.TryParseExact(batch, "D", out var batchId) || !Guid.TryParseExact(item, "D", out var itemId))
                throw new InvalidDataException("Invalid transfer identifiers.");
            return Path.Combine(BindingDirectory(directory, binding), batchId.ToString("N") + "-" + itemId.ToString("N"));
        }

        private static string BindingDirectory(string directory, string binding)
        {
            using (var hash = SHA256.Create())
            {
                string slot = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(binding))).Replace("-", "");
                return Path.Combine(directory, ".phonebridge-incoming", slot);
            }
        }

        private static void WriteRecord(string path, Action<BinaryWriter> record)
        {
            string temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream))
            {
                record(writer);
                writer.Flush();
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        private static string FileIdentity(SafeFileHandle file)
        {
            if (!GetFileInformationByHandle(file, out var identity))
                throw new IOException("Unable to read receive file identity.", Marshal.GetLastWin32Error());
            return identity.Volume.ToString("x8") + identity.IndexHigh.ToString("x8") + identity.IndexLow.ToString("x8");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

        private static bool IsAlreadyPresent(IOException error)
        {
            var code = error.HResult & 0xffff;
            return code == 80 || code == 183;
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
    }
}
