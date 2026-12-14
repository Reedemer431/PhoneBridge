using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml;

namespace PhoneBridge.Interop
{
    internal sealed class PairFrame
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _numbers = new Dictionary<string, long>(StringComparer.Ordinal);

        internal static PairFrame Read(Stream stream, bool bluetooth = false)
        {
            var frame = LanControlFrame.Read(stream, bluetooth);
            if (frame == null) throw new EndOfStreamException();
            if (frame[4] != 1) throw new InvalidDataException();
            if (frame.Length >= 8 && frame[5] == 0xef && frame[6] == 0xbb && frame[7] == 0xbf)
                throw new InvalidDataException();
            Utf8.GetCharCount(frame, 5, frame.Length - 5);
            var result = new PairFrame();
            using (var reader = JsonReaderWriterFactory.CreateJsonReader(frame, 5, frame.Length - 5, Utf8,
                new XmlDictionaryReaderQuotas { MaxDepth = 3, MaxStringContentLength = 32768, MaxArrayLength = 10 }, null))
            {
                reader.MoveToContent();
                if (reader.GetAttribute("type") != "object") throw new InvalidDataException();
                bool empty = reader.IsEmptyElement;
                reader.ReadStartElement();
                if (!empty)
                {
                    while (reader.MoveToContent() == XmlNodeType.Element)
                    {
                        var field = reader.NamespaceURI == "item" ? reader.GetAttribute("item") : reader.LocalName;
                        if (string.IsNullOrEmpty(field) || result._strings.ContainsKey(field) || result._numbers.ContainsKey(field))
                            throw new InvalidDataException();
                        var kind = reader.GetAttribute("type");
                        if (kind == "string") result._strings.Add(field, reader.ReadElementContentAsString());
                        else if (kind == "number")
                        {
                            var value = reader.ReadElementContentAsString();
                            long number;
                            if (!Int64.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number))
                                throw new InvalidDataException();
                            result._numbers.Add(field, number);
                        }
                        else throw new InvalidDataException();
                    }
                    reader.ReadEndElement();
                }
                if (reader.MoveToContent() != XmlNodeType.None) throw new InvalidDataException();
            }
            return result;
        }

        internal static void Send(Stream stream, string type, PairTransaction transaction, params object[] fields)
            => Send(stream, false, type, transaction, fields);

        internal static void Send(Stream stream, bool bluetooth, string type, PairTransaction transaction, params object[] fields)
        {
            var message = new Dictionary<string, object> { { "v", 1 }, { "type", type } };
            if (transaction != null)
            {
                message.Add("txId", transaction.TxId);
                message.Add("sessionId", transaction.SessionId);
                message.Add("bindingId", transaction.BindingId);
            }
            for (int i = 0; i < fields.Length; i += 2) message.Add((string)fields[i], fields[i + 1]);
            var json = JsonBytes(message);
            if (json.Length > (bluetooth ? 8192 : 32768)) throw new InvalidDataException();
            var frame = new byte[5 + json.Length];
            int size = json.Length + 1;
            frame[2] = (byte)(size >> 8);
            frame[3] = (byte)size;
            frame[4] = 1;
            Buffer.BlockCopy(json, 0, frame, 5, json.Length);
            stream.Write(frame, 0, frame.Length);
        }

        internal string String(string field)
        {
            string value;
            if (!_strings.TryGetValue(field, out value)) throw new InvalidDataException();
            return value;
        }

        internal long Number(string field)
        {
            long value;
            if (!_numbers.TryGetValue(field, out value)) throw new InvalidDataException();
            return value;
        }

        internal string Id(string field)
        {
            var value = String(field);
            Guid id;
            if (!Guid.TryParseExact(value, "D", out id) || value != id.ToString("D") ||
                value[14] != '4' || "89ab".IndexOf(value[19]) < 0)
                throw new InvalidDataException();
            return value;
        }

        internal byte[] Binary(string field, int limit)
        {
            var encoded = String(field);
            if (encoded.Length == 0 || encoded.Length > (limit * 4 + 2) / 3 ||
                encoded.IndexOf('=') >= 0) throw new InvalidDataException();
            var standard = encoded.Replace('-', '+').Replace('_', '/');
            try
            {
                var data = Convert.FromBase64String(standard.PadRight((standard.Length + 3) / 4 * 4, '='));
                if (data.Length > limit || Encode(data) != encoded) throw new InvalidDataException();
                return data;
            }
            catch (FormatException) { throw new InvalidDataException(); }
        }

        internal static byte[] JsonBytes(object value) => Utf8.GetBytes(new JavaScriptSerializer().Serialize(value));
        internal static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        internal static string Hex(byte[] value) => BitConverter.ToString(value).Replace("-", "").ToLowerInvariant();

        internal static byte[] FromHex(string value)
        {
            var data = new byte[value.Length / 2];
            for (int i = 0; i < data.Length; i++)
                data[i] = Byte.Parse(value.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return data;
        }

        internal static byte[] Fields(params byte[][] fields)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                foreach (var field in fields)
                {
                    writer.Write((ulong)field.Length);
                    writer.Write(field);
                }
                writer.Flush();
                return buffer.ToArray();
            }
        }

        internal static bool Equal(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        internal static byte[] RandomBytes(int length)
        {
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }
    }
}
