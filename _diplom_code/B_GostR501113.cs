using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using System;
using System.Text;

namespace ChatClient.ProtocolSignal
{
    /// <summary>
    /// Р 50.1.113—2016 / RFC 7836: HMAC, KDF, KDF_TREE, VKO_GOSTR3410_2012_512.
    /// </summary>
    public static class GostR501113
    {
        public static readonly byte[] SessionLabel = Encoding.ASCII.GetBytes("chat-session");
        public static readonly byte[] VoiceMacLabel = Encoding.ASCII.GetBytes("voice-mac");

        private static readonly byte[] Prime = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC7");
        private static readonly byte[] A = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC4");
        private static readonly byte[] B = Hex("E8C2505DEDFC86DDC1BD0B2B6667F1DA34B82574761CB0E879BD081CFD0B6265EE3CB090F30D27614CB4574010DA90DD862EF9D4EBEE4761503190785A71C760");
        private static readonly byte[] Order = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF27E69532F48D89116FF22B8D4E0560609B4B38ABFAD2B85DCACDB1411F10B275");
        private static readonly byte[] Gx = Hex("00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000003");
        private static readonly byte[] Gy = Hex("7503CFE87A836AE3A61B8816E25450E6CE5E1C93ACF1ABC1778064FDCBEFA921DF1626BE4FD036E93D75E6A50E3A41E98028FE5FC235F5B889A589CB5215F2A4");

        private static readonly ECDomainParameters Domain;
        private static readonly FpCurve Curve;

        static GostR501113()
        {
            Curve = new FpCurve(U(Prime), U(A), U(B), U(Order), BigInteger.One);
            var g = Curve.CreatePoint(U(Gx), U(Gy));
            Domain = new ECDomainParameters(Curve, g, U(Order), BigInteger.One);
            if (!RfcSelfTest())
                throw new InvalidOperationException("Самопроверка Р 50.1.113—2016 не пройдена.");
        }

        public static byte[] Hmac256(byte[] key, byte[] data)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            return new HMAC(key, 256).ComputeHash(data);
        }

        public static bool FixedEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static byte[] Kdf256(byte[] key, byte[] label, byte[] seed)
        {
            return KdfTree256(key, label, seed, 256);
        }

        public static byte[] KdfTree256(byte[] key, byte[] label, byte[] seed, int bits)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (label == null)
                throw new ArgumentNullException(nameof(label));
            if (seed == null)
                throw new ArgumentNullException(nameof(seed));
            if (bits <= 0 || (bits % 256) != 0)
                throw new ArgumentOutOfRangeException(nameof(bits));

            byte[] lengthBytes = EncodeLengthBits(bits);
            int blocks = bits / 256;
            var result = new byte[blocks * 32];
            for (int i = 1; i <= blocks; i++)
            {
                var input = new byte[1 + label.Length + 1 + seed.Length + lengthBytes.Length];
                input[0] = (byte)i;
                Buffer.BlockCopy(label, 0, input, 1, label.Length);
                input[1 + label.Length] = 0;
                Buffer.BlockCopy(seed, 0, input, 2 + label.Length, seed.Length);
                Buffer.BlockCopy(lengthBytes, 0, input, 2 + label.Length + seed.Length, lengthBytes.Length);
                byte[] block = Hmac256(key, input);
                Buffer.BlockCopy(block, 0, result, (i - 1) * 32, 32);
            }

            return result;
        }

        /// <param name="seed">Канонический контекст рукопожатия: оба долговременных ключа, оба эфемерных и оба UKM.</param>
        public static void DeriveSessionKeys(byte[] kekVko, byte[] seed, out byte[] encryptionKey, out byte[] macKey)
        {
            byte[] material = KdfTree256(kekVko, SessionLabel, seed, 512);
            encryptionKey = new byte[32];
            macKey = new byte[32];
            Buffer.BlockCopy(material, 0, encryptionKey, 0, 32);
            Buffer.BlockCopy(material, 32, macKey, 0, 32);
        }

        public static byte[] Vko512FromBlob(byte[] privateD, byte[] peerBlob, byte[] ukm)
        {
            var (x, y) = ReadEccFullPublicBlob(peerBlob);
            return Vko512(U(Pad64(privateD)), U(x), U(y), ukm);
        }

        public static byte[] Vko512(BigInteger privateD, BigInteger peerX, BigInteger peerY, byte[] ukm)
        {
            if (ukm == null || ukm.Length == 0)
                throw new ArgumentException("UKM не должен быть пустым.", nameof(ukm));

            BigInteger q = Domain.N;
            BigInteger ukmInt = FromLittleEndian(ukm);
            if (ukmInt.SignValue == 0)
                throw new ArgumentException("UKM должен быть ненулевым.", nameof(ukm));

            BigInteger scalar = ukmInt.Multiply(privateD).Mod(q);
            var peer = Curve.CreatePoint(peerX, peerY).Normalize();
            if (peer.IsInfinity)
                throw new InvalidOperationException("Открытый ключ собеседника вырожден.");

            var k = peer.Multiply(scalar).Normalize();
            if (k.IsInfinity)
                throw new InvalidOperationException("VKO дал точку на бесконечности.");

            byte[] encoded = EncodePointLittleEndian(k);
            return new Streebog(512).GetHash(encoded);
        }

        public static (byte[] X, byte[] Y) ReadEccFullPublicBlob(byte[] blob)
        {
            if (blob == null || blob.Length < 545)
                throw new ArgumentException("Публичный ключ ECDH не в формате EccFullPublicBlob.", nameof(blob));

            var x = new byte[64];
            var y = new byte[64];
            Buffer.BlockCopy(blob, 417, x, 0, 64);
            Buffer.BlockCopy(blob, 481, y, 0, 64);
            return (x, y);
        }

        private static byte[] EncodePointLittleEndian(ECPoint point)
        {
            byte[] x = ToLittleEndian(point.AffineXCoord.ToBigInteger(), 64);
            byte[] y = ToLittleEndian(point.AffineYCoord.ToBigInteger(), 64);
            var result = new byte[128];
            Buffer.BlockCopy(x, 0, result, 0, 64);
            Buffer.BlockCopy(y, 0, result, 64, 64);
            return result;
        }

        private static byte[] EncodeLengthBits(int bits)
        {
            if (bits <= 0xFF)
                return new[] { (byte)bits };
            if (bits <= 0xFFFF)
                return new[] { (byte)(bits >> 8), (byte)bits };
            if (bits <= 0xFFFFFF)
                return new[] { (byte)(bits >> 16), (byte)(bits >> 8), (byte)bits };
            return new[] { (byte)(bits >> 24), (byte)(bits >> 16), (byte)(bits >> 8), (byte)bits };
        }

        private static BigInteger U(byte[] bytes) => new BigInteger(1, bytes);

        private static BigInteger FromLittleEndian(byte[] le)
        {
            var be = new byte[le.Length];
            for (int i = 0; i < le.Length; i++)
                be[i] = le[le.Length - 1 - i];
            return new BigInteger(1, be);
        }

        private static byte[] ToLittleEndian(BigInteger value, int size)
        {
            byte[] be = Pad64(value.ToByteArrayUnsigned());
            if (size != 64)
            {
                var sized = new byte[size];
                Buffer.BlockCopy(be, 64 - size, sized, 0, size);
                be = sized;
            }

            Array.Reverse(be);
            return be;
        }

        private static byte[] Pad64(byte[] value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            if (value.Length == 64)
                return value;
            if (value.Length > 64)
            {
                var trimmed = new byte[64];
                Buffer.BlockCopy(value, value.Length - 64, trimmed, 0, 64);
                return trimmed;
            }

            var padded = new byte[64];
            Buffer.BlockCopy(value, 0, padded, 64 - value.Length, value.Length);
            return padded;
        }

        private static bool RfcSelfTest()
        {
            byte[] key = Hex("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
            byte[] hmacT = Hex("0126bdb87800af214341456563780100");
            byte[] hmacExpected = Hex("a1aa5f7de402d7b3d323f2991c8d4534013137010a83754fd0af6d7cd4922ed9");
            if (!FixedEquals(Hmac256(key, hmacT), hmacExpected))
                return false;

            byte[] label = Hex("26bdb878");
            byte[] seed = Hex("af21434145656378");
            if (!FixedEquals(Kdf256(key, label, seed), hmacExpected))
                return false;

            byte[] tree = KdfTree256(key, label, seed, 512);
            byte[] k1 = Hex("22b6837845c6bef65ea71672b265831086d3c76aebe6dae91cad51d83f79d16b");
            if (tree.Length < 32)
                return false;
            var gotK1 = new byte[32];
            Buffer.BlockCopy(tree, 0, gotK1, 0, 32);
            if (!FixedEquals(gotK1, k1))
                return false;

            byte[] ukm = Hex("1d80603c8544c727");
            byte[] privA = Hex("c990ecd972fce84ec4db022778f50fcac726f46708384b8d458304962d7147f8c2db41cef22c90b102f2968404f9b9be6d47c79692d81826b32b8daca43cb667");
            byte[] pubBxy = Hex("192fe183b9713a077253c72c8735de2ea42a3dbc66ea317838b65fa32523cd5efca974eda7c863f4954d1147f1f2b25c395fce1c129175e876d132e94ed5a65104883b414c9b592ec4dc84826f07d0b6d9006dda176ce48c391e3f97d102e03bb598bf132a228a45f7201aba08fc524a2d77e43a362ab022ad4028f75bde3b79");
            byte[] expected = Hex("79f002a96940ce7bde3259a52e015297adaad84597a0d205b50e3e1719f97bfa7ee1d2661fa9979a5aa235b558a7e6d9f88f982dd63fc35a8ec0dd5e242d3bdf");
            BigInteger d = FromLittleEndian(privA);
            BigInteger x = FromLittleEndian(Slice(pubBxy, 0, 64));
            BigInteger y = FromLittleEndian(Slice(pubBxy, 64, 64));
            byte[] vko = Vko512(d, x, y, ukm);
            return FixedEquals(vko, expected);
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            var part = new byte[length];
            Buffer.BlockCopy(data, offset, part, 0, length);
            return part;
        }

        private static byte[] Hex(string hex) => hex.HexToByteArray();
    }
}
