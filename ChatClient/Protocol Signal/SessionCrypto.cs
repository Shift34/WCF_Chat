using System;

namespace ChatClient.ProtocolSignal
{
    public enum SessionContentType : byte
    {
        Chat = 1,
        Control = 2
    }

    public sealed class ReplayWindow
    {
        private ulong _next;
        private ulong _bitmap;

        static ReplayWindow()
        {
            var window = new ReplayWindow();
            if (!window.Accept(0) || window.Accept(0))
                throw new InvalidOperationException("Окно повторов приняло повтор.");
            if (!window.Accept(70) || window.Accept(70))
                throw new InvalidOperationException("Окно повторов приняло повтор после скачка номера.");
        }

        public bool Accept(ulong seq)
        {
            if (seq >= _next)
            {
                ulong shift = seq - _next + 1;
                // Сдвиг на 64 и больше в ulong обнуляется (маска 6 бит), поэтому
                // окно сбрасывается явно. Младший бит отмечает только что принятый номер:
                // иначе повтор этого же пакета снова проходит проверку.
                if (shift >= 64)
                    _bitmap = 1;
                else
                    _bitmap = (_bitmap << (int)shift) | 1UL;
                _next = seq + 1;
                return true;
            }

            ulong distance = _next - 1 - seq;
            if (distance >= 64)
                return false;

            ulong bit = 1UL << (int)distance;
            if ((_bitmap & bit) != 0)
                return false;

            _bitmap |= bit;
            return true;
        }

        public void Reset()
        {
            _next = 0;
            _bitmap = 0;
        }
    }

    public static class SessionCrypto
    {
        public const byte Version = 0xA1;
        public const int HeaderSize = 10;
        public const int MacSize = 32;

        public static byte[] Protect(Kuznechik cipher, byte[] encKey, byte[] macKey, ulong seq, SessionContentType type, byte[] plain, out byte[] mac)
        {
            if (cipher == null)
                throw new ArgumentNullException(nameof(cipher));
            if (plain == null)
                throw new ArgumentNullException(nameof(plain));

            byte[] cipherText = cipher.KuzEncript(plain, encKey);
            var body = new byte[HeaderSize + cipherText.Length];
            body[0] = Version;
            body[1] = (byte)type;
            WriteU64(body, 2, seq);
            Buffer.BlockCopy(cipherText, 0, body, HeaderSize, cipherText.Length);
            mac = GostR501113.Hmac256(macKey, body);
            return body;
        }

        public static byte[] WrapBlob(Kuznechik cipher, byte[] encKey, byte[] macKey, ulong seq, SessionContentType type, byte[] plain)
        {
            byte[] body = Protect(cipher, encKey, macKey, seq, type, plain, out byte[] mac);
            var blob = new byte[body.Length + mac.Length];
            Buffer.BlockCopy(body, 0, blob, 0, body.Length);
            Buffer.BlockCopy(mac, 0, blob, body.Length, mac.Length);
            return blob;
        }

        public static bool Open(Kuznechik cipher, byte[] encKey, byte[] macKey, ReplayWindow window, SessionContentType expected, byte[] body, byte[] mac, out byte[] plain, out ulong seq)
        {
            plain = null;
            seq = 0;
            if (cipher == null || body == null || body.Length <= HeaderSize || mac == null)
                return false;
            if (body[0] != Version || body[1] != (byte)expected)
                return false;
            if (!GostR501113.FixedEquals(GostR501113.Hmac256(macKey, body), mac))
                return false;

            seq = ReadU64(body, 2);
            if (window != null && !window.Accept(seq))
                return false;

            var cipherText = new byte[body.Length - HeaderSize];
            Buffer.BlockCopy(body, HeaderSize, cipherText, 0, cipherText.Length);
            plain = cipher.KuzDecript(cipherText, encKey);
            return plain != null;
        }

        public static bool OpenBlob(Kuznechik cipher, byte[] encKey, byte[] macKey, ReplayWindow window, SessionContentType expected, byte[] blob, out byte[] plain)
        {
            plain = null;
            if (blob == null || blob.Length <= HeaderSize + MacSize)
                return false;

            int bodyLength = blob.Length - MacSize;
            var body = new byte[bodyLength];
            var mac = new byte[MacSize];
            Buffer.BlockCopy(blob, 0, body, 0, bodyLength);
            Buffer.BlockCopy(blob, bodyLength, mac, 0, MacSize);
            return Open(cipher, encKey, macKey, window, expected, body, mac, out plain, out _);
        }

        private static void WriteU64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadU64(byte[] buffer, int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
                value |= (ulong)buffer[offset + i] << (8 * i);
            return value;
        }
    }

    /// <summary>
    /// Имитовставка заголовка и шифртекста голоса: HMAC по Р 50.1.113, ключ из KDF.
    /// </summary>
    public static class MediaAuthenticator
    {
        public const byte VoiceAuthenticated = 0x02;
        public const int TagSize = 16;

        public static byte[] VoiceMacKey(byte[] sessionKey, byte[] iv)
        {
            if (sessionKey == null || sessionKey.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта.", nameof(sessionKey));
            if (iv == null || iv.Length == 0)
                throw new ArgumentException("IV не должен быть пустым.", nameof(iv));

            return GostR501113.Kdf256(sessionKey, GostR501113.VoiceMacLabel, iv);
        }

        public static byte[] Tag(byte[] macKey, byte[] data, int offset, int length)
        {
            return MediaMacCache.Compute(macKey, data, offset, length, TagSize);
        }

        public static bool Verify(byte[] macKey, byte[] data, int offset, int length, byte[] tag, int tagOffset)
        {
            if (macKey == null || data == null || tag == null)
                return false;
            if (offset < 0 || length < 0 || tagOffset < 0)
                return false;
            if (offset + length > data.Length || tagOffset + TagSize > tag.Length)
                return false;

            var actual = new byte[TagSize];
            Buffer.BlockCopy(tag, tagOffset, actual, 0, TagSize);
            return GostR501113.FixedEquals(Tag(macKey, data, offset, length), actual);
        }
    }

    internal static class MediaMacCache
    {
        [ThreadStatic]
        private static byte[] _key;

        [ThreadStatic]
        private static KuznechikMediaMac _mac;

        public static byte[] Compute(byte[] macKey, byte[] data, int offset, int length, int tagLength)
        {
            if (_mac == null || _key == null || _key.Length != macKey.Length || !KeysEqual(_key, macKey))
            {
                _mac?.Dispose();
                _key = (byte[])macKey.Clone();
                _mac = new KuznechikMediaMac(_key);
            }

            return _mac.Compute(data, offset, length, tagLength);
        }

        private static bool KeysEqual(byte[] left, byte[] right)
        {
            if (left.Length != right.Length)
                return false;
            int diff = 0;
            for (int i = 0; i < left.Length; i++)
                diff |= left[i] ^ right[i];
            return diff == 0;
        }
    }
}
