using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PhoneBridge.Desktop.Services
{
    internal static class UpdateChecker
    {
        internal const string Releases = "https://github.com/Reedemer431/PhoneBridge/releases";
        internal const string Api = "https://api.github.com/repos/Reedemer431/PhoneBridge/releases/latest";
        private const string Number = @"[0-9]+(?:\.[0-9]+){1,3}";
        private static readonly Regex AssetName = new Regex(@"^PhoneBridge-(" + Number + @")-win-x64\.zip\z");
        internal static readonly string Current = FileVersionInfo.GetVersionInfo(typeof(UpdateChecker).Assembly.Location).FileVersion;

        [DataContract]
        private sealed class Document
        {
            [DataMember] public bool draft { get; set; }
            [DataMember] public bool prerelease { get; set; }
            [DataMember] public string tag_name { get; set; }
            [DataMember] public string published_at { get; set; }
            [DataMember] public string body { get; set; }
            [DataMember] public string html_url { get; set; }
            [DataMember] public Asset[] assets { get; set; }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember] public string name { get; set; }
            [DataMember] public string browser_download_url { get; set; }
            [DataMember] public long? size { get; set; }
        }

        internal sealed class Release
        {
            internal string Version, Page, Download, Date, Notes;
            internal long? Bytes;
        }

        internal sealed class Response
        {
            internal readonly int Code;
            internal readonly string Value;
            internal Response(int code, string value) { Code = code; Value = value; }
        }

        private static Version Normalize(string value)
        {
            if (!Regex.IsMatch(value, "^" + Number + @"\z")) throw new InvalidDataException();
            var v = Version.Parse(value);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        internal static int Compare(string a, string b) => Normalize(a).CompareTo(Normalize(b));

        internal static bool Allowed(string url, bool download)
        {
            Uri uri;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
                !Regex.IsMatch(url, @"^https://[a-z.]+/[A-Za-z0-9._/-]*(?:\?[A-Za-z0-9._~%&=+/-]+)?\z") ||
                Regex.IsMatch(url, @"/\.{1,2}(?:/|\?|\z)")) return false;
            if (!download) return url == Releases ||
                (url.StartsWith(Releases + "/tag/", StringComparison.Ordinal) &&
                 uri.Query.Length == 0 && url.Length > Releases.Length + 5);
            return (uri.Host == "objects.githubusercontent.com" && uri.AbsolutePath.Length > 1) ||
                (url.StartsWith(Releases + "/download/", StringComparison.Ordinal) &&
                 uri.AbsolutePath.Length > "/Reedemer431/PhoneBridge/releases/download/".Length);
        }

        internal static async Task<Release> Check(CancellationToken token)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var client = new HttpClient(new HttpClientHandler {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = true, Proxy = WebRequest.DefaultWebProxy
            }))
            {
                client.Timeout = TimeSpan.FromSeconds(8);
                client.MaxResponseContentBufferSize = 1048576;
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                client.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBridge-UpdateChecker/1.0");
                return await Query(async url =>
                {
                    using (var reply = await client.GetAsync(url, token).ConfigureAwait(false))
                    {
                        var value = url == Api && reply.StatusCode == HttpStatusCode.OK
                            ? await reply.Content.ReadAsStringAsync().ConfigureAwait(false)
                            : reply.Headers.Location?.OriginalString;
                        return new Response((int)reply.StatusCode, value);
                    }
                }).ConfigureAwait(false);
            }
        }

        internal static async Task<Release> Query(Func<string, Task<Response>> get)
        {
            var reply = await get(Api).ConfigureAwait(false);
            if (reply.Code == 403 || reply.Code == 429)
            {
                var redirect = await get(Releases + "/latest").ConfigureAwait(false);
                if (Array.IndexOf(new[] { 301, 302, 303, 307, 308 }, redirect.Code) < 0 ||
                    !Allowed(redirect.Value, false) || redirect.Value == Releases) throw new InvalidDataException();
                var tag = redirect.Value.Substring(Releases.Length + 5);
                return new Release { Version = ParseTag(tag), Page = redirect.Value };
            }
            if (reply.Code != 200) throw new InvalidDataException();
            Document doc;
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(reply.Value)))
                doc = (Document)new DataContractJsonSerializer(typeof(Document)).ReadObject(stream);
            if (doc == null || doc.draft || doc.prerelease) throw new InvalidDataException();
            var result = new Release {
                Page = Allowed(doc.html_url, false) ? doc.html_url : Releases,
                Date = doc.published_at?.Split('T')[0], Notes = doc.body
            };
            foreach (var asset in doc.assets ?? new Asset[0])
            {
                var match = AssetName.Match(asset?.name ?? "");
                if (!match.Success) continue;
                result.Version = match.Groups[1].Value;
                Normalize(result.Version);
                if (asset.size >= 0) result.Bytes = asset.size;
                if (Allowed(asset.browser_download_url, true)) result.Download = asset.browser_download_url;
                return result;
            }
            result.Version = ParseTag(doc.tag_name);
            return result;
        }

        private static string ParseTag(string tag)
        {
            var match = Regex.Match(tag ?? "", "^[vV]?(" + Number + @")\z");
            if (!match.Success) throw new InvalidDataException();
            Normalize(match.Groups[1].Value);
            return match.Groups[1].Value;
        }
    }
}
