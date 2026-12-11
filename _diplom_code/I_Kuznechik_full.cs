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
            0xC3, 0xAF, 0x2B, 0x86, 0xA7, 0xB1, 0xB2, 0x5B, 0x46, 0xD3, 0x9F, 0xFD, 0xD4, 0x0F, 0x9C, 0x2F,
            0x9B, 0x43, 0xEF, 0xD9, 0x79, 0xB6, 0x53, 0x7F, 0xC1, 0xF0, 0x23, 0xE7, 0x25, 0x5E, 0xB5, 0x1E,
            0xA2, 0xDF, 0xA6, 0xFE, 0xAC, 0x22, 0xF9, 0xE2, 0x4A, 0xBC, 0x35, 0xCA, 0xEE, 0x78, 0x05, 0x6B,
            0x51, 0xE1, 0x59, 0xA3, 0xF2, 0x71, 0x56, 0x11, 0x6A, 0x89, 0x94, 0x65, 0x8C, 0xBB, 0x77, 0x3C,
            0x7B, 0x28, 0xAB, 0xD2, 0x31, 0xDE, 0xC4, 0x5F, 0xCC, 0xCF, 0x76, 0x2C, 0xB8, 0xD8, 0x2E, 0x36,
            0xDB, 0x69, 0xB3, 0x14, 0x95, 0xBE, 0x62, 0xA1, 0x3B, 0x16, 0x66, 0xE9, 0x5C, 0x6C, 0x6D, 0xAD,
            0x37, 0x61, 0x4B, 0xB9, 0xE3, 0xBA, 0xF1, 0xA0, 0x85, 0x83, 0xDA, 0x47, 0xC5, 0xB0, 0x33, 0xFA,
            0x96, 0x6F, 0x6E, 0xC2, 0xF6, 0x50, 0xFF, 0x5D, 0xA9, 0x8E, 0x17, 0x1B, 0x97, 0x7D, 0xEC, 0x58,
            0xF7, 0x1F, 0xFB, 0x7C, 0x09, 0x0D, 0x7A, 0x67, 0x45, 0x87, 0xDC, 0xE8, 0x4F, 0x1D, 0x4E, 0x04,
            0xEB, 0xF8, 0xF3, 0x3E, 0x3D, 0xBD, 0x8A, 0x88, 0xDD, 0xCD, 0x0B, 0x13, 0x98, 0x02, 0x93, 0x80,
            0x90, 0xD0, 0x24, 0x34, 0xCB, 0xED, 0xF4, 0xCE, 0x99, 0x10, 0x44, 0x40, 0x92, 0x3A, 0x01, 0x26,
            0x12, 0x1A, 0x48, 0x68, 0xF5, 0x81, 0x8B, 0xC7, 0xD6, 0x20, 0x0A, 0x08, 0x00, 0x4C, 0xD7, 0x74
        };

        #region Сложение_по_модулю_2

        static byte[] KuzX(byte[] input1, byte[] input2) // Преобразование Х (сложение 2х веторов по модулю 2)
        {
            byte[] output = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                output[i] = Convert.ToByte(input1[i] ^ input2[i]);
            }
            return output;
        }

        #endregion

        #region Генерация_раундовых_ключей

        private void KuzF(byte[] input1, byte[] input2, ref byte[] output1, ref byte[] output2, byte[] round_C)
        {
            byte[] state = new byte[16];
            state = KuzX(input1, round_C);
            state = KuzS(state);
            state = KuzL(state);
            output1 = KuzX(state, input2);
            output2 = input1;
        }

        private void KuzKeyGen(byte[] mas_key)
        {
            #region Генерация_раундовых_констант

            byte[][] iterNum = new byte[32][];
            for (int i = 0; i < 32; i++)
            {
                iterNum[i] = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, Convert.ToByte(i + 1) };
                iterC[i] = KuzL(iterNum[i]);
            }

            #endregion

            #region Генерация_первых_2-х_ключей

            byte[] A = new byte[16];
            for (int i = 0; i < 16; i++) A[i] = mas_key[i];
            byte[] B = new byte[16];
            int j = 0;
            for (int i = 16; i < 32; i++)
            {
                B[j] = mas_key[i];
                j++;
            }
            j = 0;
            iterK[0] = A;
            iterK[1] = B;

            byte[] C = new byte[16];
            byte[] D = new byte[16];
            #endregion

            #region Генерация_остальных_ключей

            for (int i = 0; i < 4; i++)
            {
                KuzF(A, B, ref C, ref D, iterC[0 + 8 * i]);
                KuzF(C, D, ref A, ref B, iterC[1 + 8 * i]);
                KuzF(A, B, ref C, ref D, iterC[2 + 8 * i]);
                KuzF(C, D, ref A, ref B, iterC[3 + 8 * i]);
                KuzF(A, B, ref C, ref D, iterC[4 + 8 * i]);
                KuzF(C, D, ref A, ref B, iterC[5 + 8 * i]);
                KuzF(A, B, ref C, ref D, iterC[6 + 8 * i]);
                KuzF(C, D, ref A, ref B, iterC[7 + 8 * i]);
                iterK[2 * i + 2] = A;
                iterK[2 * i + 3] = B;
            }

            #endregion

        }

        #endregion

        #region Зашифрование и расшифрование

        public byte[] KuzEncript(byte[] file, byte[] masterKey)
        {
            ValidateKey(masterKey);
            if (file == null)
                throw new ArgumentNullException(nameof(file));

            KuzKeyGen(masterKey);
            byte[] iv = new byte[8];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                random.GetBytes(iv);

            byte[] encrypted = ProcessCtr(file, iv);
            byte[] result = new byte[iv.Length + encrypted.Length];
            Array.Copy(iv, 0, result, 0, iv.Length);
            Array.Copy(encrypted, 0, result, iv.Length, encrypted.Length);
            return result;
        } // Функция зашифрования

        public byte[] KuzDecript(byte[] file, byte[] masterKey)
        {
            ValidateKey(masterKey);
            if (file == null)
                throw new ArgumentNullException(nameof(file));
            if (file.Length < 8)
                throw new ArgumentException("Шифротекст не содержит 8-байтовый IV.", nameof(file));

            KuzKeyGen(masterKey);
            byte[] iv = new byte[8];
            byte[] encrypted = new byte[file.Length - iv.Length];
            Array.Copy(file, 0, iv, 0, iv.Length);
            Array.Copy(file, iv.Length, encrypted, 0, encrypted.Length);
            return ProcessCtr(encrypted, iv);
        }

        private byte[] ProcessCtr(byte[] input, byte[] iv)
        {
            byte[] result = new byte[input.Length];
            byte[] counter = new byte[16];
            Array.Copy(iv, counter, 8);

            for (int offset = 0; offset < input.Length; offset += 16)
            {
                byte[] gamma = EncryptBlockWithRoundKeys(counter);
                int length = Math.Min(16, input.Length - offset);
                for (int i = 0; i < length; i++)
                    result[offset + i] = (byte)(input[offset + i] ^ gamma[i]);

                for (int i = 15; i >= 8; i--)
                {
                    counter[i]++;
                    if (counter[i] != 0)
                        break;
                }
            }

            return result;
        }

        internal void GenerateRoundKeys(byte[] masterKey)
        {
            ValidateKey(masterKey);
            KuzKeyGen(masterKey);
        }

        internal byte[] EncryptLoaded(byte[] block)
        {
            ValidateBlock(block);
            byte[] copy = (byte[])block.Clone();
            EncryptInPlace(copy);
            return copy;
        }

        /// <summary>
        /// Шифрует 16-байтный блок на месте без аллокаций — для CTR/имитовставки в звонках.
        /// </summary>
        internal void EncryptInPlace(byte[] block)
        {
            ValidateBlock(block);
            for (int round = 0; round < 9; round++)
            {
                KuzXInPlace(block, iterK[round]);
                KuzSInPlace(block);
                KuzLInPlace(block);
            }

            KuzXInPlace(block, iterK[9]);
        }

        public byte[] EncryptBlock(byte[] block, byte[] masterKey)
        {
            ValidateBlock(block);
            ValidateKey(masterKey);
            KuzKeyGen(masterKey);
            byte[] copy = (byte[])block.Clone();
            EncryptInPlace(copy);
            return copy;
        }

        public byte[] DecryptBlock(byte[] block, byte[] masterKey)
        {
            ValidateBlock(block);
            ValidateKey(masterKey);
            KuzKeyGen(masterKey);
            return DecryptBlockWithRoundKeys(block);
        }

        private byte[] EncryptBlockWithRoundKeys(byte[] input)
        {
            byte[] block = (byte[])input.Clone();
            EncryptInPlace(block);
            return block;
        }

        private static void KuzXInPlace(byte[] state, byte[] key)
        {
            for (int i = 0; i < 16; i++)
                state[i] ^= key[i];
        }

        private static void KuzSInPlace(byte[] state)
        {
            for (int i = 0; i < 16; i++)
                state[i] = Pi[state[i]];
        }

        private static void KuzLInPlace(byte[] state)
        {
            for (int i = 0; i < 16; i++)
                KuzRInPlace(state);
        }

        private static void KuzRInPlace(byte[] state)
        {
            byte a15 = 0;
            for (int i = 0; i <= 15; i++)
                a15 ^= KuzMulInGF(state[i], LVec[i]);
            for (int i = 15; i > 0; i--)
                state[i] = state[i - 1];
            state[0] = a15;
        }

        private byte[] DecryptBlockWithRoundKeys(byte[] input)
        {
            byte[] block = KuzX(input, iterK[9]);
            for (int round = 8; round >= 0; round--)
            {
                block = KuzLReverse(block);
                block = KuzSReverse(block);
                block = KuzX(block, iterK[round]);
            }
            return block;
        }

        private static void ValidateKey(byte[] key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (key.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта (256 бит).", nameof(key));
        }

        private static void ValidateBlock(byte[] block)
        {
            if (block == null)
                throw new ArgumentNullException(nameof(block));
            if (block.Length != 16)
                throw new ArgumentException("Блок должен быть 16 байт (128 бит).", nameof(block));
        }

        #endregion

        #region Нелинейное_преобразование_(Операция_S)

        static byte[] KuzS(byte[] input) // Прямое нелинейное преобразование S
        {
            byte[] output = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                output[i] = Pi[input[i]];
            }
            return output;
        }

        static byte[] KuzSReverse(byte[] input) // Обратное нелинейное преобразование S
        {
            byte[] output = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                output[i] = Pi_Reverse[input[i]];
            }
            return output;
        }
        #endregion

        #region Линейное_преобразование_(Операция_L)

        static byte KuzMulInGF(byte a, byte b)
        {
            byte p = 0;
            byte counter;
            byte hi_bit_set;
            for (counter = 0; counter < 8 && a != 0 && b != 0; counter++)
            {
                if ((b & 1) != 0)
                    p ^= a;
                hi_bit_set = (byte)(a & 0x80);
                a <<= 1;
                if (hi_bit_set != 0)
                    a ^= 0xc3; /* x^8 + x^7 + x^6 + x + 1 */
                b >>= 1;
            }
            return p;
        }

        static byte[] LVec = new byte[]
        {148, 32, 133, 16, 194, 192, 1, 251, 1, 192, 194, 16, 133, 32, 148, 1};

        static byte[] KuzR(byte[] input)
        {
            byte a_15 = 0;
            byte[] state = new byte[16];
            for (int i = 0; i <= 15; i++)
            {
                a_15 ^= KuzMulInGF(input[i], LVec[i]);
            }
            for (int i = 15; i > 0; i--)
            {
                state[i] = input[i - 1];
            }
            state[0] = a_15;
            return state;
        }

        static byte[] KuzL(byte[] input)
        {
            byte[] state = input;
            for (int i = 0; i < 16; i++)
            {
                state = KuzR(state);
            }
            return state;
        }

        static byte[] KuzRReverse(byte[] input)
        {
            byte a_15 = input[0];
            byte[] state = new byte[16];
            for (int i = 0; i < 15; i++)
            {
                state[i] = input[i + 1];
            }
            for (int i = 15; i >= 0; i--)
            {
                a_15 ^= KuzMulInGF(state[i], LVec[i]);
            }
            state[15] = a_15;
            return state;
        }

        static byte[] KuzLReverse(byte[] input)
        {
            byte[] state = input;
            for (int i = 0; i < 16; i++)
            {
                state = KuzRReverse(state);
            }
            return state;
        }

        #endregion

    }
}
