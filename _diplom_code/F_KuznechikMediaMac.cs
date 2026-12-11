using System;

namespace ChatClient.ProtocolSignal
{
    /// <summary>
    /// Простая имитовставка на Кузнечике для голоса/видео:
    /// свертка данных в один блок + одно шифрование (без Streebog и без AES).
    /// Подходит для короткоживущих ключей звонка.
    /// </summary>
    public sealed class KuznechikMediaMac : IDisposable
    {
        private readonly Kuznechik _cipher = new Kuznechik();
        private readonly byte[] _state = new byte[16];
        private readonly byte[] _key = new byte[32];
        private readonly object _lock = new object();
        private bool _disposed;

        public KuznechikMediaMac(byte[] key)
        {
            if (key == null || key.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта.", nameof(key));

            Array.Copy(key, _key, 32);
            _cipher.GenerateRoundKeys(_key);
        }

        public byte[] Compute(byte[] data, int offset, int length, int tagLength)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));
            if (offset < 0 || length < 0 || offset + length > data.Length)
                throw new ArgumentOutOfRangeException(nameof(length));
            if (tagLength <= 0 || tagLength > 16)
                throw new ArgumentOutOfRangeException(nameof(tagLength));

            lock (_lock)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(KuznechikMediaMac));

                Array.Clear(_state, 0, 16);
                _state[0] ^= (byte)length;
                _state[1] ^= (byte)(length >> 8);
                _state[2] ^= (byte)(length >> 16);
                _state[3] ^= (byte)(length >> 24);

                for (int i = 0; i < length; i++)
                {
                    int lane = i & 15;
                    _state[lane] ^= (byte)(data[offset + i] + (byte)(i * 131));
                }

                _cipher.EncryptInPlace(_state);

                var tag = new byte[tagLength];
                Array.Copy(_state, 0, tag, 0, tagLength);
                return tag;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                Array.Clear(_key, 0, _key.Length);
                Array.Clear(_state, 0, _state.Length);
            }
        }
    }
}
