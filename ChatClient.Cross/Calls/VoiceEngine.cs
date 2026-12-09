using ChatClient.ProtocolSignal;
using ChatCore;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ChatClient.Cross
{
    public sealed class VoiceEngine : IDisposable
    {
        private const int SampleRate = 16000;
        private const int BytesPerMillisecond = SampleRate * 2 / 1000;
        private const int MaxBufferMs = 120;
        private const int PrerollMs = 40;

        private readonly ICallDevices _devices;
        private readonly Action<byte[]> _relay;
        private readonly VoiceCleanup _cleanup = new VoiceCleanup();
        private readonly object _cryptoLock = new object();
        private UdpClient _udp;
        private IPEndPoint _remote;
        private ChatCore.VoicePacketCrypto _sendCrypto;
        private ChatCore.VoicePacketCrypto _receiveCrypto;
        private byte[] _macKey;
        private bool _active;
        private bool _playbackStarted;
        private bool _muted;
        private bool _udpAnnounced;
        private bool _sameMachine;
        private long _packetCounter;
        private long _lastPlayed = -1;
        private int _volumeTick;
        private int _lastUdpTicks;

        public event Action<string> StatusChanged;
        public event Action<float> VolumeChanged;

        public VoiceEngine(ICallDevices devices, Action<byte[]> relay)
        {
            _devices = devices;
            _relay = relay;
        }

        public int Bind(int preferredPort)
        {
            CloseUdp();
            for (int port = preferredPort; port < preferredPort + 30; port++)
            {
                try
                {
                    _udp = CreateUdp(port);
                    _ = ReceiveAsync();
                    return port;
                }
                catch (SocketException)
                {
                }
            }

            _udp = CreateUdp(0);
            _ = ReceiveAsync();
            return ((IPEndPoint)_udp.Client.LocalEndPoint).Port;
        }

        public void SetKeys(byte[] key, byte[] iv)
        {
            lock (_cryptoLock)
            {
                _sendCrypto?.Dispose();
                _receiveCrypto?.Dispose();
                _sendCrypto = new ChatCore.VoicePacketCrypto(key, iv);
                _receiveCrypto = new ChatCore.VoicePacketCrypto(key, iv);
                _macKey = MediaAuthenticator.VoiceMacKey(key, iv);
            }
        }

        public void SetRemote(string ip, int port)
        {
            if (string.IsNullOrWhiteSpace(ip) || port <= 0)
                return;

            IPAddress address = IPAddress.Parse(ip);
            _sameMachine = IsThisMachine(address);
            if (_sameMachine)
                address = IPAddress.Loopback;

            _remote = new IPEndPoint(address, port);
            Punch();
        }

        public void BeginLocalAudio()
        {
            if (_active)
                return;

            _active = true;
            _devices.ClearPlayback();
            _playbackStarted = false;
            _lastPlayed = -1;
            _cleanup.Reset();
            _devices.PreparePlayback();
            _devices.StartCapture(OnMicrophone);
        }

        public void SetMute(bool mute)
        {
            _muted = mute;
            if (!mute)
                _cleanup.ResetCaptureGate();
        }

        public void SetVolume(float volume)
        {
            _devices.SetVolume(Math.Clamp(volume, 0f, 1f));
        }

        public void PlayRelay(byte[] data)
        {
            if (_udpAnnounced || data == null)
                return;
            if (unchecked(Environment.TickCount - _lastUdpTicks) < 400)
                return;

            PlayPacket(data);
        }

        public void HangUp()
        {
            _active = false;
            _playbackStarted = false;
            _udpAnnounced = false;
            try { _devices.StopCapture(); } catch { }
            try { _devices.StopPlayback(); } catch { }
            try { _devices.ClearPlayback(); } catch { }
            CloseUdp();
        }

        public void Dispose()
        {
            HangUp();
            lock (_cryptoLock)
            {
                _sendCrypto?.Dispose();
                _receiveCrypto?.Dispose();
                _sendCrypto = null;
                _receiveCrypto = null;
                _macKey = null;
            }
        }

        private void OnMicrophone(byte[] buffer, int length)
        {
            if (!_active || length <= 0 || (length & 1) != 0)
                return;

            if (_muted)
            {
                if ((_volumeTick++ & 3) == 0)
                    VolumeChanged?.Invoke(0);
                return;
            }

            try
            {
                lock (_cryptoLock)
                {
                    if (_sendCrypto == null)
                        return;
                }

                byte[] clean = new byte[length];
                Buffer.BlockCopy(buffer, 0, clean, 0, length);
                _cleanup.ProcessCapture(clean, length, _sameMachine);

                if ((_volumeTick++ & 3) == 0)
                    VolumeChanged?.Invoke(Peak(clean, length));

                long packetNumber = Interlocked.Increment(ref _packetCounter) - 1;
                byte[] packet = new byte[length + 10 + MediaAuthenticator.TagSize];
                packet[0] = 0x01;
                packet[1] = MediaAuthenticator.VoiceAuthenticated;
                Array.Copy(BitConverter.GetBytes(packetNumber), 0, packet, 2, 8);
                Array.Copy(clean, 0, packet, 10, length);

                byte[] macKey;
                lock (_cryptoLock)
                {
                    if (_sendCrypto == null || _macKey == null)
                        return;
                    _sendCrypto.XorPacket(packet, 10, length, packetNumber);
                    macKey = _macKey;
                }

                byte[] tag = MediaAuthenticator.Tag(macKey, packet, 0, length + 10);
                Buffer.BlockCopy(tag, 0, packet, length + 10, tag.Length);

                if (_udp != null && _remote != null)
                    _udp.Send(packet, packet.Length, _remote);

                if (!_udpAnnounced)
                    _relay?.Invoke(packet);
            }
            catch
            {
            }
        }

        private async Task ReceiveAsync()
        {
            UdpClient client = _udp;
            while (client != null && ReferenceEquals(client, _udp))
            {
                try
                {
                    UdpReceiveResult result = await client.ReceiveAsync().ConfigureAwait(false);
                    if (result.Buffer == null || result.Buffer.Length < 12)
                        continue;

                    if (_remote == null)
                        _remote = result.RemoteEndPoint;

                    _lastUdpTicks = Environment.TickCount;
                    if (!_udpAnnounced)
                    {
                        _udpAnnounced = true;
                        StatusChanged?.Invoke("Голос: прямой UDP");
                    }

                    PlayPacket(result.Buffer);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_udp == null)
                        break;
                }
                catch
                {
                    if (_udp == null)
                        break;
                }
            }
        }

        private void PlayPacket(byte[] packet)
        {
            if (packet == null || packet.Length < 12 || packet[0] != 0x01)
                return;

            try
            {
                if (packet[1] != MediaAuthenticator.VoiceAuthenticated || packet.Length < 10 + MediaAuthenticator.TagSize)
                    return;

                long packetNumber = BitConverter.ToInt64(packet, 2);
                int payloadLength = packet.Length - 10 - MediaAuthenticator.TagSize;
                if (payloadLength <= 0 || (payloadLength & 1) != 0)
                    return;

                byte[] macKey;
                lock (_cryptoLock)
                    macKey = _macKey;
                if (macKey == null || !MediaAuthenticator.Verify(macKey, packet, 0, 10 + payloadLength, packet, 10 + payloadLength))
                    return;
                if (packetNumber <= _lastPlayed)
                    return;

                byte[] audio = new byte[payloadLength];
                Array.Copy(packet, 10, audio, 0, payloadLength);

                lock (_cryptoLock)
                {
                    if (_receiveCrypto == null)
                        return;
                    _receiveCrypto.XorPacket(audio, 0, audio.Length, packetNumber);
                }

                if (_lastPlayed >= 0 && packetNumber > _lastPlayed + 1)
                    FillGap(packetNumber - _lastPlayed - 1, payloadLength);

                _lastPlayed = packetNumber;
                _cleanup.ProcessPlayback(audio, audio.Length, _sameMachine);

                if (_devices.BufferedBytes > MaxBufferMs * BytesPerMillisecond)
                    return;

                _devices.AddSamples(audio, audio.Length);
                if (!_playbackStarted && _devices.BufferedBytes >= PrerollMs * BytesPerMillisecond)
                {
                    _devices.Play();
                    _playbackStarted = true;
                }
            }
            catch
            {
            }
        }

        private void FillGap(long missingPackets, int frameBytes)
        {
            int packets = (int)Math.Min(missingPackets, 4);
            if (packets <= 0 || frameBytes <= 0)
                return;

            int bytes = packets * frameBytes;
            int room = MaxBufferMs * BytesPerMillisecond - _devices.BufferedBytes;
            if (room <= 0)
                return;

            bytes = Math.Min(bytes, room) & ~1;
            if (bytes > 0)
                _devices.AddSamples(new byte[bytes], bytes);
        }

        private void Punch()
        {
            if (_udp == null || _remote == null)
                return;

            try { _udp.Send(new byte[] { 0x00 }, 1, _remote); } catch { }
        }

        private void CloseUdp()
        {
            UdpClient client = _udp;
            _udp = null;
            try { client?.Close(); } catch { }
            try { client?.Dispose(); } catch { }
        }

        private static UdpClient CreateUdp(int port)
        {
            var client = port == 0 ? new UdpClient(0) : new UdpClient(port);
            client.Client.SendBufferSize = 65536;
            client.Client.ReceiveBufferSize = 65536;
            return client;
        }

        private static float Peak(byte[] buffer, int length)
        {
            float max = 0;
            for (int i = 0; i + 1 < length; i += 32)
            {
                float level = Math.Abs(BitConverter.ToInt16(buffer, i)) / 32768f;
                if (level > max)
                    max = level;
            }

            return max;
        }

        private static bool IsThisMachine(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
                return true;

            try
            {
                foreach (NetworkInterface network in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (UnicastIPAddressInformation unicast in network.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.Equals(address))
                            return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private sealed class VoiceCleanup
        {
            private const float DcR = 0.996f;
            private const float EnvAttack = 0.40f;
            private const float EnvRelease = 0.12f;
            private const float GateOpen = 0.032f;
            private const float GateClose = 0.016f;
            private const float GainAttack = 0.22f;
            private const float GainRelease = 0.05f;
            private const float PlayDecay = 0.86f;

            private float _capX;
            private float _capY;
            private float _playX;
            private float _playY;
            private float _env;
            private float _gain;
            private float _playbackEnv;
            private bool _open;
            private readonly object _lock = new object();

            public void Reset()
            {
                lock (_lock)
                {
                    _capX = _capY = _playX = _playY = _env = _gain = _playbackEnv = 0;
                    _open = false;
                }
            }

            public void ResetCaptureGate()
            {
                lock (_lock)
                {
                    _env = 0;
                    _gain = 1f;
                    _open = true;
                }
            }

            public void ProcessCapture(byte[] buffer, int length, bool sameMachine)
            {
                lock (_lock)
                {
                    float extra = _playbackEnv * (sameMachine ? 1.15f : 0.55f);
                    if (sameMachine)
                        extra += 0.018f;

                    float openAt = GateOpen + extra;
                    float closeAt = Math.Max(GateClose, openAt * 0.5f);
                    float peak = 0f;

                    for (int i = 0; i + 1 < length; i += 2)
                    {
                        float x = BitConverter.ToInt16(buffer, i) / 32768f;
                        float y = DcR * (_capY + x - _capX);
                        _capX = x;
                        _capY = y;
                        float a = Math.Abs(y);
                        if (a > peak)
                            peak = a;

                        float target = _open ? 1f : 0f;
                        float speed = target > _gain ? GainAttack : GainRelease;
                        _gain += (target - _gain) * speed;
                        y = SoftLimit(y * _gain);
                        WriteSample(buffer, i, y);
                    }

                    if (peak > _env)
                        _env += (peak - _env) * EnvAttack;
                    else
                        _env += (peak - _env) * EnvRelease;

                    if (_open)
                    {
                        if (_env < closeAt)
                            _open = false;
                    }
                    else if (_env > openAt)
                    {
                        _open = true;
                    }

                    _playbackEnv *= PlayDecay;
                }
            }

            public void ProcessPlayback(byte[] buffer, int length, bool sameMachine)
            {
                lock (_lock)
                {
                    float peak = 0f;
                    float duck = sameMachine ? 0.82f : 1f;
                    for (int i = 0; i + 1 < length; i += 2)
                    {
                        float x = BitConverter.ToInt16(buffer, i) / 32768f;
                        float y = DcR * (_playY + x - _playX);
                        _playX = x;
                        _playY = y;
                        y = SoftLimit(y * duck);
                        float a = Math.Abs(y);
                        if (a > peak)
                            peak = a;
                        WriteSample(buffer, i, y);
                    }

                    if (peak > _playbackEnv)
                        _playbackEnv = peak;
                    else
                        _playbackEnv = Math.Max(peak, _playbackEnv * PlayDecay);
                }
            }

            private static float SoftLimit(float x)
            {
                const float t = 0.88f;
                float a = Math.Abs(x);
                if (a <= t)
                    return x;

                float sign = x < 0 ? -1f : 1f;
                return sign * (t + (1f - t) * (a - t) / (a - t + 0.35f));
            }

            private static void WriteSample(byte[] buffer, int offset, float sample)
            {
                sample = Math.Clamp(sample, -1f, 1f);
                short value = (short)(sample * 32767f);
                buffer[offset] = (byte)value;
                buffer[offset + 1] = (byte)(value >> 8);
            }
        }
    }
}
