using System;
using System.Security.Cryptography;

namespace ChatClient.ProtocolSignal
{
    public class KuznechikStreaming : IDisposable
    {
        private Kuznechik _kuznechik;
        private byte[] _counter;
        private byte[] _iv;
        private byte[] _masterKey;
        private readonly object _lockObj = new object();
        private byte[] _gammaBuffer;
        private int _gammaBufferOffset;
        private readonly byte[] _packetNumberBytes = new byte[8];

        public KuznechikStreaming(byte[] key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (key.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта (256 бит)", nameof(key));

            _masterKey = new byte[32];
            Array.Copy(key, _masterKey, 32);
            _kuznechik = new Kuznechik();
            _kuznechik.GenerateRoundKeys(_masterKey);
            _counter = new byte[16];
            _iv = new byte[16];
            _gammaBuffer = new byte[16];
            _gammaBufferOffset = 16;
        }

        public void InitSession(byte[] iv)
        {
            if (iv == null)
                throw new ArgumentNullException(nameof(iv));
            if (iv.Length != 8 && iv.Length != 16)
                throw new ArgumentException("IV должен быть 8 или 16 байт", nameof(iv));

            lock (_lockObj)
            {
                Array.Clear(_iv, 0, _iv.Length);
                Array.Copy(iv, _iv, iv.Length);
                Array.Clear(_counter, 0, _counter.Length);
                Array.Copy(_iv, _counter, _iv.Length);
                _gammaBufferOffset = 16;
            }
        }

        public void UpdateKey(byte[] newKey, byte[] newIV)
        {
            if (newKey == null)
                throw new ArgumentNullException(nameof(newKey));
            if (newKey.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта (256 бит)", nameof(newKey));
            if (newIV == null)
                throw new ArgumentNullException(nameof(newIV));
            if (newIV.Length != 8 && newIV.Length != 16)
                throw new ArgumentException("IV должен быть 8 или 16 байт", nameof(newIV));

            lock (_lockObj)
            {
                Array.Copy(newKey, _masterKey, 32);
                _kuznechik.GenerateRoundKeys(_masterKey);
                Array.Clear(_iv, 0, _iv.Length);
                Array.Copy(newIV, _iv, newIV.Length);
                Array.Clear(_counter, 0, _counter.Length);
                Array.Copy(_iv, _counter, _iv.Length);
                _gammaBufferOffset = 16;
            }
        }

        public void XorPacket(byte[] data, int offset, int length, long packetNumber)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            lock (_lockObj)
            {
                Array.Copy(_iv, _counter, 16);
                WriteInt64(_packetNumberBytes, packetNumber);
                for (int i = 0; i < 8; i++)
                    _counter[i] ^= _packetNumberBytes[i];
                _gammaBufferOffset = 16;

                int processed = 0;
                while (processed < length)
                {
                    if (_gammaBufferOffset >= _gammaBuffer.Length)
                        GenerateGammaBlock();

                    int blockSize = Math.Min(length - processed, _gammaBuffer.Length - _gammaBufferOffset);
                    for (int i = 0; i < blockSize; i++)
                        data[offset + processed + i] ^= _gammaBuffer[_gammaBufferOffset + i];

                    processed += blockSize;
                    _gammaBufferOffset += blockSize;
                }
            }
        }

        public byte[] EncryptVoiceFast(byte[] voiceData, int offset, int length)
        {
            if (voiceData == null || length == 0)
                return Array.Empty<byte>();

            byte[] result = new byte[length];
            Xor(voiceData, offset, result, 0, length);
            return result;
        }

        public byte[] DecryptVoiceFast(byte[] encryptedData)
        {
            return EncryptVoiceFast(encryptedData, 0, encryptedData.Length);
        }

        public void Xor(byte[] source, int sourceOffset, byte[] destination, int destinationOffset, int length)
        {
            lock (_lockObj)
            {
                int processed = 0;
                while (processed < length)
                {
                    if (_gammaBufferOffset >= _gammaBuffer.Length)
                        GenerateGammaBlock();

                    int blockSize = Math.Min(length - processed, _gammaBuffer.Length - _gammaBufferOffset);
                    for (int i = 0; i < blockSize; i++)
                        destination[destinationOffset + processed + i] =
                            (byte)(source[sourceOffset + processed + i] ^ _gammaBuffer[_gammaBufferOffset + i]);

                    processed += blockSize;
                    _gammaBufferOffset += blockSize;
                }
            }
        }

        public void XorInPlace(byte[] data, int offset, int length)
        {
            Xor(data, offset, data, offset, length);
        }

        private void GenerateGammaBlock()
        {
            Array.Copy(_counter, _gammaBuffer, 16);
            _kuznechik.EncryptInPlace(_gammaBuffer);

            // В режиме CTR по ГОСТ Р 34.13-2015 увеличивается младшая
            // 64-битная половина 128-битного счетчика.
            for (int j = 15; j >= 8; j--)
            {
                _counter[j]++;
                if (_counter[j] != 0)
                    break;
            }

            _gammaBufferOffset = 0;
        }

        private static void WriteInt64(byte[] dest, long value)
        {
            unchecked
            {
                dest[0] = (byte)value;
                dest[1] = (byte)(value >> 8);
                dest[2] = (byte)(value >> 16);
                dest[3] = (byte)(value >> 24);
                dest[4] = (byte)(value >> 32);
                dest[5] = (byte)(value >> 40);
                dest[6] = (byte)(value >> 48);
                dest[7] = (byte)(value >> 56);
            }
        }

        public void Dispose()
        {
            if (_counter != null)
                Array.Clear(_counter, 0, _counter.Length);
            if (_masterKey != null)
                Array.Clear(_masterKey, 0, _masterKey.Length);
            if (_gammaBuffer != null)
                Array.Clear(_gammaBuffer, 0, _gammaBuffer.Length);
            if (_iv != null)
                Array.Clear(_iv, 0, _iv.Length);
        }
    }

    public class Kuznechik
    {

        byte[][] iterC = new byte[32][]; // массив итерационных констант
        byte[][] iterK = new byte[10][]; // массив итерационных ключей

        static byte[] Pi = new byte[256]
        {
            252, 238, 221, 17, 207, 110, 49, 22, 251, 196, 250, 218, 35, 197, 4, 77,
            233, 119, 240, 219, 147, 46, 153, 186, 23, 54, 241, 187, 20, 205, 95, 193,
            249, 24, 101, 90, 226, 92, 239, 33, 129, 28, 60, 66, 139, 1, 142, 79,
            5, 132, 2, 174, 227, 106, 143, 160, 6, 11, 237, 152, 127, 212, 211, 31,
            235, 52, 44, 81, 234, 200, 72, 171, 242, 42, 104, 162, 253, 58, 206, 204,
            181, 112, 14, 86, 8, 12, 118, 18, 191, 114, 19, 71, 156, 183, 93, 135,
            21, 161, 150, 41, 16, 123, 154, 199, 243, 145, 120, 111, 157, 158, 178, 177,
            50, 117, 25, 61, 255, 53, 138, 126, 109, 84, 198, 128, 195, 189, 13, 87,
            223, 245, 36, 169, 62, 168, 67, 201, 215, 121, 214, 246, 124, 34, 185, 3,
            224, 15, 236, 222, 122, 148, 176, 188, 220, 232, 40, 80, 78, 51, 10, 74,
            167, 151, 96, 115, 30, 0, 98, 68, 26, 184, 56, 130, 100, 159, 38, 65,
            173, 69, 70, 146, 39, 94, 85, 47, 140, 163, 165, 125, 105, 213, 149, 59,
            7, 88, 179, 64, 134, 172, 29, 247, 48, 55, 107, 228, 136, 217, 231, 137,
            225, 27, 131, 73, 76, 63, 248, 254, 141, 83, 170, 144, 202, 216, 133, 97,
            32, 113, 103, 164, 45, 43, 9, 91, 203, 155, 37, 208, 190, 229, 108, 82,
            89, 166, 116, 210, 230, 244, 180, 192, 209, 102, 175, 194, 57, 75, 99, 182
        };

        static byte[] Pi_Reverse = new byte[256]
        {
            0xA5, 0x2D, 0x32, 0x8F, 0x0E, 0x30, 0x38, 0xC0, 0x54, 0xE6, 0x9E, 0x39, 0x55, 0x7E, 0x52, 0x91,
            0x64, 0x03, 0x57, 0x5A, 0x1C, 0x60, 0x07, 0x18, 0x21, 0x72, 0xA8, 0xD1, 0x29, 0xC6, 0xA4, 0x3F,
            0xE0, 0x27, 0x8D, 0x0C, 0x82, 0xEA, 0xAE, 0xB4, 0x9A, 0x63, 0x49, 0xE5, 0x42, 0xE4, 0x15, 0xB7,
            0xC8, 0x06, 0x70, 0x9D, 0x41, 0x75, 0x19, 0xC9, 0xAA, 0xFC, 0x4D, 0xBF, 0x2A, 0x73, 0x84, 0xD5,
