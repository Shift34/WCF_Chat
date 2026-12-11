using ChatClient.ProtocolSignal;
using System;

namespace ChatClient
{
    /// <summary>
    /// Кадры видео: Kuznechik-CTR и облегчённая имитовставка на Кузнечике.
    /// Имитовставка покрывает номер кадра, индекс фрагмента, число фрагментов и шифртекст.
    /// </summary>
    public sealed class GostVideoFrameCrypto : IDisposable
    {
        private readonly KuznechikStreaming _stream;
        private readonly ReplayWindow _frames = new ReplayWindow();
        private readonly KuznechikMediaMac _mac;

        public GostVideoFrameCrypto(byte[] sessionKey, byte[] iv, byte[] macKey)
        {
            if (sessionKey == null || sessionKey.Length != 32)
                throw new ArgumentException("Ключ Kuznechik должен быть 32 байта.", nameof(sessionKey));
            if (iv == null || iv.Length != 16)
                throw new ArgumentException("IV должен быть 16 байт.", nameof(iv));
            if (macKey == null || macKey.Length != 32)
                throw new ArgumentException("Ключ имитовставки должен быть 32 байта.", nameof(macKey));

            _mac = new KuznechikMediaMac(macKey);
            _stream = new KuznechikStreaming(sessionKey);
            _stream.InitSession(iv);
        }

        public void Protect(long sequence, byte[] buffer, int offset, int length)
        {
            _stream.XorPacket(buffer, offset, length, sequence);
        }

        public void Unprotect(long sequence, byte[] buffer, int offset, int length)
        {
            _stream.XorPacket(buffer, offset, length, sequence);
        }

        public bool AcceptFrame(long sequence)
        {
            if (sequence < 0)
                return false;
            return _frames.Accept((ulong)sequence);
        }

        public byte[] ComputeMac(long sequence, int fragmentIndex, int fragmentCount, byte[] payload, int offset, int length)
        {
            if (payload == null || offset < 0 || length < 0 || offset + length > payload.Length)
                return null;
            if (fragmentIndex < 0 || fragmentIndex > ushort.MaxValue || fragmentCount < 0 || fragmentCount > ushort.MaxValue)
                return null;

            var input = new byte[14 + length];
            input[0] = 0x02;
            input[1] = 0x01;
            Array.Copy(BitConverter.GetBytes(sequence), 0, input, 2, 8);
            Array.Copy(BitConverter.GetBytes((ushort)fragmentIndex), 0, input, 10, 2);
            Array.Copy(BitConverter.GetBytes((ushort)fragmentCount), 0, input, 12, 2);
            Array.Copy(payload, offset, input, 14, length);

            return _mac.Compute(input, 0, input.Length, 8);
        }

        public bool VerifyMac(long sequence, int fragmentIndex, int fragmentCount, byte[] payload, int offset, int length, byte[] tag)
        {
            if (tag == null || tag.Length != 8)
                return false;

            byte[] expected = ComputeMac(sequence, fragmentIndex, fragmentCount, payload, offset, length);
            return expected != null && GostR501113.FixedEquals(expected, tag);
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _mac?.Dispose();
        }
    }
}
