using System;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC.Multiplier;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using System.Text;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace PhoneBridge.Interop
{
    // RFC 9382 framing over Bouncy Castle's P-256, scrypt and HKDF primitives.
    internal static class ManualPairing
    {
        private static readonly Org.BouncyCastle.Asn1.X9.X9ECParameters Group = CustomNamedCurves.GetByName("secp256r1");
        private static readonly ECPoint M = Group.Curve.DecodePoint(PairFrame.FromHex(
            "02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f"));
        private static readonly ECPoint N = Group.Curve.DecodePoint(PairFrame.FromHex(
            "03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49"));

        internal static ManualProof Respond(string code, string session, string tx, byte[] nonce, byte[] androidPin, byte[] pcPin,
            byte[] clientPoint, byte[] fixedScalar = null)
        {
            var password = Encoding.ASCII.GetBytes(code);
            var sessionBytes = DesktopPairing.IdBytes(session);
            var derived = SCrypt.Generate(password,
                PairFrame.Fields(Encoding.ASCII.GetBytes("PhoneBridge/SPAKE2/w/1"), sessionBytes), 16384, 8, 1, 32);
            var w = new BigInteger(1, derived).Mod(Group.N);
            Array.Clear(password, 0, password.Length);
            Array.Clear(derived, 0, derived.Length);
            if (w.SignValue == 0) throw new PairRejected("PAIR_REJECTED", session);
            var y = fixedScalar == null ? BigIntegers.CreateRandomInRange(BigInteger.One, Group.N.Subtract(BigInteger.One),
                new SecureRandom()) : new BigInteger(1, fixedScalar);
            ECPoint received;
            try
            {
                if (clientPoint.Length != 65 || clientPoint[0] != 4) throw new ArgumentException();
                received = Group.Curve.DecodePoint(clientPoint);
                if (received.IsInfinity) throw new ArgumentException();
            }
            catch (ArgumentException) { throw new PairRejected("PAIR_REJECTED", session); }

            var multiplier = new FixedPointCombMultiplier();
            var publicShare = multiplier.Multiply(Group.G, y).Add(multiplier.Multiply(N, w));
            var unmasked = received.Subtract(multiplier.Multiply(M, w));
            if (publicShare.IsInfinity || unmasked.IsInfinity) throw new PairRejected("PAIR_REJECTED", session);
            var shared = multiplier.Multiply(unmasked, y).GetEncoded(false);
            var serverPoint = publicShare.GetEncoded(false);
            var a = PairFrame.Fields(Encoding.ASCII.GetBytes("Android"), androidPin);
            var b = PairFrame.Fields(Encoding.ASCII.GetBytes("Windows"), pcPin);
            var aad = PairFrame.Fields(Encoding.ASCII.GetBytes("PhoneBridge/SPAKE2/1"), sessionBytes,
                DesktopPairing.IdBytes(tx), nonce, a, b);
            var scalar = BigIntegers.AsUnsignedByteArray(32, w);
            var transcript = PairFrame.Fields(a, b, clientPoint, serverPoint, shared, scalar);
            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(transcript);
            var ka = new byte[16];
            Buffer.BlockCopy(hash, 16, ka, 0, 16);
            var info = Encoding.ASCII.GetBytes("ConfirmationKeys");
            Array.Resize(ref info, info.Length + aad.Length);
            Buffer.BlockCopy(aad, 0, info, info.Length - aad.Length, aad.Length);
            var hkdf = new HkdfBytesGenerator(new Sha256Digest());
            hkdf.Init(new HkdfParameters(ka, null, info));
            var keys = new byte[32];
            hkdf.GenerateBytes(keys, 0, keys.Length);
            var key = new byte[16];
            try
            {
                Buffer.BlockCopy(keys, 0, key, 0, 16);
                byte[] confirmA;
                using (var hmac = new HMACSHA256(key)) confirmA = hmac.ComputeHash(transcript);
                Buffer.BlockCopy(keys, 16, key, 0, 16);
                byte[] confirmB;
                using (var hmac = new HMACSHA256(key)) confirmB = hmac.ComputeHash(transcript);
                return new ManualProof(serverPoint, confirmA, confirmB);
            }
            finally
            {
                foreach (var secret in new[] { scalar, shared, transcript, hash, ka, key, keys })
                    Array.Clear(secret, 0, secret.Length);
            }
        }
    }

    internal sealed class ManualProof : IDisposable
    {
        internal readonly byte[] Point, ConfirmA, ConfirmB;
        internal ManualProof(byte[] point, byte[] confirmA, byte[] confirmB)
        {
            Point = point;
            ConfirmA = confirmA;
            ConfirmB = confirmB;
        }
        public void Dispose()
        {
            Array.Clear(ConfirmA, 0, ConfirmA.Length);
            Array.Clear(ConfirmB, 0, ConfirmB.Length);
        }
    }
}
