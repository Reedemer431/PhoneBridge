using System;
using System.IO;
using System.Linq;
using System.Text;

namespace PhoneBridge.Interop
{
    // The UI dispatcher owns display names. Receive workers only read the immutable directory string.
    internal sealed class DesktopPreferences
    {
        private readonly string _nameFile, _locationFile;
        private string _binding, _system, _alias;
        private volatile string _location;

        internal DesktopPreferences(string folder)
        {
            _nameFile = Path.Combine(folder, "phone-name-v1.txt");
            _locationFile = Path.Combine(folder, "receive-directory-v1.txt");
            _location = Read(_locationFile).FirstOrDefault();
        }

        internal string DirectoryPath => _location ?? DesktopReceiveFile.DefaultDirectory();
        internal bool IsDefault => _location == null;

        internal void SetDirectory(string path)
        {
            string folder = path == null ? DesktopReceiveFile.DefaultDirectory() : Path.GetFullPath(path);
            if (path == null) Directory.CreateDirectory(folder);
            // Reserve room for the per-binding staging path and atomic checkpoint suffix.
            if (!Directory.Exists(folder) || folder.TrimEnd(Path.DirectorySeparatorChar).Length +
                "\\.phonebridge-incoming\\".Length + 64 + 1 + 65 + ".checkpoint.tmp".Length >= 260)
                throw new IOException("Receive directory unavailable.");
            using (var probe = new FileStream(Path.Combine(folder, ".pb-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                probe.WriteByte(0);
            if (path == null) File.Delete(_locationFile);
            else Save(_locationFile, folder);
            _location = path == null ? null : folder;
        }

        // Keep the destination alongside local settings so a restart can find the old journal.
        internal string Route(string binding, string batch, string item, bool pin)
        {
            if (!Guid.TryParse(binding, out var bindingId) || !Guid.TryParseExact(batch, "D", out var batchId) ||
                !Guid.TryParseExact(item, "D", out var itemId)) throw new InvalidDataException("Invalid transfer identifiers.");
            var slot = Path.Combine(Path.GetDirectoryName(_locationFile), "receive-routes", bindingId.ToString("N"));
            var file = Path.Combine(slot, batchId.ToString("N") + "-" + itemId.ToString("N"));
            try
            {
                var existing = File.ReadAllLines(file).FirstOrDefault();
                if (String.IsNullOrWhiteSpace(existing) || !Path.IsPathRooted(existing)) throw new InvalidDataException();
                if (pin) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                return existing;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            var folder = DirectoryPath;
            var original = DesktopReceiveFile.DefaultDirectory();
            if (folder != original && DesktopReceiveFile.HasCheckpoint(original, binding, batch, item)) folder = original;
            if (pin) Save(file, folder);
            return folder;
        }

        internal void Bind(string binding)
        {
            var saved = Read(_nameFile);
            _binding = binding;
            if (Guid.TryParse(binding, out var id))
            {
                try
                {
                    var slot = Path.Combine(Path.GetDirectoryName(_locationFile), "receive-routes", id.ToString("N"));
                    if (Directory.Exists(slot))
                        foreach (var file in Directory.EnumerateFiles(slot))
                            if (Path.GetFileName(file).Length == 65 && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-2))
                                File.Delete(file);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            _alias = _system = "";
            if (binding != null && saved.Length == 3 && saved[0] == binding)
            {
                _system = Clean(saved[1]);
                _alias = Clean(saved[2]);
            }
            else if (saved.Length != 0)
            {
                try { File.Delete(_nameFile); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
        }

        internal string Display(string binding) => binding == null ? "未绑定手机" :
            binding != _binding ? "我的手机" : _alias != "" ? _alias : _system != "" ? _system : "我的手机";

        internal void Observe(string binding, string name)
        {
            name = Clean(name);
            if (binding == null || binding != _binding || name == "" || name == _system) return;
            _system = name;
            try { Save(_nameFile, binding, name, _alias); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        internal bool Rename(string binding, string alias)
        {
            if (_binding == null || binding != _binding) return false;
            var clean = Clean(alias);
            if (alias != null && (clean.Length == 0 || clean.Count(c => !Char.IsLowSurrogate(c)) > 32)) return false;
            Save(_nameFile, binding, _system, clean);
            _alias = clean;
            return true;
        }

        private static string Clean(string value) => new string((value ?? "").Where(c =>
            !Char.IsControl(c) && !(c >= '\u2028' && c <= '\u202e') && !(c >= '\u2066' && c <= '\u2069')).ToArray()).Trim();

        private static string[] Read(string path)
        {
            try { return File.ReadAllLines(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return new string[0]; }
        }

        private static void Save(string path, params string[] lines)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
