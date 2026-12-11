using Avalonia.Threading;
using ChatCore;
using System.Security.Cryptography;

namespace ChatClient.Cross
{
    public sealed class CallController
    {
        private readonly ChatSession _session;
        private readonly CallStageView _stage;
        private readonly IncomingCallView _incoming;
        private readonly VideoOverlayView _overlay;
        private VoiceEngine _voice;
        private VideoEngine _video;
        private byte[] _voiceKey;
        private byte[] _voiceIv;
        private byte[] _videoKey;
        private byte[] _videoIv;
        private byte[] _videoMac;
        private string _incomingIp;
        private int _incomingPort;
        private string _pendingVideoHost;
        private int _pendingVideoPort;
        private bool _inCall;
        private bool _cameraWhenConnected;
        private bool _incomingVideo;
        private bool _startCameraWhenVideoArrives;
        private const int VideoCallMark = 100000;
        private bool _videoOn;
        private bool _videoOpen;
        private bool _videoViaServer;
        private bool _videoInvitePending;
        private bool _videoAcceptStarted;
        private bool _muted;
        private int _voicePort = 9400;
        private int _videoPort = 9700;

        public CallController(ChatSession session, CallStageView stage, IncomingCallView incoming, VideoOverlayView overlay)
        {
            _session = session;
            _stage = stage;
            _incoming = incoming;
            _overlay = overlay;

            _session.IncomingCall += (ip, port) => Ui(() => OnIncoming(ip, port));
            _session.CallAnswered += (accept, ip, port) => Ui(() => OnAnswered(accept, ip, port));
            _session.CallEnded += () => Ui(() =>
            {
                if (_inCall || _videoOpen)
                    _session.Notify("Собеседник завершил звонок");
                StopLocal();
            });
            _session.VoiceKeysReceived += (key, iv) => Ui(() => OnVoiceKeys(key, iv));
            _session.VoicePacketReceived += data => _voice?.PlayRelay(data);
            _session.VideoInvited += (host, port) => Ui(() =>
            {
                _videoViaServer = false;
                OnVideoInvite(host, port);
            });
            _session.VideoAccepted += (accept, host, port) => Ui(() => OnVideoAccept(accept, host, port));
            _session.VideoKeysArrived += blob => Ui(() => OnVideoKeys(blob));
            _session.VideoRelayKeys += blob => Ui(() =>
            {
                _videoViaServer = true;
                OnVideoKeys(blob);
            });
            _session.VideoRelayInvite += () => Ui(() =>
            {
                _videoViaServer = true;
                OnVideoInvite(string.Empty, 0);
            });
            _session.VideoRelayAccept += accept => Ui(() => OnVideoAccept(accept, string.Empty, 0));
            _session.VideoRelayFrame += frame => _video?.Ingest(frame);
            _session.PhaseChanged += () => Ui(() =>
            {
                if (_session.Phase != ChatPhase.InChat)
                    StopLocal();
            });

            _stage.HangUpClicked += async (_, _) => await HangUpAsync();
            _stage.MuteClicked += (_, _) => ToggleMute();
            _stage.OwnTileClicked += (_, _) => ToggleMute();
            _stage.CameraClicked += async (_, _) => await ToggleVideoAsync();
            _stage.FlipCameraClicked += (_, _) => CallDevices.Shared.SwitchCamera();
            _stage.VolumeChanged += volume => _voice?.SetVolume(volume);
            _overlay.MuteClicked += (_, _) => ToggleMute();
            _overlay.FlipCameraClicked += (_, _) => CallDevices.Shared.SwitchCamera();
            _overlay.EndClicked += (_, _) => StopVideo(notify: true);
            _incoming.Accepted += async (_, _) => await AcceptAsync();
            _incoming.Declined += async (_, _) => await DeclineAsync();
        }

        public async Task StartVoiceAsync(bool withCamera = false)
        {
            if (_session.Phase != ChatPhase.InChat || _inCall)
                return;

            try
            {
                await CallDevices.Shared.PrepareAudioAsync();
                await GenerateVoiceKeysAsync();
                _overlay.Collapse();
                _stage.Show();
                _stage.SetMuted(false);
                EnsureVoice();
                ApplyVoiceKeys();
                _voicePort = _voice.Bind(NextPort("voice.port", 9400, 9690));
                int advertisedPort = _voicePort + (withCamera ? VideoCallMark : 0);
                await _session.SendCallRequestAsync(_session.LocalAddress, advertisedPort);
                _inCall = true;
                _cameraWhenConnected = withCamera;
                ShowCallChrome();
                _stage.SetPeerRinging(true);
                PlayOutgoingTone();
                SetDevicesCallActive(true);
                _session.Notify(withCamera ? "Видеозвонок..." : "Звонок...");
            }
            catch (Exception ex)
            {
                _session.Notify("Ошибка звонка: " + ex.Message);
                StopLocal();
            }
        }

        public async Task HangUpAsync()
        {
            if (!_inCall && !_videoOpen)
                return;

            bool voice = _inCall;
            try
            {
                if (voice)
                    await _session.SendCallEndAsync();
            }
            catch
            {
            }

            StopLocal();
            _session.Notify(voice ? "Звонок завершен" : "Видеозвонок завершён.");
        }

        public async Task ToggleVideoAsync()
        {
            if (_videoOn)
            {
                _video?.Stop();
                _videoOn = false;
                SetCameraButtons(false);
                _stage.ClearLocal();
                _overlay.ClearLocal();
                _session.Notify("Камера выключена.");
                return;
            }

            if (_videoOpen && _video != null)
            {
                try
                {
                    await CallDevices.Shared.PrepareCameraAsync();
                    _video.Start();
                    _videoOn = true;
                    ShowCallChrome();
                }
                catch (Exception ex)
                {
                    _session.Notify("Видео: " + ex.Message);
                }

                return;
            }

            if (!_inCall)
            {
                await StartVoiceAsync(withCamera: true);
                return;
            }

            await BeginVideoSessionAsync();
        }

        private async Task BeginVideoSessionAsync()
        {
            if (!_session.HasCipher)
            {
                _session.Notify("Сначала найдите собеседника.");
                return;
            }

            _videoViaServer = !_session.IsDirectConnected;
            if (_videoViaServer && !_session.CanRelay)
            {
                _session.Notify("Нет связи с сервером, видео отправить некуда.");
                return;
            }

            try
            {
                await CallDevices.Shared.PrepareCameraAsync();
                GenerateVideoKeys();
                EnsureVideo();
                string ip = string.Empty;
                int port = 0;
                if (_videoViaServer)
                    _video.UseServerRelay(_session.SendVideoFrame);
                else
                {
                    _videoPort = _video.Bind(NextPort("video.port", 9700, 9990));
                    ip = _session.LocalAddress;
                    port = _videoPort;
                }

                _session.SendVideoKeys(Protect(_videoKey, _videoIv, _videoMac));
                _session.SendVideoInvite(ip, port);
                ApplyVideoKeys();
                _video.Start();
                _videoOn = true;
                _videoOpen = true;
                ShowCallChrome();
                _session.Notify(_videoViaServer
                    ? "Видеозвонок: через сервер (Кузнечик)."
                    : "Камера включена.");
            }
            catch (Exception ex)
            {
                _session.Notify("Видео: " + ex.Message);
                StopVideo(notify: false);
            }
        }

        private async Task AcceptAsync()
        {
            StopTone();
            _incoming.Hide();
            if (_incomingVideo && !_inCall)
            {
                _incomingVideo = false;
                _startCameraWhenVideoArrives = true;
                _incoming.SetSubtitle("Входящий голосовой звонок…");
                AcceptVideo();
                return;
            }

            _incomingVideo = false;
            try
            {
                await CallDevices.Shared.PrepareAudioAsync();
                _stage.Show();
                EnsureVoice();
                ApplyVoiceKeys();
                _voicePort = _voice.Bind(NextPort("voice.port", 9400, 9690));
                _voice.SetRemote(_incomingIp, _incomingPort);
                await _session.SendCallAnswerAsync(true, _session.LocalAddress, _voicePort);
                _inCall = true;
                ShowCallChrome();
                _stage.SetPeerRinging(false);
                SetDevicesCallActive(true);
                _voice.BeginLocalAudio();
                _voice.SetMute(_muted);
                _voice.SetVolume(1f);
                _session.Notify("Звонок принят");
                if (_startCameraWhenVideoArrives && _videoInvitePending && _videoKey != null && !_videoOpen)
                    AcceptVideo();
            }
            catch (Exception ex)
            {
                _session.Notify("Не удалось принять звонок: " + ex.Message);
                StopLocal();
            }
        }

        private async Task DeclineAsync()
        {
            StopTone();
            _incoming.Hide();
            bool videoOnly = _incomingVideo && !_inCall;
            _incomingVideo = false;
            _incoming.SetSubtitle("Входящий голосовой звонок…");
            if (videoOnly)
            {
                _videoInvitePending = false;
                try { _session.SendVideoAccept(false, string.Empty, 0); } catch { }
                return;
            }

            try { await _session.SendCallAnswerAsync(false, string.Empty, 0); } catch { }
        }

        private void OnIncoming(string ip, int port)
        {
            if (_session.Phase != ChatPhase.InChat)
                return;

            // Уже в разговоре — повторный CallRequest (хаб+direct) игнорируем.
            if (_inCall)
                return;

            bool video = port >= VideoCallMark;
            if (video)
                port -= VideoCallMark;

            _incomingIp = ip;
            _incomingPort = port;
            _startCameraWhenVideoArrives = video;
            _incoming.SetSubtitle(video ? "Входящий видеозвонок…" : "Входящий голосовой звонок…");
            _incoming.Show();
            PlayIncomingTone();
        }

        private void OnAnswered(bool accept, string ip, int port)
        {
            // Всегда гасим гудок: ответ может прийти дважды (хаб и direct).
            StopTone();
            _stage.SetPeerRinging(false);

            if (!accept)
            {
                _session.Notify("Собеседник отклонил звонок");
                StopLocal();
                return;
            }

            bool alreadyLive = _inCall && _voice != null;
            _inCall = true;
            _incoming.Hide();
            ShowCallChrome();
            ApplyVoiceKeys();
            if (!string.IsNullOrWhiteSpace(ip) && port > 0)
                _voice?.SetRemote(ip, port);
            SetDevicesCallActive(true);
            _voice?.BeginLocalAudio();
            _voice?.SetMute(_muted);
            _voice?.SetVolume(1f);
            if (!alreadyLive)
                _session.Notify("Собеседник ответил");
            if (_cameraWhenConnected)
            {
                _cameraWhenConnected = false;
                _ = BeginVideoSessionAsync();
            }
        }

        private void OnVoiceKeys(byte[] blob, byte[] iv)
        {
            if (!TryOpenVoice(blob, out byte[] key, out byte[] voiceIv))
            {
                _session.Notify("Не удалось принять ключи голоса");
                return;
            }

            _voiceKey = key;
            _voiceIv = voiceIv;
            ApplyVoiceKeys();
            if (_inCall)
            {
                SetDevicesCallActive(true);
                _voice?.BeginLocalAudio();
                _voice?.SetMute(_muted);
                _voice?.SetVolume(1f);
            }
        }

        private void OnVideoKeys(byte[] blob)
        {
            if (!TryOpenVideo(blob, out byte[] key, out byte[] iv, out byte[] mac))
            {
                _session.Notify("Видео: не удалось принять ключи сессии.");
                return;
            }

            _videoKey = key;
            _videoIv = iv;
            _videoMac = mac;
            ApplyVideoKeys();
            if (_videoInvitePending && !_videoOpen)
                PresentVideoInvite();
        }

        private void OnVideoInvite(string host, int port)
        {
            _pendingVideoHost = host;
            _pendingVideoPort = port;
            _videoInvitePending = true;
            if (_videoKey == null)
            {
                _session.Notify("Видео: ожидание ключей ГОСТ…");
                return;
            }

            PresentVideoInvite();
        }

        private void PresentVideoInvite()
        {
            if (_inCall)
            {
                AcceptVideo();
                return;
            }

            _incomingVideo = true;
            _incoming.SetSubtitle("Входящий видеозвонок…");
            _incoming.Show();
            PlayIncomingTone();
        }

        private void AcceptVideo()
        {
            if (_videoOpen || _videoAcceptStarted)
                return;

            _videoAcceptStarted = true;
            try
            {
                EnsureVideo();
                string ip = string.Empty;
                int port = 0;
                if (_videoViaServer)
                    _video.UseServerRelay(_session.SendVideoFrame);
                else
                {
                    _videoPort = _video.Bind(NextPort("video.port", 9700, 9990));
                    _video.SetRemote(_pendingVideoHost, _pendingVideoPort);
                    ip = _session.LocalAddress;
                    port = _videoPort;
                }

                ApplyVideoKeys();
                _videoOpen = true;
                bool startCamera = _startCameraWhenVideoArrives;
                _startCameraWhenVideoArrives = false;
                _videoOn = false;
                ShowCallChrome();
                _session.SendVideoAccept(true, ip, port);
                if (_inCall || startCamera)
                    SetDevicesCallActive(true);
                if (startCamera)
                    _ = StartAnswerCameraAsync();
                _session.Notify(_videoViaServer
                    ? "Видео: через сервер (Кузнечик)."
                    : "Видео: соединение P2P (Кузнечик).");
            }
            catch (Exception ex)
            {
                _session.Notify("Видео: " + ex.Message);
                try { _session.SendVideoAccept(false, string.Empty, 0); } catch { }
                StopVideo(notify: false);
            }
        }

        private async Task StartAnswerCameraAsync()
        {
            try
            {
                await CallDevices.Shared.PrepareCameraAsync();
                if (_video == null)
                    return;

                _video.Start();
                _videoOn = true;
                ShowCallChrome();
            }
            catch (Exception ex)
            {
                _session.Notify("Видео: " + ex.Message);
            }
        }

        private void OnVideoAccept(bool accept, string host, int port)
        {
            if (!accept)
            {
                _session.Notify("Собеседник отклонил видео.");
                StopVideo(notify: false);
                return;
            }

            if (!_videoViaServer)
                _video?.SetRemote(host, port);
        }

        private void ToggleMute()
        {
            if (!_inCall)
                return;

            _muted = !_muted;
            _voice?.SetMute(_muted);
            _stage.SetMuted(_muted);
            _overlay.SetMuted(_muted);
            _stage.SetMyStatus(_muted ? "Микрофон выключен" : null, _muted);
            if (_muted)
                _stage.SetSpeaking(false);
        }

        private void EnsureVoice()
        {
            if (_voice != null)
                return;

            _voice = new VoiceEngine(CallDevices.Shared, _session.RelayVoice);
            _voice.StatusChanged += text => Ui(() => _session.Notify(text));
            _voice.VolumeChanged += level => Ui(() =>
            {
                if (_muted)
                    return;

                bool speaking = level > 0.012f;
                _stage.SetSpeaking(speaking);
                if (!_muted)
                    _stage.SetMyStatus(null, false);
            });
            _voice.PeerVolumeChanged += level => Ui(() => _stage.SetPeerSpeaking(level > 0.012f));
            _voice.PeerSelfMutedChanged += muted => Ui(() => _stage.SetPeerSelfMuted(muted));
        }

        private void EnsureVideo()
        {
            if (_video != null)
                return;

            _video = new VideoEngine(CallDevices.Shared);
            _video.LocalJpeg += jpeg => Ui(() =>
            {
                _stage.SetLocalJpeg(jpeg);
                if (_overlay.IsVisible)
                    _overlay.SetLocalJpeg(jpeg);
            });
            _video.RemoteJpeg += jpeg => Ui(() =>
            {
                _stage.SetRemoteJpeg(jpeg);
                if (_overlay.IsVisible)
                    _overlay.SetRemoteJpeg(jpeg);
            });
            _video.RemoteCameraStopped += () => Ui(() =>
            {
                _stage.ClearRemote();
                _overlay.ClearRemote();
            });
            _video.StatusChanged += text => Ui(() => _session.Notify(text));
        }

        private void ApplyVoiceKeys()
        {
            if (_voice != null && _voiceKey != null && _voiceIv != null)
                _voice.SetKeys(_voiceKey, _voiceIv);
        }

        private void ApplyVideoKeys()
        {
            if (_video != null && _videoKey != null && _videoIv != null && _videoMac != null)
                _video.SetKeys(_videoKey, _videoIv, _videoMac);
        }

        private async Task GenerateVoiceKeysAsync()
        {
            _voiceKey = RandomNumberGenerator.GetBytes(32);
            _voiceIv = RandomNumberGenerator.GetBytes(16);
            byte[] payload = new byte[48];
            Buffer.BlockCopy(_voiceKey, 0, payload, 0, 32);
            Buffer.BlockCopy(_voiceIv, 0, payload, 32, 16);
            await _session.SendVoiceKeysAsync(_session.Seal(payload), Array.Empty<byte>());
        }

        private void GenerateVideoKeys()
        {
            _videoKey = RandomNumberGenerator.GetBytes(32);
            _videoIv = RandomNumberGenerator.GetBytes(16);
            _videoMac = RandomNumberGenerator.GetBytes(32);
        }

        private byte[] Protect(byte[] key, byte[] iv, byte[] mac)
        {
            byte[] payload = new byte[80];
            Buffer.BlockCopy(key, 0, payload, 0, 32);
            Buffer.BlockCopy(iv, 0, payload, 32, 16);
            Buffer.BlockCopy(mac, 0, payload, 48, 32);
            return _session.Seal(payload);
        }

        private bool TryOpenVoice(byte[] blob, out byte[] key, out byte[] iv)
        {
            key = null;
            iv = null;
            byte[] plain = _session.OpenSeal(blob);
            if (plain == null || plain.Length != 48)
                return false;

            key = new byte[32];
            iv = new byte[16];
            Buffer.BlockCopy(plain, 0, key, 0, 32);
            Buffer.BlockCopy(plain, 32, iv, 0, 16);
            return true;
        }

        private bool TryOpenVideo(byte[] blob, out byte[] key, out byte[] iv, out byte[] mac)
        {
            key = null;
            iv = null;
            mac = null;
            byte[] plain = _session.OpenSeal(blob);
            if (plain == null || plain.Length != 80)
                return false;

            key = new byte[32];
            iv = new byte[16];
            mac = new byte[32];
            Buffer.BlockCopy(plain, 0, key, 0, 32);
            Buffer.BlockCopy(plain, 32, iv, 0, 16);
            Buffer.BlockCopy(plain, 48, mac, 0, 32);
            return true;
        }

        private void StopVideo(bool notify)
        {
            _video?.Stop();
            _video?.Dispose();
            _video = null;
            _videoOn = false;
            _videoOpen = false;
            _videoViaServer = false;
            _videoInvitePending = false;
            _videoAcceptStarted = false;
            _videoKey = null;
            _videoIv = null;
            _videoMac = null;
            SetCameraButtons(false);
            _stage.ClearVideo();
            _overlay.Clear();
            _overlay.Collapse();
            if (_inCall)
                _stage.Show();
            else
                _stage.Hide();
            if (notify)
                _session.Notify("Видеозвонок завершён.");
        }

        private void StopLocal()
        {
            StopTone();
            _incoming.Hide();
            _inCall = false;
            StopVideo(notify: false);
            _voice?.HangUp();
            _voice?.Dispose();
            _voice = null;
            _cameraWhenConnected = false;
            _incomingVideo = false;
            _startCameraWhenVideoArrives = false;
            _muted = false;
            _voiceKey = null;
            _voiceIv = null;
            _stage.SetMuted(false);
            _stage.SetMyStatus(null, false);
            _stage.Hide();
            SetDevicesCallActive(false);
        }

        private static void SetDevicesCallActive(bool active)
        {
            try { CallDevices.Shared.SetCallActive(active); } catch { }
        }

        private void ShowCallChrome()
        {
            _overlay.Collapse();
            _stage.Show();
            _stage.SetMuted(_muted);
            _overlay.SetMuted(_muted);
            SetCameraButtons(_videoOn);
        }

        private void ShowVideoOnlyChrome()
        {
            _stage.Collapse();
            _overlay.Show();
            _overlay.SetMuted(_muted);
            SetCameraButtons(_videoOn);
        }

        private void SetCameraButtons(bool on)
        {
            _stage.SetCameraOn(on);
            _overlay.SetCameraOn(on);
        }

        private static void PlayOutgoingTone() =>
            CallDevices.Shared.StartTone(new[] { 425d }, new[] { 1d, 3d }, 0.16);

        private static void PlayIncomingTone() =>
            CallDevices.Shared.StartTone(new[] { 440d, 480d }, new[] { 0.4, 0.2, 0.4, 2.0 }, 0.2);

        private static void StopTone()
        {
            try { CallDevices.Shared.StopTone(); } catch { }
        }

        private static int NextPort(string name, int min, int max)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WCF_Chat");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, name);
                int port = min;
                if (File.Exists(file) && int.TryParse(File.ReadAllText(file), out int saved))
                    port = Math.Clamp(saved, min, max);

                int next = port >= max ? min : port + 1;
                File.WriteAllText(file, next.ToString());
                return port;
            }
            catch
            {
                return Random.Shared.Next(min, max);
            }
        }

        private static void Ui(Action action) => Dispatcher.UIThread.Post(action);
    }
}
