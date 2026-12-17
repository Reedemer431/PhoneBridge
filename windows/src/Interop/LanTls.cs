using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhoneBridge.Interop
{
    internal sealed class LanIdentity : IDisposable
    {
        private const string KeyName = "PhoneBridge LAN Identity v1";
        private const string P256Parameters = "BggqhkjOPQMBBw==";
        private static readonly byte[] P256SpkiPrefix = Convert.FromBase64String("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgA=");
        private readonly string _keyName;

        internal X509Certificate2 Certificate { get; private set; }
        internal byte[] Fingerprint { get { return PublicKeyFingerprint(Certificate); } }

        internal LanIdentity(X509Certificate2 certificate, string keyName = null)
        {
            Certificate = certificate;
            _keyName = keyName;
        }

        internal static LanIdentity Load(string keyName = KeyName)
        {
            var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            CngKey key;
            if (CngKey.Exists(keyName, provider))
            {
                key = CngKey.Open(keyName, provider);
            }
            else
            {
                try
                {
                    key = CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
                    {
                        Provider = provider,
                        ExportPolicy = CngExportPolicies.None,
                        KeyUsage = CngKeyUsages.Signing
                    });
                }
                catch (CryptographicException) when (CngKey.Exists(keyName, provider))
                {
                    key = CngKey.Open(keyName, provider);
                }
            }
            using (key)
            using (var signer = new ECDsaCng(key))
            {
                if (key.IsMachineKey || key.ExportPolicy != CngExportPolicies.None || signer.KeySize != 256)
                    throw new CryptographicException("Unexpected PhoneBridge identity key policy.");
                var request = new CertificateRequest("CN=PhoneBridge Windows", signer, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                var purposes = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, false));
                var now = DateTimeOffset.UtcNow;
                return new LanIdentity(request.CreateSelfSigned(now.AddDays(-1), now.AddYears(2)), keyName);
            }
        }

        internal SslStream Accept(TcpClient socket, byte[] expectedPeer)
        {
            if (expectedPeer == null || expectedPeer.Length != 32)
                throw new ArgumentException("Expected a SHA-256 peer pin.", nameof(expectedPeer));
            return AcceptPeer(Configure(socket), (byte[])expectedPeer.Clone());
        }

        internal SslStream Accept(Stream stream, byte[] expectedPeer)
        {
            if (expectedPeer == null || expectedPeer.Length != 32)
                throw new ArgumentException("Expected a SHA-256 peer pin.", nameof(expectedPeer));
            return AcceptPeer(stream, expectedPeer);
        }

        internal SslStream AcceptPairing(TcpClient socket) => AcceptPairing(Configure(socket));

        internal SslStream AcceptPairing(Stream stream)
        {
            // Distinct leaf certificates select distinct Schannel credential caches.
            using (var attempt = Load(_keyName))
                return attempt.AcceptPeer(stream, null);
        }

        internal static Stream Configure(TcpClient socket)
        {
            socket.NoDelay = true;
            socket.SendBufferSize = socket.ReceiveBufferSize = 4 * 1024 * 1024;
            socket.ReceiveTimeout = 5000;
            socket.SendTimeout = 5000;
            return socket.GetStream();
        }

        private SslStream AcceptPeer(Stream stream, byte[] expected)
        {
            var tls = new SslStream(stream, false,
                (sender, certificate, chain, errors) => VerifyPeer(certificate, expected), null,
                EncryptionPolicy.RequireEncryption);
            try
            {
                tls.AuthenticateAsServer(Certificate, true, SslProtocols.None, false);
                if (!tls.IsMutuallyAuthenticated || (int)tls.SslProtocol < (int)SslProtocols.Tls12 ||
                    !VerifyPeer(tls.RemoteCertificate, expected))
                    throw new AuthenticationException("Mutually authenticated TLS 1.2+ is required.");
                return tls;
            }
            catch
            {
                tls.Dispose();
                throw;
            }
        }

        private static bool VerifyPeer(X509Certificate certificate, byte[] expected)
        {
            if (certificate == null) return false;
            using (var parsed = new X509Certificate2(certificate))
            {
                var now = DateTime.UtcNow;
                if (parsed.NotBefore.ToUniversalTime() > now || parsed.NotAfter.ToUniversalTime() < now) return false;
                foreach (X509Extension extension in parsed.Extensions)
                {
                    var usage = extension as X509KeyUsageExtension;
                    if (usage != null && (usage.KeyUsages & X509KeyUsageFlags.DigitalSignature) == 0) return false;
                    var purposes = extension as X509EnhancedKeyUsageExtension;
                    if (purposes != null)
                    {
                        bool client = false;
                        foreach (Oid oid in purposes.EnhancedKeyUsages)
                            if (oid.Value == "1.3.6.1.5.5.7.3.2" || oid.Value == "2.5.29.37.0") client = true;
                        if (!client) return false;
                    }
                }
                var fingerprint = PublicKeyFingerprint(parsed);
                if (fingerprint == null) return false;
                if (expected == null) return true;
                var difference = 0;
                for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ fingerprint[i];
                return difference == 0;
            }
        }

        internal static byte[] PublicKeyFingerprint(X509Certificate2 certificate)
        {
            if (certificate.GetKeyAlgorithm() != "1.2.840.10045.2.1" ||
                Convert.ToBase64String(certificate.GetKeyAlgorithmParameters()) != P256Parameters)
                return null;
            var point = certificate.GetPublicKey();
            if (point.Length != 65 || point[0] != 4) return null;
            var spki = new byte[P256SpkiPrefix.Length + point.Length];
            Buffer.BlockCopy(P256SpkiPrefix, 0, spki, 0, P256SpkiPrefix.Length);
            Buffer.BlockCopy(point, 0, spki, P256SpkiPrefix.Length, point.Length);
            using (var sha = SHA256.Create()) return sha.ComputeHash(spki);
        }

        public void Dispose()
        {
            Certificate.Dispose();
        }
    }

    internal static class LanControlFrame
    {
        internal static byte[] Read(Stream stream, bool smallTransferPath = false)
        {
            int first = stream.ReadByte();
            if (first == -1) return null;
            var header = new byte[5];
            header[0] = (byte)first;
            ReadExactly(stream, header, 1);
            int length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            bool control = header[4] == 1 && length >= 2 && length <= (smallTransferPath ? 8193 : 32769);
            // The native session enforces 8217 on paths without RFCOMM_PIPELINE_V1.
            bool data = smallTransferPath && header[4] == 2 && length >= 26 && length <= 16409;
            if (!control && !data)
                throw new InvalidDataException("Invalid LAN control frame.");
            var frame = new byte[4 + length];
            Buffer.BlockCopy(header, 0, frame, 0, 5);
            try { ReadExactly(stream, frame, 5); }
            catch { if (smallTransferPath) Array.Clear(frame, 0, frame.Length); throw; }
            return frame;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int offset)
        {
            while (offset < buffer.Length)
            {
                var count = stream.Read(buffer, offset, buffer.Length - offset);
                if (count == 0) throw new EndOfStreamException("Incomplete LAN control frame.");
                offset += count;
            }
        }
    }
}
