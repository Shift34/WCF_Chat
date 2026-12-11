using ChatClient.ProtocolSignal;
using NAudio.Wave;
using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ChatClient
{
    public class SimpleVoiceCall : IDisposable
    {
        private const int SampleRate = 16000;
        private const int BytesPerMillisecond = SampleRate * 2 / 1000;
        private const int MaxBufferMs = 180;
        private const int PrerollMs = 40;

        private UdpClient _udpClient;
        private WaveInEvent _microphone;
        private IWavePlayer _speaker;
        private BufferedWaveProvider _waveProvider;
        private VoicePacketCrypto _sendCrypto;
        private VoicePacketCrypto _receiveCrypto;
        private byte[] _macKey;
        private ChatHubClient _serviceClient;
        private readonly int _userId;
        private IPEndPoint _remoteEndPoint;
        private bool _isActive;
        private bool _playbackStarted;
        private bool _useMicrophone = true;
        private bool _captureMuted;
        private bool _encryptionEnabled = true;
        private long _packetCounter;
        private long _lastPlayedPacket = -1;
        private int _volumeTick;
        private int _peerVolumeTick;
        private bool _peerSelfMuted;
        private int _lastUdpReceiveTicks;
        private bool _udpPathAnnounced;
        private readonly object _playLock = new object();
        private bool _sameMachine;
        private readonly object _cryptoLock = new object();
        private readonly VoiceCleanup _cleanup = new VoiceCleanup();
        private readonly byte[] _captureCopy = new byte[SampleRate];

        public event Action<string> OnStatusChanged;
        public event Action<float> OnVolumeChanged;
        public event Action<float> OnPeerVolumeChanged;
        public event Action<bool> PeerSelfMutedChanged;

        public SimpleVoiceCall(ChatHubClient serviceClient, int userId)
        {
            _serviceClient = serviceClient;
            _userId = userId;

            var format = new WaveFormat(SampleRate, 16, 1);

            _microphone = new WaveInEvent
            {
                WaveFormat = format,
                BufferMilliseconds = 20,
                NumberOfBuffers = 3
            };
            _microphone.DataAvailable += OnMicrophoneData;

            _waveProvider = new BufferedWaveProvider(format)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true,
                BufferLength = MaxBufferMs * BytesPerMillisecond * 2
            };

            var waveOut = new WaveOutEvent
            {
                DesiredLatency = 80,
                NumberOfBuffers = 3
            };
            waveOut.Init(_waveProvider);
            _speaker = waveOut;
        }

        public void SetMicrophoneEnabled(bool enabled)
        {
            _useMicrophone = enabled;
        }

        public void SetEncryptionEnabled(bool enabled)
        {
            _encryptionEnabled = enabled;
        }

        public void SetEncryptionKey(byte[] sessionKey, byte[] iv)
        {
            lock (_cryptoLock)
            {
                _sendCrypto?.Dispose();
                _receiveCrypto?.Dispose();
                _sendCrypto = new VoicePacketCrypto(sessionKey, iv);
                _receiveCrypto = new VoicePacketCrypto(sessionKey, iv);
                _macKey = MediaAuthenticator.VoiceMacKey(sessionKey, iv);
            }
        }

        public int BindLocalPort(int preferredPort)
        {
            CloseUdp();
            for (int port = preferredPort; port < preferredPort + 30; port++)
            {
                try
                {
                    _udpClient = CreateUdp(port);
                    _ = ReceiveUdpAsync();
                    return port;
                }
                catch (SocketException)
                {
                }
            }

            _udpClient = CreateUdp(0);
            _ = ReceiveUdpAsync();
            return ((IPEndPoint)_udpClient.Client.LocalEndPoint).Port;
        }

        public void SetRemote(string ip, int port)
        {
            if (string.IsNullOrWhiteSpace(ip) || port <= 0)
                return;

            IPAddress address = IPAddress.Parse(ip);
            _sameMachine = IsThisMachine(address);
            if (_sameMachine)
                address = IPAddress.Loopback;

            _remoteEndPoint = new IPEndPoint(address, port);
            PunchHole();
        }

        public void BeginLocalAudio()
        {
            if (_isActive)
                return;

            _isActive = true;
            _waveProvider.ClearBuffer();
            _playbackStarted = false;
            _lastPlayedPacket = -1;
            _cleanup.Reset();
            if (_useMicrophone)
                _microphone.StartRecording();
        }

        public Task StartCall(string remoteIP, int port)
        {
            SetRemote(remoteIP, port);
            BeginLocalAudio();
            return Task.CompletedTask;
        }

        public Task AcceptCall(int listenPort)
        {
            BeginLocalAudio();
            return Task.CompletedTask;
        }

        public void ReceiveVoice(byte[] data)
        {
            PlayPacket(data);
        }

        public void SetMute(bool mute)
        {
            _captureMuted = mute;
            if (!mute)
                _cleanup.ResetCaptureGate();
        }

        public void SetSpeakerVolume(float volume)
        {
            volume = Math.Max(0, Math.Min(1, volume));
            if (_speaker is WaveOutEvent waveOut)
                waveOut.Volume = volume;
        }

        public void HangUp()
        {
            _isActive = false;
            _playbackStarted = false;
            _udpPathAnnounced = false;
            try { _microphone?.StopRecording(); } catch { }
            try { _speaker?.Stop(); } catch { }
            try { _waveProvider?.ClearBuffer(); } catch { }
            CloseUdp();
        }

        public void Dispose()
        {
            HangUp();
            _microphone?.Dispose();
