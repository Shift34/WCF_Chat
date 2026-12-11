using ChatClient;
using ChatClient.Protocol_Signal;
using ChatClient.ProtocolSignal;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ChatCore
{
    public enum ChatPhase
    {
        Offline,
        Ready,
        Searching,
        InChat,
        PeerLeft
    }

    public sealed class ChatLine
    {
        public string Text { get; init; }
        public bool IsOwn { get; init; }
        public bool IsSystem { get; init; }
    }

    public sealed class ChatSession : IAsyncDisposable
    {
        private readonly PortableEcdh _ecdh = new PortableEcdh();
        private readonly GostSignature _signature = IdentityStore.LoadOrCreate();
        private ChatHubClient _hub;
        private DirectPeerLink _direct;
        private CancellationTokenSource _directCts;
        private Kuznechik _cipher;
        private byte[] _sharedSecret;
        private byte[] _aesKey;
        private byte[] _hmacKey;
        private byte[] _peerEph;
        private byte[] _peerIdentity;
        private SessionEstablishment _session;
        private bool _sessionReady;
        private ulong _sendSeq;
        private readonly ReplayWindow _chatReplay = new ReplayWindow();
        private readonly ReplayWindow _controlReplay = new ReplayWindow();
        private int _userId = -1;
        private int _peerId = -1;
        private string _pendingHost;
        private int _pendingPort;
        private bool _connectInProgress;
        private bool _directAnnounced;
        private int _listenPort;
        private string _hubUrl = string.Empty;

        public bool CanSend { get; private set; }
        public string Status { get; private set; } = "Не подключено";
        public ChatPhase Phase { get; private set; } = ChatPhase.Offline;
        public bool HasCipher => _cipher != null && _aesKey != null;
        public bool IsDirectConnected => _direct?.IsConnected == true;
        public bool CanRelay => _hub?.IsConnected == true && _userId >= 0;
        public string LocalAddress => AdvertiseAddress();

        public event Action<string> StatusChanged;
        public event Action<ChatLine> LineAdded;
        public event Action PhaseChanged;
        public event Action<string, int> IncomingCall;
        public event Action<bool, string, int> CallAnswered;
        public event Action CallEnded;
        public event Action<byte[], byte[]> VoiceKeysReceived;
        public event Action<byte[]> VoicePacketReceived;
        public event Action<string, int> VideoInvited;
        public event Action<bool, string, int> VideoAccepted;
        public event Action<byte[]> VideoKeysArrived;
        public event Action<byte[]> VideoRelayKeys;
        public event Action VideoRelayInvite;
        public event Action<bool> VideoRelayAccept;
        public event Action<byte[]> VideoRelayFrame;
        public event Action<bool> DirectStateChanged;

        private readonly Queue<byte[]> _videoControlQueue = new Queue<byte[]>();
        private readonly object _videoQueueLock = new object();
        private byte[] _latestVideoFrame;
        private int _videoPumping;
        private const byte VideoTunnelMagic = 0x71;
        private const byte VideoTunnelKeys = 1;
        private const byte VideoTunnelInvite = 2;
        private const byte VideoTunnelAccept = 3;
        private const byte VideoTunnelFrame = 4;

        public async Task ConnectAsync(string hubUrl)
        {
            await DisposeHubAsync();
            _hubUrl = hubUrl ?? string.Empty;
            _hub = new ChatHubClient(hubUrl);
            _hub.GetConnectionAndPublicKey += OnPeerKeys;
            _hub.CompareHMAC += OnCompareHmac;
            _hub.SessionConfirm += OnSessionConfirm;
            _hub.LeftChat += OnPeerLeft;
            _hub.MessageNotification += text => Add(new ChatLine { Text = text, IsSystem = true });
            _hub.MessageCallBackSigned += OnSignedMessage;
            _hub.EstablishDirectLink += (host, port) =>
            {
                _pendingHost = host;
                _pendingPort = port;
                _ = ConnectDirectAsync();
            };
            _hub.IncomingCall += (_, ip, port) => IncomingCall?.Invoke(ip, port);
            _hub.CallAnswered += (_, accept, ip, port) => CallAnswered?.Invoke(accept, ip, port);
            _hub.CallEnded += _ => CallEnded?.Invoke();
            _hub.ReceiveVoice += (_, data) =>
            {
                if (TryDispatchVideoTunnel(data))
                    return;
                VoicePacketReceived?.Invoke(data);
            };
            _hub.ReceiveVoiceKeys += (_, key, iv) => VoiceKeysReceived?.Invoke(key, iv);

            await _hub.StartAsync();
            _userId = await _hub.CreateUserAsync(_ecdh.PublicBlob, _signature.GetPublicKey());
            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task CancelSearchAsync()
        {
            if (_hub != null && _userId >= 0)
                await _hub.RemoveUserSearchAsync(_userId);

            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task FindAsync()
        {
            if (_hub == null || _userId < 0)
                return;

            CanSend = false;
            SetPhase(ChatPhase.Searching);
            SetStatus("Ищем собеседника…");
            await _hub.ConnectAsync(_userId);
        }

        public async Task LeaveAsync()
        {
            CanSend = false;
            try
            {
                if (_hub != null && _userId >= 0)
                    await _hub.DisconnectAsync(_userId);
            }
            catch
            {
            }

            TearDownDirect();
            ResetCrypto();
            _peerId = -1;
            SetPhase(ChatPhase.Ready);
            SetStatus("Готов к поиску");
        }

        public async Task SendAsync(string text)
        {
            if (!CanSend || _cipher == null || string.IsNullOrWhiteSpace(text))
                return;

            byte[] plain = Encoding.UTF8.GetBytes(text.Trim());
            byte[] signature = _signature.Sign(plain);
            ulong seq = _sendSeq++;
            byte[] body = SessionCrypto.Protect(_cipher, _aesKey, _hmacKey, seq, SessionContentType.Chat, plain, out byte[] hmac);

            if (_direct?.IsConnected == true)
                _direct.SendSignedMessage(hmac, body, signature);
            else if (_hub != null)
                await _hub.SendSignedMessageAsync(hmac, body, signature, _userId);

            Add(new ChatLine { Text = text.Trim(), IsOwn = true });
        }

        public async ValueTask DisposeAsync()
        {
            await LeaveAsync();
            await DisposeHubAsync();
        }

        private void OnPeerKeys(byte[] publicKey, byte[] signPublicKey)
        {
            if (publicKey == null || signPublicKey == null)
            {
                SetStatus("Ищем собеседника…");
                return;
            }

            ResetCrypto();
            _peerEph = publicKey;
            _peerIdentity = signPublicKey;
            _signature.SetPeerKey(signPublicKey);
            _session = new SessionEstablishment();
            byte[] offer = _session.CreateOffer(
                _signature,
                _signature.GetPublicKey(),
                _ecdh.PublicBlob,
                signPublicKey,
                publicKey);
            _ = _hub.SendHashProtocolAsync(_session.Handshake.OwnUkm, offer, _userId);
        }

        private async void OnCompareHmac(byte[] key, byte[] hmac)
        {
            bool keysReady = false;
            try
            {
                keysReady = _session != null
                    && _peerEph != null
                    && _peerIdentity != null
                    && _session.AcceptAndDerive(
                        _signature,
                        _signature.GetPublicKey(),
                        _ecdh.PublicBlob,
                        _peerIdentity,
                        _peerEph,
                        key,
                        hmac,
                        (eph, ukm) => _ecdh.AgreeVko512(eph, ukm));
            }
            catch
            {
                keysReady = false;
            }

            SessionEstablishment attempt = _session;
            if (!keysReady || _hub == null)
            {
                if (_hub != null)
                    await _hub.SendSessionConfirmAsync(Array.Empty<byte>(), _userId);
                if (ReferenceEquals(_session, attempt))
                    FailHandshake();
                return;
            }

            SessionEstablishment session = _session;
            try
            {
                await _hub.SendSessionConfirmAsync(session.CreateConfirmation(), _userId);
            }
            catch
            {
                FailHandshake();
                return;
            }

            if (!ReferenceEquals(_session, session))
                return;
            if (session.ConsiderPending(out bool established, out int peerId))
                FinishHandshake(established, peerId);
        }

        private void OnSessionConfirm(byte[] tag, int peerId)
        {
            if (_session == null || _sessionReady)
                return;
            if (!_session.ConsiderConfirmation(tag, peerId, out bool established))
                return;

            FinishHandshake(established, peerId);
        }

        private void FinishHandshake(bool established, int peerId)
        {
            if (_sessionReady)
                return;
            if (!established || _session == null || _session.MacKey == null)
            {
                FailHandshake();
                return;
            }

            _sessionReady = true;
            _sharedSecret = _session.SharedSecret;
            _aesKey = _session.EncryptionKey;
            _hmacKey = _session.MacKey;
            _cipher = new Kuznechik();
            _sendSeq = 0;
            _chatReplay.Reset();
            _controlReplay.Reset();
            _peerId = peerId;
            CanSend = true;
            SetPhase(ChatPhase.InChat);
            SetStatus("Собеседник на связи");
            Add(new ChatLine { Text = "Защищённый канал установлен (VKO / Р 50.1.113—2016).", IsSystem = true });
            Add(new ChatLine { Text = _session.Handshake.TrustText(), IsSystem = true });
            _ = BeginDirectAsync();
        }

        private void FailHandshake()
        {
            if (_sessionReady)
                return;

            CanSend = false;
            ResetCrypto();
            SetPhase(ChatPhase.Ready);
            SetStatus("Не удалось установить защищённый канал");
        }

        private void OnSignedMessage(byte[] hmac, string caption, byte[] bytes, byte[] signature)
        {
            if (!_sessionReady || _cipher == null || hmac == null || bytes == null)
                return;

            if (!SessionCrypto.Open(_cipher, _aesKey, _hmacKey, _chatReplay, SessionContentType.Chat, bytes, hmac, out byte[] plain, out _))
            {
                Add(new ChatLine { Text = "Поддельное или повторённое сообщение", IsSystem = true });
                return;
            }

            bool valid = _signature.Verify(plain, signature);
            string text = Encoding.UTF8.GetString(plain);
            if (!valid)
                text = "Подпись не сошлась: " + text;

            Add(new ChatLine { Text = text, IsOwn = false });
        }

        private void OnPeerLeft()
        {
            CanSend = false;
            TearDownDirect();
            CallEnded?.Invoke();
            SetPhase(ChatPhase.PeerLeft);
            SetStatus("Собеседник отключился");
            Add(new ChatLine { Text = "Собеседник покинул чат.", IsSystem = true });
        }

        private async Task BeginDirectAsync()
        {
            TearDownDirect();
            _direct = new DirectPeerLink();
            _direct.SignedMessageReceived += (hmac, bytes, signature) => OnSignedMessage(hmac, string.Empty, bytes, signature);
            AttachCall(_direct);
            _directCts = new CancellationTokenSource();
            string advertise = AdvertiseAddress();

            if (_userId < _peerId)
            {
                _listenPort = FreePort();
                _direct.StartListening(_listenPort, advertise == "127.0.0.1");
                await _hub.RegisterDirectEndpointAsync(_userId, advertise, _listenPort);
                await _hub.RefreshDirectLinkAsync(_userId);
                try
                {
                    await _direct.AcceptIncomingAsync(_directCts.Token);
                    await _hub.NotifyDirectLinkReadyAsync(_userId);
                    Add(new ChatLine { Text = "Прямой канал активен.", IsSystem = true });
                    PublishDirect(true);
                }
                catch (OperationCanceledException)
                {
                }
            }
            else
            {
                await _hub.RegisterDirectEndpointAsync(_userId, advertise, 0);
                await _hub.RefreshDirectLinkAsync(_userId);
                await ConnectDirectAsync();
            }
        }

        private async Task ConnectDirectAsync()
        {
            if (_direct == null || _connectInProgress || _pendingPort <= 0 || _userId < _peerId)
                return;

            _connectInProgress = true;
            try
            {
                for (int i = 0; i < 8 && _direct?.IsConnected != true; i++)
                {
                    if (i > 0)
                        await Task.Delay(300);

                    if (!await TryConnect(_pendingHost, _pendingPort) && !await TryConnect("127.0.0.1", _pendingPort))
                        continue;
                }

                if (_direct?.IsConnected == true)
                {
                    await _hub.NotifyDirectLinkReadyAsync(_userId);
                    Add(new ChatLine { Text = "Прямой канал активен.", IsSystem = true });
                    PublishDirect(true);
                }
            }
            finally
            {
                _connectInProgress = false;
            }
        }

        private void TearDownDirect()
        {
            try { _directCts?.Cancel(); } catch { }
            _directCts?.Dispose();
            _directCts = null;
            _direct?.Dispose();
            _direct = null;
            PublishDirect(false);
        }

        private void PublishDirect(bool up)
        {
            if (_directAnnounced == up)
                return;

            _directAnnounced = up;
            DirectStateChanged?.Invoke(up);
        }

        private async Task<bool> TryConnect(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host) || _direct == null)
                return false;

            try
            {
                await _direct.ConnectAsync(host, port, _directCts.Token);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string AdvertiseAddress()
        {
            if (_hubUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
                || _hubUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase))
            {
                return "127.0.0.1";
            }

            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect("8.8.8.8", 65530);
                if (socket.LocalEndPoint is IPEndPoint endPoint)
                    return endPoint.Address.ToString();
            }
            catch
            {
            }

            return "127.0.0.1";
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private async Task DisposeHubAsync()
        {
            if (_hub == null)
                return;

            var hub = _hub;
            _hub = null;
            await Task.Run(() => hub.Dispose());
        }

        private void SetPhase(ChatPhase phase)
        {
            Phase = phase;
            PhaseChanged?.Invoke();
        }

        private void SetStatus(string text)
        {
            Status = text;
            StatusChanged?.Invoke(text);
        }

        public void Notify(string text) => Add(new ChatLine { Text = text, IsSystem = true });

        public byte[] Seal(byte[] plain)
        {
            if (_cipher == null || _aesKey == null || _hmacKey == null)
                throw new InvalidOperationException("Сеансовый ключ шифрования ещё не выведен.");

            ulong seq = _sendSeq++;
            return SessionCrypto.WrapBlob(_cipher, _aesKey, _hmacKey, seq, SessionContentType.Control, plain);
        }

        public byte[] OpenSeal(byte[] blob)
        {
            if (_cipher == null || _aesKey == null || _hmacKey == null || blob == null)
                return null;

            return SessionCrypto.OpenBlob(_cipher, _aesKey, _hmacKey, _controlReplay, SessionContentType.Control, blob, out byte[] plain)
                ? plain
                : null;
        }

        private void ResetCrypto()
        {
            _cipher = null;
            _aesKey = null;
            _hmacKey = null;
            _sharedSecret = null;
            _peerEph = null;
            _peerIdentity = null;
            _session = null;
            _sessionReady = false;
            _sendSeq = 0;
            _chatReplay.Reset();
            _controlReplay.Reset();
        }

        public void RelayVoice(byte[] packet)
        {
            if (packet == null)
                return;

            _hub?.RelayVoice(_userId, packet);
        }

        public Task SendCallRequestAsync(string ip, int port) =>
            SendCallAsync(() => _direct.SendCallRequest(ip, port), () => _hub.SendCallRequestAsync(_userId, ip, port));

        public Task SendCallAnswerAsync(bool accept, string ip, int port) =>
            SendCallAsync(() => _direct.SendCallAnswer(accept, ip, port), () => _hub.SendCallAnswerAsync(_userId, accept, ip, port));

        public Task SendCallEndAsync() =>
            SendCallAsync(() => _direct.SendCallEnd(), () => _hub.SendCallEndAsync(_userId));

        public Task SendVoiceKeysAsync(byte[] protectedKey, byte[] iv) =>
            SendCallAsync(() => _direct.SendVoiceKeys(protectedKey, iv), () => _hub.SendVoiceKeysAsync(_userId, protectedKey, iv));

        public void SendVideoInvite(string host, int port)
        {
            if (IsDirectConnected)
            {
                _direct.SendVideoInvite(host, port);
                return;
            }

            SendVideoTunnel(VideoTunnelInvite, Array.Empty<byte>());
        }

        public void SendVideoAccept(bool accept, string host, int port)
        {
            if (IsDirectConnected)
            {
                _direct.SendVideoAccept(accept, host, port);
                return;
            }

            SendVideoTunnel(VideoTunnelAccept, new[] { (byte)(accept ? 1 : 0) });
        }

        public void SendVideoKeys(byte[] protectedBlob)
        {
            if (IsDirectConnected)
            {
                _direct.SendVideoKeys(protectedBlob);
                return;
            }

            SendVideoTunnel(VideoTunnelKeys, protectedBlob);
        }

        public void SendVideoFrame(byte[] packet) => SendVideoTunnel(VideoTunnelFrame, packet);

        private void SendVideoTunnel(byte kind, byte[] payload)
        {
            if (!CanRelay)
                return;

            payload ??= Array.Empty<byte>();
            var packet = new byte[2 + payload.Length];
            packet[0] = VideoTunnelMagic;
            packet[1] = kind;
            if (payload.Length > 0)
                Buffer.BlockCopy(payload, 0, packet, 2, payload.Length);
            if (kind == VideoTunnelFrame)
            {
                Volatile.Write(ref _latestVideoFrame, packet);
                _ = PumpVideoTunnelAsync();
                return;
            }

            lock (_videoQueueLock)
                _videoControlQueue.Enqueue(packet);
            _ = PumpVideoTunnelAsync();
        }

        private async Task PumpVideoTunnelAsync()
        {
            if (Interlocked.Exchange(ref _videoPumping, 1) == 1)
                return;

            try
            {
                while (CanRelay && _hub != null)
                {
                    byte[] next = null;
                    lock (_videoQueueLock)
                    {
                        if (_videoControlQueue.Count > 0)
                            next = _videoControlQueue.Dequeue();
                    }

                    if (next == null)
                        next = Interlocked.Exchange(ref _latestVideoFrame, null);
                    if (next == null)
                        return;

                    try
                    {
                        await _hub.RelayVoiceAsync(_userId, next).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _videoPumping, 0);
                bool more;
                lock (_videoQueueLock)
                    more = _videoControlQueue.Count > 0;
                if (more || Volatile.Read(ref _latestVideoFrame) != null)
                    _ = PumpVideoTunnelAsync();
            }
        }

        private bool TryDispatchVideoTunnel(byte[] packet)
        {
            if (packet == null || packet.Length < 2 || packet[0] != VideoTunnelMagic)
                return false;

            byte kind = packet[1];
            if (kind == VideoTunnelKeys)
            {
                var blob = new byte[packet.Length - 2];
                Buffer.BlockCopy(packet, 2, blob, 0, blob.Length);
                VideoRelayKeys?.Invoke(blob);
                return true;
            }

            if (kind == VideoTunnelInvite)
            {
                VideoRelayInvite?.Invoke();
                return true;
            }

            if (kind == VideoTunnelAccept)
            {
                VideoRelayAccept?.Invoke(packet.Length > 2 && packet[2] != 0);
                return true;
            }

            if (kind == VideoTunnelFrame)
            {
                var frame = new byte[packet.Length - 2];
                Buffer.BlockCopy(packet, 2, frame, 0, frame.Length);
                VideoRelayFrame?.Invoke(frame);
                return true;
            }

            return true;
        }

        private async Task SendCallAsync(Action directSend, Func<Task> hubSend)
        {
            // Звонки всегда дублируем через хаб: прямой канал Windows↔Android часто
            // «подключён», но теряет CallRequest/CallAnswer — тогда входящий не всплывает
            // или звонящий продолжает звонить после ответа.
            Exception hubError = null;
            if (_hub != null)
            {
                try
                {
                    await hubSend().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    hubError = ex;
                }
            }

            if (_direct?.IsConnected == true)
            {
                try
                {
                    directSend();
                }
                catch
                {
                }
            }

            if (hubError != null && _direct?.IsConnected != true)
                throw hubError;
        }

        private void AttachCall(DirectPeerLink link)
        {
            link.CallRequestReceived += (ip, port) => IncomingCall?.Invoke(ip, port);
            link.CallAnswerReceived += (accept, ip, port) => CallAnswered?.Invoke(accept, ip, port);
            link.CallEndReceived += () => CallEnded?.Invoke();
            link.VoiceKeysReceived += (key, iv) => VoiceKeysReceived?.Invoke(key, iv);
            link.VideoInviteReceived += (host, port) => VideoInvited?.Invoke(host, port);
            link.VideoAcceptReceived += (accept, host, port) => VideoAccepted?.Invoke(accept, host, port);
            link.VideoKeysReceived += blob => VideoKeysArrived?.Invoke(blob);
        }

        private void Add(ChatLine line) => LineAdded?.Invoke(line);
    }
}
