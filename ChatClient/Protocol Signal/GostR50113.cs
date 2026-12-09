using ChatClient.Protocol_Signal;
using ChatClient.ProtocolSignal;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.Security;
using System;
using System.Security.Cryptography;
using System.Text;

namespace ChatClient
{
    /// <summary>
    /// Согласование и диверсификация по Р 50.1.113—2016:
    /// VKO_GOSTR3410_2012_512 (п. 4.3.2) и KDF_TREE_GOSTR3411_2012_256 (п. 4.5, R = 1).
    /// Координата X точки VKO хешируется Streebog-512 в little-endian, как в VKO из RFC 4357, на который ссылается рекомендация.
    /// Сервер ключи не подтверждает: одинаковый код сеанса на обоих экранах — единственная проверка, что ключи не подменены.
    /// </summary>
    public sealed class GostVkoKey
    {
        private static readonly byte[] Prime = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC7");
        private static readonly byte[] A = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC4");
        private static readonly byte[] B = Hex("E8C2505DEDFC86DDC1BD0B2B6667F1DA34B82574761CB0E879BD081CFD0B6265EE3CB090F30D27614CB4574010DA90DD862EF9D4EBEE4761503190785A71C760");
        private static readonly byte[] Order = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF27E69532F48D89116FF22B8D4E0560609B4B38ABFAD2B85DCACDB1411F10B275");
        private static readonly byte[] Gx = Hex("00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000003");
        private static readonly byte[] Gy = Hex("7503CFE87A836AE3A61B8816E25450E6CE5E1C93ACF1ABC1778064FDCBEFA921DF1626BE4FD036E93D75E6A50E3A41E98028FE5FC235F5B889A589CB5215F2A4");

        private readonly ECPrivateKeyParameters _privateKey;
        private readonly FpCurve _curve;
        private readonly ECDomainParameters _domain;

        public GostVkoKey()
        {
            _curve = new FpCurve(U(Prime), U(A), U(B), U(Order), BigInteger.One);
            var g = _curve.CreatePoint(U(Gx), U(Gy));
            _domain = new ECDomainParameters(_curve, g, U(Order), BigInteger.One);
            var gen = new ECKeyPairGenerator();
            gen.Init(new ECKeyGenerationParameters(_domain, new SecureRandom()));
            var pair = gen.GenerateKeyPair();
            _privateKey = (ECPrivateKeyParameters)pair.Private;
            var pub = (ECPublicKeyParameters)pair.Public;
            PublicBlob = EccBlob.Create(Fixed(pub.Q.AffineXCoord.ToBigInteger()), Fixed(pub.Q.AffineYCoord.ToBigInteger()));
        }

        public byte[] PublicBlob { get; }

        /// <summary>KEK длины 64 байта: H_512(X), X — little-endian координата (m/q·UKM·d mod q)·Q. Кофактор кривой равен 1.</summary>
        public byte[] AgreeKek(byte[] peerBlob, byte[] ukm)
        {
            if (ukm == null || ukm.Length == 0 || ukm.Length > 32)
                throw new ArgumentException("UKM должен быть от 1 до 32 байт.", nameof(ukm));

            var ukmInt = new BigInteger(1, ukm);
            if (ukmInt.SignValue <= 0 || ukmInt.BitLength > 256)
                throw new ArgumentException("UKM вне диапазона VKO_512 (1 … 2^256-1).", nameof(ukm));

            var (qx, qy) = EccBlob.ReadPoint(peerBlob);
            var q = _curve.CreatePoint(U(qx), U(qy)).Normalize();
            if (q.IsInfinity)
                throw new CryptographicException("Открытый ключ собеседника — точка на бесконечности.");

            var scalar = ukmInt.Multiply(_privateKey.D).Mod(_domain.N);
            var point = q.Multiply(scalar).Normalize();
            if (point.IsInfinity)
                throw new CryptographicException("VKO дал точку на бесконечности.");

            byte[] xLe = LittleEndian(point.AffineXCoord.ToBigInteger(), 64);
            return new Streebog(512).GetHash(xLe);
        }

        private static BigInteger U(byte[] bytes) => new BigInteger(1, bytes);

        private static byte[] Fixed(BigInteger value)
        {
            byte[] raw = value.ToByteArrayUnsigned();
            if (raw.Length > 64)
                throw new InvalidOperationException("Координата длиннее поля.");
            if (raw.Length == 64)
                return raw;
            var padded = new byte[64];
            Buffer.BlockCopy(raw, 0, padded, 64 - raw.Length, raw.Length);
            return padded;
        }

        private static byte[] LittleEndian(BigInteger value, int size)
        {
            byte[] be = Fixed(value);
            Array.Reverse(be);
            if (be.Length != size)
                throw new InvalidOperationException("Неверная длина координаты.");
            return be;
        }

        private static byte[] Hex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }
    }

    public static class GostR50113Kdf
    {
        public static readonly byte[] SessionLabel = Encoding.ASCII.GetBytes("WCFCHAT-R50113-V1");

        /// <summary>KDF_TREE_GOSTR3411_2012_256, R = 1. [L]_b — минимальный big-endian без ведущих нулей.</summary>
        public static byte[] Tree256(byte[] key, byte[] label, byte[] seed, int lengthBits)
        {
            if (key == null || key.Length == 0)
                throw new ArgumentException("Ключ KDF пуст.", nameof(key));
            if (lengthBits <= 0 || lengthBits % 8 != 0 || lengthBits > 256 * 255)
                throw new ArgumentOutOfRangeException(nameof(lengthBits));

            int blocks = (lengthBits + 255) / 256;
            byte[] length = MinimalBigEndian(lengthBits);
            var material = new byte[blocks * 32];
            for (int i = 1; i <= blocks; i++)
            {
                var message = new byte[1 + label.Length + 1 + seed.Length + length.Length];
                int o = 0;
                message[o++] = (byte)i;
                Buffer.BlockCopy(label, 0, message, o, label.Length);
                o += label.Length;
                message[o++] = 0x00;
                Buffer.BlockCopy(seed, 0, message, o, seed.Length);
                o += seed.Length;
                Buffer.BlockCopy(length, 0, message, o, length.Length);
                byte[] block = SignalProtocolExample.ComputeHmac(key, message);
                Buffer.BlockCopy(block, 0, material, (i - 1) * 32, 32);
            }

            int bytes = lengthBits / 8;
            if (material.Length == bytes)
                return material;
            var trimmed = new byte[bytes];
            Buffer.BlockCopy(material, 0, trimmed, 0, bytes);
            return trimmed;
        }

        public static void DeriveChatKeys(byte[] kek, byte[] seed, out byte[] encKey, out byte[] macKey, out string sasCode)
        {
            byte[] material = Tree256(kek, SessionLabel, seed, 768);
            encKey = new byte[32];
            macKey = new byte[32];
            var sas = new byte[32];
            Buffer.BlockCopy(material, 0, encKey, 0, 32);
            Buffer.BlockCopy(material, 32, macKey, 0, 32);
            Buffer.BlockCopy(material, 64, sas, 0, 32);
            uint code = BitConverter.ToUInt32(sas, 0) % 1000000u;
            sasCode = code.ToString("D6");
        }

        private static byte[] MinimalBigEndian(int value)
        {
            if (value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (value <= 0xFF)
                return new[] { (byte)value };
            if (value <= 0xFFFF)
                return new[] { (byte)(value >> 8), (byte)value };
            return new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        }
    }

    public static class GostSessionHandshake
    {
        private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("R50113-HS1");

        public static byte[] Transcript(byte[] ecdh, byte[] sign, byte[] ukm, byte[] nonce)
        {
            var body = new byte[Prefix.Length + 2 + ecdh.Length + 2 + sign.Length + ukm.Length + nonce.Length];
            int o = 0;
            Buffer.BlockCopy(Prefix, 0, body, o, Prefix.Length);
            o += Prefix.Length;
            body[o++] = (byte)(ecdh.Length >> 8);
            body[o++] = (byte)ecdh.Length;
            Buffer.BlockCopy(ecdh, 0, body, o, ecdh.Length);
            o += ecdh.Length;
            body[o++] = (byte)(sign.Length >> 8);
            body[o++] = (byte)sign.Length;
            Buffer.BlockCopy(sign, 0, body, o, sign.Length);
            o += sign.Length;
            Buffer.BlockCopy(ukm, 0, body, o, ukm.Length);
            o += ukm.Length;
            Buffer.BlockCopy(nonce, 0, body, o, nonce.Length);
            return body;
        }

        public static byte[] Export(byte[] ecdh, byte[] sign, byte[] ukm, byte[] nonce, byte[] signature)
        {
            var blob = new byte[1 + 2 + ecdh.Length + 2 + sign.Length + 16 + 32 + 2 + signature.Length];
            int o = 0;
            blob[o++] = 1;
            WriteU16(blob, ref o, ecdh.Length);
            Buffer.BlockCopy(ecdh, 0, blob, o, ecdh.Length);
            o += ecdh.Length;
            WriteU16(blob, ref o, sign.Length);
            Buffer.BlockCopy(sign, 0, blob, o, sign.Length);
            o += sign.Length;
            Buffer.BlockCopy(ukm, 0, blob, o, 16);
            o += 16;
            Buffer.BlockCopy(nonce, 0, blob, o, 32);
            o += 32;
            WriteU16(blob, ref o, signature.Length);
            Buffer.BlockCopy(signature, 0, blob, o, signature.Length);
            return blob;
        }

        public static bool TryImport(byte[] blob, out byte[] ecdh, out byte[] sign, out byte[] ukm, out byte[] nonce, out byte[] signature)
        {
            ecdh = sign = ukm = nonce = signature = null;
            try
            {
                if (blob == null || blob.Length < 1 + 4 + 545 + 16 + 32 || blob[0] != 1)
                    return false;
                int o = 1;
                int ecdhLen = ReadU16(blob, ref o);
                if (ecdhLen != 545 || o + ecdhLen > blob.Length)
                    return false;
                ecdh = new byte[ecdhLen];
                Buffer.BlockCopy(blob, o, ecdh, 0, ecdhLen);
                o += ecdhLen;
                int signLen = ReadU16(blob, ref o);
                if (signLen < 32 || signLen > 200 || o + signLen > blob.Length)
                    return false;
                sign = new byte[signLen];
                Buffer.BlockCopy(blob, o, sign, 0, signLen);
                o += signLen;
                if (o + 16 + 32 + 2 > blob.Length)
                    return false;
                ukm = new byte[16];
                nonce = new byte[32];
                Buffer.BlockCopy(blob, o, ukm, 0, 16);
                o += 16;
                Buffer.BlockCopy(blob, o, nonce, 0, 32);
                o += 32;
                int sigLen = ReadU16(blob, ref o);
                if (sigLen < 32 || sigLen > 256 || o + sigLen != blob.Length)
                    return false;
                signature = new byte[sigLen];
                Buffer.BlockCopy(blob, o, signature, 0, sigLen);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static byte[] CombineUkm(byte[] low, byte[] high)
        {
            var input = new byte[low.Length + high.Length];
            Buffer.BlockCopy(low, 0, input, 0, low.Length);
            Buffer.BlockCopy(high, 0, input, low.Length, high.Length);
            byte[] hash = new Streebog(256).GetHash(input);
            var ukm = new byte[16];
            Buffer.BlockCopy(hash, 0, ukm, 0, 16);
            return ukm;
        }

        public static byte[] Seed(byte[] ukm, byte[] ecdhLow, byte[] signLow, byte[] ecdhHigh, byte[] signHigh, byte[] nonceLow, byte[] nonceHigh)
        {
            var ids = new byte[ecdhLow.Length + signLow.Length + ecdhHigh.Length + signHigh.Length];
            int o = 0;
            Buffer.BlockCopy(ecdhLow, 0, ids, o, ecdhLow.Length); o += ecdhLow.Length;
            Buffer.BlockCopy(signLow, 0, ids, o, signLow.Length); o += signLow.Length;
            Buffer.BlockCopy(ecdhHigh, 0, ids, o, ecdhHigh.Length); o += ecdhHigh.Length;
            Buffer.BlockCopy(signHigh, 0, ids, o, signHigh.Length);
            byte[] idHash = new Streebog(256).GetHash(ids);
            var seed = new byte[16 + 32 + 32 + 32];
            Buffer.BlockCopy(ukm, 0, seed, 0, 16);
            Buffer.BlockCopy(idHash, 0, seed, 16, 32);
            Buffer.BlockCopy(nonceLow, 0, seed, 48, 32);
            Buffer.BlockCopy(nonceHigh, 0, seed, 80, 32);
            return seed;
        }

        public static int Compare(byte[] left, byte[] right)
        {
            int n = Math.Min(left.Length, right.Length);
            for (int i = 0; i < n; i++)
            {
                int d = left[i] - right[i];
                if (d != 0)
                    return d;
            }
            return left.Length - right.Length;
        }

        public static bool FixedEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++)
                diff |= left[i] ^ right[i];
            return diff == 0;
        }

        private static void WriteU16(byte[] buffer, ref int offset, int value)
        {
            buffer[offset++] = (byte)(value >> 8);
            buffer[offset++] = (byte)value;
        }

        private static int ReadU16(byte[] buffer, ref int offset)
        {
            int value = (buffer[offset] << 8) | buffer[offset + 1];
            offset += 2;
            return value;
        }
    }

    public static class GostChatFrame
    {
        public const byte Version = 2;
        public const byte TypeText = 1;

        public static void Protect(long sequence, byte[] plain, byte[] encKey, byte[] macKey, Kuznechik cipher, GostSignature signature, out byte[] body, out byte[] mac, out byte[] sign)
        {
            byte[] encrypted = cipher.KuzEncript(plain, encKey);
            body = new byte[10 + encrypted.Length];
            body[0] = Version;
            body[1] = TypeText;
            Buffer.BlockCopy(BitConverter.GetBytes(sequence), 0, body, 2, 8);
            Buffer.BlockCopy(encrypted, 0, body, 10, encrypted.Length);
            mac = SignalProtocolExample.ComputeHmac(macKey, body);
            var signed = new byte[10 + plain.Length];
            Buffer.BlockCopy(body, 0, signed, 0, 10);
            Buffer.BlockCopy(plain, 0, signed, 10, plain.Length);
            sign = signature.Sign(signed);
        }

        public static bool TryOpen(byte[] body, byte[] mac, byte[] sign, byte[] encKey, byte[] macKey, Kuznechik cipher, GostSignature signature, out long sequence, out byte[] plain, out string error)
        {
            sequence = 0;
            plain = null;
            error = null;
            if (body == null || body.Length < 18 || mac == null || sign == null)
            {
                error = "пустой кадр";
                return false;
            }
            if (body[0] != Version || body[1] != TypeText)
            {
                error = "неизвестный заголовок";
                return false;
            }

            byte[] expected = SignalProtocolExample.ComputeHmac(macKey, body);
            if (!GostSessionHandshake.FixedEquals(expected, mac))
            {
                error = "нарушена целостность";
                return false;
            }

            sequence = BitConverter.ToInt64(body, 2);
            if (sequence <= 0)
            {
                error = "неверный номер";
                return false;
            }

            byte[] encrypted = new byte[body.Length - 10];
            Buffer.BlockCopy(body, 10, encrypted, 0, encrypted.Length);
            try
            {
                plain = cipher.KuzDecript(encrypted, encKey);
            }
            catch
            {
                error = "не удалось расшифровать";
                return false;
            }

            var signed = new byte[10 + plain.Length];
            Buffer.BlockCopy(body, 0, signed, 0, 10);
            Buffer.BlockCopy(plain, 0, signed, 10, plain.Length);
            if (!signature.Verify(signed, sign))
            {
                error = "подпись не сошлась";
                plain = null;
                return false;
            }

            return true;
        }
    }

    internal static class EccBlob
    {
        public static byte[] Create(byte[] qx, byte[] qy)
        {
            var blob = new byte[545];
            WriteInt(blob, 0, 0x504B4345);
            WriteInt(blob, 4, 1);
            WriteInt(blob, 8, 1);
            WriteInt(blob, 12, 0);
            WriteInt(blob, 16, 64);
            WriteInt(blob, 20, 64);
            WriteInt(blob, 24, 1);
            WriteInt(blob, 28, 0);
            Buffer.BlockCopy(GostVkoKeyPrime.Prime, 0, blob, 32, 64);
            Buffer.BlockCopy(GostVkoKeyPrime.A, 0, blob, 96, 64);
            Buffer.BlockCopy(GostVkoKeyPrime.B, 0, blob, 160, 64);
            Buffer.BlockCopy(GostVkoKeyPrime.Gx, 0, blob, 224, 64);
            Buffer.BlockCopy(GostVkoKeyPrime.Gy, 0, blob, 288, 64);
            Buffer.BlockCopy(GostVkoKeyPrime.Order, 0, blob, 352, 64);
            blob[416] = 1;
            Buffer.BlockCopy(qx, 0, blob, 417, 64);
            Buffer.BlockCopy(qy, 0, blob, 481, 64);
            return blob;
        }

        public static (byte[] X, byte[] Y) ReadPoint(byte[] blob)
        {
            if (blob == null || blob.Length < 545)
                throw new ArgumentException("Публичный ключ ECDH не в формате EccFullPublicBlob.");
            var x = new byte[64];
            var y = new byte[64];
            Buffer.BlockCopy(blob, 417, x, 0, 64);
            Buffer.BlockCopy(blob, 481, y, 0, 64);
            return (x, y);
        }

        private static void WriteInt(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }
    }

    internal static class GostVkoKeyPrime
    {
        public static readonly byte[] Prime = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC7");
        public static readonly byte[] A = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFDC4");
        public static readonly byte[] B = Hex("E8C2505DEDFC86DDC1BD0B2B6667F1DA34B82574761CB0E879BD081CFD0B6265EE3CB090F30D27614CB4574010DA90DD862EF9D4EBEE4761503190785A71C760");
        public static readonly byte[] Order = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF27E69532F48D89116FF22B8D4E0560609B4B38ABFAD2B85DCACDB1411F10B275");
        public static readonly byte[] Gx = Hex("00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000003");
        public static readonly byte[] Gy = Hex("7503CFE87A836AE3A61B8816E25450E6CE5E1C93ACF1ABC1778064FDCBEFA921DF1626BE4FD036E93D75E6A50E3A41E98028FE5FC235F5B889A589CB5215F2A4");

        private static byte[] Hex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }
    }
}
