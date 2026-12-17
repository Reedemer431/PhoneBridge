using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PhoneBridge.Interop
{
    internal sealed class TransferMessage
    {
        private readonly Dictionary<string, object> _fields;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal const int BlockSize = 262144;
        internal const int BlockHeaderSize = 29;

        private TransferMessage(Dictionary<string, object> fields) { _fields = fields; }

        internal static TransferMessage Read(byte[] frame) =>
            new TransferMessage(new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                Utf8.GetString(frame, 5, frame.Length - 5)));

        internal string Text(string key) => _fields.TryGetValue(key, out var value) ? value as string : null;
        internal long? Size(string key)
        {
            if (!_fields.TryGetValue(key, out var value) || value == null) return null;
            if (value is int || value is long || value is decimal) return Convert.ToInt64(value);
            throw new InvalidDataException("Invalid transfer integer.");
        }
        internal bool Flag(string key) => _fields.TryGetValue(key, out var value) && value is bool flag && flag;
        internal string Error => _fields.TryGetValue("body", out var body) &&
            body is Dictionary<string, object> values && values.TryGetValue("code", out var code) ? code as string : null;

        internal static byte[] Frame(string type, string binding, string sender, string receiver, string batch, string item,
            params (string Key, object Value)[] fields)
        {
            var data = new Dictionary<string, object> {
                ["v"] = 1, ["type"] = type, ["bindingId"] = binding, ["senderEpoch"] = sender,
                ["receiverEpoch"] = receiver, ["batchId"] = batch
            };
            if (item != null) data["transferId"] = item;
            foreach (var field in fields) data.Add(field.Key, field.Value);
            return Encode(data);
        }

        internal static byte[] Encode(Dictionary<string, object> data, int limit = 32768)
        {
            var text = Utf8.GetBytes(new JavaScriptSerializer().Serialize(data));
            try
            {
                if (text.Length > limit) throw new InvalidDataException("Invalid transfer control length.");
                var result = new byte[text.Length + 5];
                Put(result, 0, 4, text.Length + 1);
                result[4] = 1;
                Buffer.BlockCopy(text, 0, result, 5, text.Length);
                return result;
            }
            finally { if (limit == 8192) Array.Clear(text, 0, text.Length); }
        }

        internal static void SendBlock(Stream output, byte[] header, byte[] guid, long offset, byte[] block, int count)
        {
            WriteBlockHeader(header, guid, offset, count);
            output.Write(header, 0, BlockHeaderSize);
            output.Write(block, 0, count);
        }

        internal static void WriteBlockHeader(byte[] frame, byte[] guid, long offset, int count)
        {
            Put(frame, 0, 4, BlockHeaderSize - sizeof(int) + count);
            frame[4] = count == 0 ? (byte)3 : (byte)2;
            Buffer.BlockCopy(guid, 0, frame, 5, guid.Length);
            Put(frame, 21, 8, offset);
        }

        internal static int ReadBlock(Stream input, byte[] header, byte[] guid, long offset, byte[] block, bool allowPause = false, bool allowEnd = false)
        {
            int first = input.ReadByte();
            if (first < 0) return 0;
            header[0] = (byte)first;
            ReadExactly(input, header, 1, header.Length - 1);
            long length = Number(header, 0, 4);
            bool pause = allowPause && header[4] == 3 && length == 25;
            bool end = allowEnd && header[4] == 4 && length == 25;
            if ((!pause && !end && (header[4] != 2 || length < 26 || length > 25 + block.Length)) ||
                Number(header, 21, 8) != offset)
                throw new InvalidDataException("Invalid transfer block.");
            for (int i = 0; i < guid.Length; i++)
                if (header[5 + i] != guid[i]) throw new InvalidDataException("Unexpected transfer identifier.");
            if (end) return -2;
            if (pause) return -1; // negotiated pause heartbeat, not EOF
            int count = (int)length - 25;
            ReadExactly(input, block, 0, count);
            return count;
        }

        internal static byte[] UuidBytes(string id) => PairFrame.FromHex(id.Replace("-", ""));
        internal static string Hash(Stream stream, long size)
        {
            using (var sha = SHA256.Create())
            {
                HashInto(stream, size, sha);
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return PairFrame.Hex(sha.Hash);
            }
        }

        internal static void HashInto(Stream stream, long size, HashAlgorithm hash)
        {
            var buffer = new byte[128 * 1024];
            while (size > 0)
            {
                int count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, size));
                if (count == 0) throw new EndOfStreamException();
                hash.TransformBlock(buffer, 0, count, null, 0);
                size -= count;
            }
        }

        private static void ReadExactly(Stream input, byte[] bytes, int offset, int count)
        {
            while (count > 0)
            {
                int read = input.Read(bytes, offset, count);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
                count -= read;
            }
        }

        private static long Number(byte[] bytes, int offset, int length)
        {
            long result = 0;
            for (int i = 0; i < length; i++) result = (result << 8) | bytes[offset + i];
            return result;
        }

        private static void Put(byte[] bytes, int offset, int length, long value)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                bytes[offset + i] = (byte)value;
                value >>= 8;
            }
        }
    }
}
