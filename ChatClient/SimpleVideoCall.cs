using AForge.Video;
using AForge.Video.DirectShow;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ChatClient
{
    public sealed class SimpleVideoCall : IDisposable
    {
        private const byte Magic = 0x02;
        private const byte FrameType = 0x01;
        private const byte CameraOffType = 0x00;
        private const int HeaderSize = 22;
        private const int MaxPayload = 1100;
        private const int MaxRelayJpeg = 96 * 1024;
        private const int MaxWidth = 480;
        private const int MaxHeight = 360;
        private const int TargetFpsMs = 33;
        private const long JpegQuality = 72L;

        private UdpClient _udpClient;
        private VideoCaptureDevice _camera;
        private IPEndPoint _remoteEndPoint;
        private volatile Action<byte[]> _relaySend;
        private GostVideoFrameCrypto _crypto;
        private readonly object _cryptoLock = new object();
        private readonly object _sendLock = new object();
        private long _frameSequence;
        private long _lastCompletedSequence;
        private long _remoteCutoff = -1;
        private int _lastRemoteTicks;
        private Timer _remoteIdle;
        private bool _sending;
        private DateTime _lastCaptureUtc;
        private int _encodeBusy;
        private int _localPreviewQueued;
        private int _remotePreviewQueued;
        private readonly Dictionary<long, FrameAssembly> _assemblies = new Dictionary<long, FrameAssembly>();
        private readonly Dispatcher _ui;

        public event Action<BitmapSource> RemoteFrameReceived;
        public event Action<BitmapSource> LocalFrameCaptured;
        public event Action RemoteCameraStopped;
        public event Action<string> StatusChanged;

        public SimpleVideoCall(Dispatcher uiDispatcher)
        {
            _ui = uiDispatcher ?? Dispatcher.CurrentDispatcher;
        }

        public int BindLocalPort(int preferredPort)
        {
            CloseUdp();
            for (int port = preferredPort; port < preferredPort + 30; port++)
            {
                try
                {
                    _udpClient = new UdpClient(port);
                    _ = ReceiveLoopAsync();
                    return port;
                }
                catch (SocketException)
                {
                }
            }

            _udpClient = new UdpClient(0);
            _ = ReceiveLoopAsync();
            return ((IPEndPoint)_udpClient.Client.LocalEndPoint).Port;
        }

        public void SetRemote(string ip, int port)
        {
            if (string.IsNullOrWhiteSpace(ip) || port <= 0)
                return;

            _relaySend = null;
            _remoteEndPoint = new IPEndPoint(IPAddress.Parse(ip), port);
        }

        public void UseServerRelay(Action<byte[]> send)
        {
            _remoteEndPoint = null;
            _relaySend = send;
        }

        public void IngestPacket(byte[] packet)
        {
            ProcessPacket(packet);
        }

        public void SetSessionKeys(byte[] sessionKey, byte[] iv, byte[] macKey)
        {
            lock (_cryptoLock)
            {
                _crypto?.Dispose();
                _crypto = new GostVideoFrameCrypto(sessionKey, iv, macKey);
            }
        }

        public void Start()
        {
            _sending = true;
            _lastCaptureUtc = DateTime.MinValue;
            EnsureCamera();
            if (_camera == null)
            {
                StatusChanged?.Invoke("Видео: камера не найдена");
                return;
            }

            if (!_camera.IsRunning)
            {
                _camera.NewFrame -= OnNewFrame;
                _camera.NewFrame += OnNewFrame;
                _camera.Start();
            }

            var size = _camera.VideoResolution != null ? _camera.VideoResolution.FrameSize : Size.Empty;
            string mode = size.Width > 0 ? size.Width + "×" + size.Height : "авто";
            StatusChanged?.Invoke("Видео: камера " + mode + ", до 480×360, ~30 кадр/с");
        }

        public void StopCapture()
        {
            bool wasSending = _sending;
            _sending = false;
            if (_camera != null)
            {
                _camera.NewFrame -= OnNewFrame;
                try { _camera.SignalToStop(); _camera.WaitForStop(); } catch { }
                _camera = null;
            }

            if (wasSending)
                SendCameraOff();
        }

        public void Stop()
        {
            StopCapture();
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

        private void EnsureCamera()
        {
            if (_camera != null)
                return;

            var devices = new FilterInfoCollection(FilterCategory.VideoInputDevice);
            if (devices.Count == 0)
                return;

            _camera = new VideoCaptureDevice(devices[0].MonikerString);
            VideoCapabilities mode = ChooseMode(_camera.VideoCapabilities);
            if (mode != null)
                _camera.VideoResolution = mode;
        }

        private static VideoCapabilities ChooseMode(VideoCapabilities[] modes)
        {
            if (modes == null || modes.Length == 0)
                return null;

            VideoCapabilities best = null;
            int bestScore = int.MaxValue;
            foreach (VideoCapabilities mode in modes)
            {
                if (mode == null || mode.FrameSize.Width < 160 || mode.FrameSize.Height < 120)
                    continue;

                int score = Math.Abs(mode.FrameSize.Width - MaxWidth) + Math.Abs(mode.FrameSize.Height - MaxHeight);
                if (mode.AverageFrameRate < 50)
                    score += 200;
                else if (mode.AverageFrameRate > 65)
                    score += 80;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = mode;
                }
            }

            return best ?? modes[0];
        }

        private void OnNewFrame(object sender, NewFrameEventArgs eventArgs)
        {
            if (!_sending || eventArgs.Frame == null)
                return;

            if ((DateTime.UtcNow - _lastCaptureUtc).TotalMilliseconds < TargetFpsMs)
                return;

            // Не копим очередь: если прошлый кадр ещё кодируется — пропускаем этот.
            if (Interlocked.CompareExchange(ref _encodeBusy, 1, 0) != 0)
                return;

            Bitmap snapshot;
            try
            {
                snapshot = (Bitmap)eventArgs.Frame.Clone();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _encodeBusy, 0);
                StatusChanged?.Invoke("Видео: ошибка захвата — " + ex.Message);
                return;
            }

            _lastCaptureUtc = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (snapshot)
                    using (Bitmap scaled = Fit(snapshot, MaxWidth, MaxHeight))
                    {
                        byte[] jpeg = EncodeJpeg(scaled, JpegQuality);
                        PostLocalPreview(jpeg);

                        if (_relaySend != null || (_remoteEndPoint != null && _udpClient != null))
                            SendFrame(jpeg);
                    }
                }
                catch (Exception ex)
                {
                    StatusChanged?.Invoke("Видео: ошибка захвата — " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _encodeBusy, 0);
                }
            });
        }

        private static void SaveJpeg(Bitmap bitmap, Stream stream)
        {
            ImageCodecInfo encoder = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].MimeType == "image/jpeg")
                {
                    encoder = codecs[i];
                    break;
                }
            }

            if (encoder == null)
            {
                bitmap.Save(stream, ImageFormat.Jpeg);
                return;
            }

            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                bitmap.Save(stream, encoder, parameters);
            }
        }

        private void SendCameraOff()
        {
            Action<byte[]> relay = _relaySend;
            if (relay == null && (_remoteEndPoint == null || _udpClient == null))
                return;

            long sequence = Interlocked.Increment(ref _frameSequence);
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
                    _udpClient?.Send(packet, packet.Length, _remoteEndPoint);
            }
        }

        private void SendFrame(byte[] jpeg)
        {
            if (!_sending)
                return;

            Action<byte[]> relay = _relaySend;
            if (relay != null && (jpeg.Length == 0 || jpeg.Length > MaxRelayJpeg))
                return;

            long sequence = Interlocked.Increment(ref _frameSequence);
            int limit = relay != null ? jpeg.Length : MaxPayload;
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
                    _udpClient?.Send(packet, packet.Length, _remoteEndPoint);
            }
        }

        private async Task ReceiveLoopAsync()
        {
            UdpClient client = _udpClient;
            while (client != null)
            {
                try
                {
                    UdpReceiveResult result = await client.ReceiveAsync().ConfigureAwait(false);
                    ProcessPacket(result.Buffer);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (_udpClient == null)
                        break;
                }
            }
        }

        private void ProcessPacket(byte[] packet)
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
            if (sequence <= _lastCompletedSequence || sequence <= _remoteCutoff)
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
                _lastCompletedSequence = sequence;
                DropStaleAssemblies(sequence);
            }

            lock (_cryptoLock)
            {
                if (_crypto == null || !_crypto.AcceptFrame(sequence))
                    return;
            }

            NoteRemoteFrame();
            PostRemotePreview(frame);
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

        private void DropStaleAssemblies(long completed)
        {
            var stale = new List<long>();
            foreach (long key in _assemblies.Keys)
            {
                if (key < completed)
                    stale.Add(key);
            }

            foreach (long key in stale)
                _assemblies.Remove(key);

            while (_assemblies.Count > 2)
            {
                long oldest = long.MaxValue;
                foreach (long key in _assemblies.Keys)
                {
                    if (key < oldest)
                        oldest = key;
                }

                if (oldest == long.MaxValue)
                    break;
                _assemblies.Remove(oldest);
            }
        }

        private void PostLocalPreview(byte[] jpeg)
        {
            if (Interlocked.CompareExchange(ref _localPreviewQueued, 1, 0) != 0)
                return;

            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    BitmapSource src = LoadJpeg(jpeg);
                    if (src != null)
                        LocalFrameCaptured?.Invoke(src);
                }
                finally
                {
                    Interlocked.Exchange(ref _localPreviewQueued, 0);
                }
            }));
        }

        private void PostRemotePreview(byte[] jpeg)
        {
            if (Interlocked.CompareExchange(ref _remotePreviewQueued, 1, 0) != 0)
                return;

            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    BitmapSource src = LoadJpeg(jpeg);
                    if (src != null)
                        RemoteFrameReceived?.Invoke(src);
                }
                finally
                {
                    Interlocked.Exchange(ref _remotePreviewQueued, 0);
                }
            }));
        }

        private static Bitmap Fit(Bitmap source, int maxWidth, int maxHeight)
        {
            double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
            if (scale > 1)
                scale = 1;
            int width = Math.Max(2, (int)Math.Round(source.Width * scale));
            int height = Math.Max(2, (int)Math.Round(source.Height * scale));
            if (width == source.Width && height == source.Height && source.PixelFormat == PixelFormat.Format24bppRgb)
                return (Bitmap)source.Clone();

            var dest = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(dest))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, 0, 0, width, height);
            }

            return dest;
        }

        private static byte[] EncodeJpeg(Bitmap bitmap, long quality)
        {
            ImageCodecInfo codec = null;
            foreach (ImageCodecInfo candidate in ImageCodecInfo.GetImageEncoders())
            {
                if (candidate.FormatID == ImageFormat.Jpeg.Guid)
                {
                    codec = candidate;
                    break;
                }
            }

            using (var stream = new MemoryStream())
            {
                if (codec == null)
                {
                    bitmap.Save(stream, ImageFormat.Jpeg);
                    return stream.ToArray();
                }

                using (var parameters = new EncoderParameters(1))
                {
                    parameters.Param[0] = new EncoderParameter(Encoder.Quality, quality);
                    bitmap.Save(stream, codec, parameters);
                }

                return stream.ToArray();
            }
        }

        private static byte[] VideoAad(long sequence, int fragmentIndex, int fragmentCount)
        {
            var aad = new byte[14];
            aad[0] = Magic;
            aad[1] = 0x01;
            Array.Copy(BitConverter.GetBytes(sequence), 0, aad, 2, 8);
            Array.Copy(BitConverter.GetBytes((ushort)fragmentIndex), 0, aad, 10, 2);
            Array.Copy(BitConverter.GetBytes((ushort)fragmentCount), 0, aad, 12, 2);
            return aad;
        }

        private static BitmapSource LoadJpeg(byte[] jpeg)
        {
            try
            {
                using (var stream = new MemoryStream(jpeg))
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
            }
            catch
            {
                return null;
            }
        }

        private void CloseUdp()
        {
            UdpClient client = _udpClient;
            _udpClient = null;
            try { client?.Close(); } catch { }
            try { client?.Dispose(); } catch { }
        }

        private sealed class FrameAssembly
        {
            private readonly byte[][] _fragments;
            private int _received;

            public FrameAssembly(int count)
            {
                _fragments = new byte[count][];
            }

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
                using (var ms = new MemoryStream())
                {
                    for (int i = 0; i < _fragments.Length; i++)
                        ms.Write(_fragments[i], 0, _fragments[i].Length);
                    return ms.ToArray();
                }
            }
        }
    }
}
