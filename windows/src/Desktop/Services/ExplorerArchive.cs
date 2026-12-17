using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Desktop.Services
{
    internal interface IExplorerArchiveGateway
    {
        IDisposable PrepareSend(bool confirmed);
        // On acceptance the transfer owns the archive until completion, including pauses.
        UiCommandResult SendArchive(ExplorerArchive archive);
    }

    internal sealed class ExplorerArchive : IDisposable
    {
        internal string FilePath { get; }
        private readonly string _directory;

        private ExplorerArchive(string name)
        {
            _directory = Path.Combine(Path.GetTempPath(), "PhoneBridge-" + Guid.NewGuid().ToString("N"));
            FilePath = Path.Combine(_directory, name + ".zip");
        }

        // Null means a single regular file: send its original bytes, name and metadata.
        internal static ExplorerArchive Prepare(string[] paths, CancellationToken token, Action packing = null)
        {
            token.ThrowIfCancellationRequested();
            if (paths.Length == 1 && (File.GetAttributes(paths[0]) & FileAttributes.Directory) == 0)
                return null;

            packing?.Invoke();
            string name = paths.Length == 1 ? new DirectoryInfo(paths[0]).Name :
                "PhoneBridge-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            if (name.Length > 52) name = name.Substring(0, Char.IsHighSurrogate(name[51]) ? 51 : 52);
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Length == 0)
                throw new InvalidDataException("请选择具体文件夹，不能打包整个磁盘。");
            var archive = new ExplorerArchive(name);
            try {
                Directory.CreateDirectory(archive._directory);
                using (var output = new FileStream(archive.FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, false, Encoding.UTF8)) {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var buffer = new byte[81920];
                    foreach (string path in paths) {
                        token.ThrowIfCancellationRequested();
                        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
                        if (full.Length <= Path.GetPathRoot(path).TrimEnd('\\', '/').Length)
                            throw new InvalidDataException("请选择具体文件夹，不能打包整个磁盘。");
                        string leaf = Path.GetFileName(full);
                        string entry = leaf;
                        for (int index = 2; !names.Add(entry); index++)
                            entry = Path.GetFileNameWithoutExtension(leaf) + " (" + index + ")" + Path.GetExtension(leaf);
                        archive.Add(zip, full, entry, buffer, token);
                    }
                }
                return archive;
            } catch {
                archive.Dispose();
                throw;
            }
        }

        private void Add(ZipArchive zip, string path, string entry, byte[] buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (String.Equals(path, _directory, StringComparison.OrdinalIgnoreCase)) return;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("选中内容含链接或重解析点，请改选实际文件夹或本地文件。");
            if ((attributes & FileAttributes.Directory) != 0) {
                zip.CreateEntry(entry + "/");
                foreach (string child in Directory.EnumerateFileSystemEntries(path))
                    Add(zip, child, entry + "/" + Path.GetFileName(child), buffer, token);
                return;
            }
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                var file = zip.CreateEntry(entry, CompressionLevel.Fastest);
                var modified = File.GetLastWriteTime(path);
                if (modified.Year >= 1980 && modified.Year <= 2107) file.LastWriteTime = modified;
                using (var destination = file.Open()) {
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0) {
                        token.ThrowIfCancellationRequested();
                        destination.Write(buffer, 0, read);
                    }
                }
            }
        }

        public void Dispose()
        {
            try {
                File.Delete(FilePath);
                Directory.Delete(_directory, false);
            } catch (IOException) { }
              catch (UnauthorizedAccessException) { }
        }
    }
}
