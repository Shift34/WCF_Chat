using ChatClient;
using System.Net;
using System.Net.Sockets;

namespace ChatClient.Cross
{
    public sealed class VideoEngine : IDisposable
    {
        private const byte Magic = 0x02;
        private const byte FrameType = 0x01;
        private const byte CameraOffType = 0x00;
        private const int HeaderSize = 22;
        private const int MaxPayload = 1100;
        private const int MaxRelayJpeg = 96 * 1024;
        private const int SendIntervalMs = 33;
        private const int UiIntervalMs = 33;

        private readonly ICallDevices _devices;
        private readonly object _cryptoLock = new object();
        private readonly object _sendLock = new object();
        private readonly Dictionary<long, FrameAssembly> _assemblies = new Dictionary<long, FrameAssembly>();
        private UdpClient _udp;
        private IPEndPoint _remote;
        private volatile Action<byte[]> _relay;
        private GostVideoFrameCrypto _crypto;
        private long _sequence;
        private long _remoteCutoff = -1;
        private int _lastRemoteTicks;
        private Timer _remoteIdle;
        private bool _active;
        private int _lastSendTicks;
        private int _sendBusy;
        private int _uiLocalTicks;
        private int _uiRemoteTicks;

        public event Action<byte[]> LocalJpeg;
        public event Action<byte[]> RemoteJpeg;
        public event Action RemoteCameraStopped;
        public event Action<string> StatusChanged;

        public VideoEngine(ICallDevices devices)
        {
            _devices = devices;
        }

        public int Bind(int preferredPort)
        {
            CloseUdp();
            for (int port = preferredPort; port < preferredPort + 30; port++)
            {
                try
                {
                    _udp = new UdpClient(port);
                    _ = ReceiveAsync();
                    return port;
                }
                catch (SocketException)
                {
                }
            }

            _udp = new UdpClient(0);
            _ = ReceiveAsync();
            return ((IPEndPoint)_udp.Client.LocalEndPoint).Port;
        }

        public void SetRemote(string ip, int port)
        {
            if (string.IsNullOrWhiteSpace(ip) || port <= 0)
                return;

            _relay = null;
            _remote = new IPEndPoint(IPAddress.Parse(ip), port);
        }

        public void UseServerRelay(Action<byte[]> send)
        {
            _remote = null;
            _relay = send;
        }

        public void Ingest(byte[] packet) => Process(packet);

        public void SetKeys(byte[] key, byte[] iv, byte[] macKey)
        {
            lock (_cryptoLock)
            {
                _crypto?.Dispose();
                _crypto = new GostVideoFrameCrypto(key, iv, macKey);
            }
        }

        public void Start()
        {
            if (_active)
                return;

            _active = true;
            _devices.StartCamera(OnCamera);
            StatusChanged?.Invoke("Видео: камера включена (Кузнечик-CTR)");
        }

        public void Stop()
        {
            bool wasSending = _active;
            _active = false;
            try { _devices.StopCamera(); } catch { }
            if (wasSending)
                SendCameraOff();
            lock (_assemblies)
                _assemblies.Clear();
        }

        public void Dispose()
        {
            Stop();
            Timer idle = _remoteIdle;
            _remoteIdle = null;
            try { idle?.Dispose(); } catch { }
            CloseUdp();
            lock (_cryptoLock)
            {
                _crypto?.Dispose();
                _crypto = null;
            }
        }

        private void OnCamera(byte[] jpeg)
        {
            if (!_active || jpeg == null || jpeg.Length == 0)
                return;

            if (unchecked(Environment.TickCount - _lastSendTicks) < SendIntervalMs)
                return;

            if (Interlocked.CompareExchange(ref _sendBusy, 1, 0) != 0)
                return;

            _lastSendTicks = Environment.TickCount;
            byte[] frame = jpeg;
            if (unchecked(Environment.TickCount - _uiLocalTicks) >= UiIntervalMs)
            {
                _uiLocalTicks = Environment.TickCount;
                LocalJpeg?.Invoke(frame);
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_active)
                        SendFrame(frame);
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _sendBusy, 0);
                }
            });
        }

        private void SendCameraOff()
        {
            Action<byte[]> relay = _relay;
            if (relay == null && (_remote == null || _udp == null))
                return;

            long sequence = Interlocked.Increment(ref _sequence);
            byte[] empty = Array.Empty<byte>();
            byte[] mac;
            lock (_cryptoLock)
            {
                if (_crypto == null)
                    return;
                mac = _crypto.ComputeMac(sequence, 0, 1, empty, 0, 0);
            }

            if (mac == null)
                return;

            byte[] packet = new byte[HeaderSize];
            packet[0] = Magic;
            packet[1] = CameraOffType;
            Array.Copy(BitConverter.GetBytes(sequence), 0, packet, 2, 8);
            Array.Copy(BitConverter.GetBytes((ushort)1), 0, packet, 12, 2);
            Array.Copy(mac, 0, packet, 14, 8);

            for (int i = 0; i < 3; i++)
            {
                if (relay != null)
                {
                    relay(packet);
                    continue;
                }

                lock (_sendLock)
                    _udp?.Send(packet, packet.Length, _remote);
            }
        }

        private void SendFrame(byte[] jpeg)
        {
            if (!_active)
                return;

            Action<byte[]> relay = _relay;
            if (relay == null && (_remote == null || _udp == null))
                return;
            if (relay != null && jpeg.Length > MaxRelayJpeg)
                return;

            long sequence = Interlocked.Increment(ref _sequence);
            int limit = relay != null ? Math.Max(jpeg.Length, 1) : MaxPayload;
            int fragmentCount = (jpeg.Length + limit - 1) / limit;
            for (int i = 0; i < fragmentCount; i++)
            {
                int offset = i * limit;
                int length = Math.Min(limit, jpeg.Length - offset);
                byte[] payload = new byte[length];
                Array.Copy(jpeg, offset, payload, 0, length);

                byte[] mac;
                lock (_cryptoLock)
                {
                    if (_crypto == null)
                        return;
                    _crypto.Protect(sequence, payload, 0, payload.Length);
                    mac = _crypto.ComputeMac(sequence, i, fragmentCount, payload, 0, payload.Length);
                }

                byte[] packet = new byte[HeaderSize + length];
                packet[0] = Magic;
                packet[1] = FrameType;
                Array.Copy(BitConverter.GetBytes(sequence), 0, packet, 2, 8);
                Array.Copy(BitConverter.GetBytes((ushort)i), 0, packet, 10, 2);
                Array.Copy(BitConverter.GetBytes((ushort)fragmentCount), 0, packet, 12, 2);
                Array.Copy(mac, 0, packet, 14, 8);
                Array.Copy(payload, 0, packet, HeaderSize, length);

                if (relay != null)
                {
                    relay(packet);
                    continue;
                }

                lock (_sendLock)
                    _udp?.Send(packet, packet.Length, _remote);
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
                    Process(result.Buffer);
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
            }
        }

        private void Process(byte[] packet)
        {
            if (packet == null || packet.Length < HeaderSize || packet[0] != Magic)
                return;

            if (packet[1] == CameraOffType)
            {
                HandleCameraOff(packet);
                return;
            }

            if (packet[1] != FrameType)
                return;

            long sequence = BitConverter.ToInt64(packet, 2);
            int fragmentIndex = BitConverter.ToUInt16(packet, 10);
            int fragmentCount = BitConverter.ToUInt16(packet, 12);
            if (fragmentCount <= 0 || fragmentIndex >= fragmentCount)
                return;

            if (sequence <= _remoteCutoff)
                return;

            int payloadLength = packet.Length - HeaderSize;
            if (payloadLength <= 0)
                return;

            byte[] mac = new byte[8];
            Array.Copy(packet, 14, mac, 0, 8);
            byte[] payload = new byte[payloadLength];
            Array.Copy(packet, HeaderSize, payload, 0, payloadLength);

            lock (_cryptoLock)
            {
                if (_crypto == null || !_crypto.VerifyMac(sequence, fragmentIndex, fragmentCount, payload, 0, payload.Length, mac))
                    return;
                _crypto.Unprotect(sequence, payload, 0, payload.Length);
            }

            byte[] frame;
            lock (_assemblies)
            {
                if (!_assemblies.TryGetValue(sequence, out FrameAssembly assembly))
                {
                    assembly = new FrameAssembly(fragmentCount);
                    _assemblies[sequence] = assembly;
                }

                assembly.SetFragment(fragmentIndex, payload);
                if (!assembly.IsComplete)
                    return;

                frame = assembly.Build();
                _assemblies.Remove(sequence);
                if (_assemblies.Count > 8)
                {
                    foreach (long key in _assemblies.Keys.Take(_assemblies.Count - 8).ToArray())
                        _assemblies.Remove(key);
                }
            }

            lock (_cryptoLock)
            {
                if (_crypto == null || !_crypto.AcceptFrame(sequence))
                    return;
            }

            NoteRemoteFrame();
            if (unchecked(Environment.TickCount - _uiRemoteTicks) < UiIntervalMs)
                return;

            _uiRemoteTicks = Environment.TickCount;
            RemoteJpeg?.Invoke(frame);
        }

        private void HandleCameraOff(byte[] packet)
        {
            long sequence = BitConverter.ToInt64(packet, 2);
            int fragmentIndex = BitConverter.ToUInt16(packet, 10);
            int fragmentCount = BitConverter.ToUInt16(packet, 12);
            if (fragmentCount != 1 || fragmentIndex != 0 || packet.Length != HeaderSize)
                return;

            byte[] mac = new byte[8];
            Array.Copy(packet, 14, mac, 0, 8);
            byte[] empty = Array.Empty<byte>();
            lock (_cryptoLock)
            {
                if (_crypto == null || !_crypto.VerifyMac(sequence, 0, 1, empty, 0, 0, mac))
                    return;
                if (!_crypto.AcceptFrame(sequence))
                    return;
            }

            if (sequence <= _remoteCutoff)
                return;

            _remoteCutoff = sequence;
            _lastRemoteTicks = 0;
            RemoteCameraStopped?.Invoke();
        }

        private void NoteRemoteFrame()
        {
            _lastRemoteTicks = Environment.TickCount;
            if (_remoteIdle != null)
                return;

            var timer = new Timer(_ => CheckRemoteIdle(), null, 400, 400);
            if (Interlocked.CompareExchange(ref _remoteIdle, timer, null) != null)
                timer.Dispose();
        }

        private void CheckRemoteIdle()
        {
            int last = _lastRemoteTicks;
            if (last == 0 || unchecked(Environment.TickCount - last) < 1200)
                return;

            if (Interlocked.CompareExchange(ref _lastRemoteTicks, 0, last) != last)
                return;

            RemoteCameraStopped?.Invoke();
        }

        private void CloseUdp()
        {
            UdpClient client = _udp;
            _udp = null;
            try { client?.Close(); } catch { }
            try { client?.Dispose(); } catch { }
        }

        private sealed class FrameAssembly
        {
            private readonly byte[][] _fragments;
            private int _received;

            public FrameAssembly(int count) => _fragments = new byte[count][];
            public bool IsComplete => _received >= _fragments.Length;

            public void SetFragment(int index, byte[] data)
            {
                if (index < 0 || index >= _fragments.Length || _fragments[index] != null)
                    return;

                _fragments[index] = data;
                _received++;
            }

            public byte[] Build()
            {
                using var stream = new MemoryStream();
                for (int i = 0; i < _fragments.Length; i++)
                    stream.Write(_fragments[i], 0, _fragments[i].Length);
                return stream.ToArray();
            }
        }
    }
}
