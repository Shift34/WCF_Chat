using ChatClient.ProtocolSignal;

namespace ChatCore
{
    public sealed class VoicePacketCrypto : IDisposable
    {
        private readonly KuznechikStreaming _stream;

        public VoicePacketCrypto(byte[] key, byte[] iv)
        {
            if (key == null || key.Length != 32)
                throw new ArgumentException("Ключ должен быть 32 байта.", nameof(key));
            if (iv == null || iv.Length != 16)
                throw new ArgumentException("IV должен быть 16 байт.", nameof(iv));

            _stream = new KuznechikStreaming(key);
            _stream.InitSession(iv);
        }

        public void XorPacket(byte[] data, int offset, int length, long packetNumber)
        {
            _stream.XorPacket(data, offset, length, packetNumber);
        }

        public void Dispose()
        {
            _stream?.Dispose();
        }
    }
}
