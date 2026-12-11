using Android;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.Media.Audiofx;
using Android.OS;
using Android.Views;
using ChatClient.Cross;
using Java.Nio;
using Math = System.Math;
using System.Collections.Concurrent;
using Integer = Java.Lang.Integer;
using CameraError = Android.Hardware.Camera2.CameraError;
using Cam = Android.Hardware.Camera2.CameraManager;

namespace ChatClient.Cross.Android
{
    public sealed class AndroidCallDevices : ICallDevices
    {
        private const int Rate = 16000;
        private const int FrameBytes = Rate * 2 / 50;
        private const int MaxPlaybackQueueMs = 60;

        private AudioRecord _recorder;
        private AcousticEchoCanceler _aec;
        private NoiseSuppressor _ns;
        private AudioTrack _speaker;
        private Thread _captureThread;
        private Thread _playThread;
        private volatile bool _capture;
        private volatile bool _play;
        private Action<byte[], int> _onPcm;
        private Action<byte[]> _onJpeg;
        private int _queuedBytes;
        private readonly ConcurrentQueue<byte[]> _playQueue = new ConcurrentQueue<byte[]>();
        private readonly object _speakerLock = new object();
        private HandlerThread _cameraThread;
        private Handler _cameraHandler;
        private ImageReader _reader;
        private CameraDevice _camera;
        private CameraCaptureSession _session;
        private ImageListener _imageListener;
        private OpenCallback _openCallback;
        private int _lastJpegTicks;
        private int _encodeBusy;
        private byte[] _nv21A;
        private byte[] _nv21B;
        private bool _nv21Flip;
        private byte[] _planeScratch;
        private System.IO.MemoryStream _jpegStream;
        private AudioTrack _toneTrack;
        private Thread _toneThread;
        private volatile bool _toneRun;
        private PowerManager.WakeLock _wakeLock;
        private bool _callActive;
        private const int VideoIntervalMs = 50; // ~20 к/с — оставляем CPU голосу
        private const int JpegQuality = 42;
        private const int TargetWidth = 320;
        private const int TargetHeight = 240;
        private const float PlaybackGain = 1.5f;

        private bool _preferFront = true;
        private bool _frontFacing = true;
        private int _jpegRotation;
        private int _savedVoiceVolume = -1;
        private int _savedMusicVolume = -1;
        private object _audioFocusRequest;

        public event Action<string> StatusChanged;

        public Task PrepareAudioAsync() => AndroidPermissions.EnsureAsync(Manifest.Permission.RecordAudio);

        public Task PrepareCameraAsync() => AndroidPermissions.EnsureAsync(Manifest.Permission.Camera);

        public void SetCallActive(bool active)
        {
            try
            {
                if (_callActive == active)
                    return;

                _callActive = active;
                MainActivity activity = AndroidPermissions.Activity;
                if (active)
                {
                    TryAcquireWakeLock(activity);
                    try { activity?.RunOnUiThread(activity.StartCallKeepAlive); } catch { try { activity?.StartCallKeepAlive(); } catch { } }
                    ConfigureCallAudio(true);
                }
                else
                {
                    try { activity?.RunOnUiThread(activity.StopCallKeepAlive); } catch { try { activity?.StopCallKeepAlive(); } catch { } }
                    ReleaseWakeLock();
                    ConfigureCallAudio(false);
                }
            }
            catch
            {
            }
        }

        public void StartCapture(Action<byte[], int> onPcm)
        {
            StopCapture();
            // Сначала динамик уже должен быть в PreparePlayback — иначе OEM глушит playback.
            ConfigureCallAudio(true);
            _onPcm = onPcm;
            var encoding = global::Android.Media.Encoding.Pcm16bit;
            int min = AudioRecord.GetMinBufferSize(Rate, ChannelIn.Mono, encoding);
            int size = Math.Max(min, FrameBytes * 2);
            _recorder = CreateRecorder(encoding, size);
            if (_recorder.State != global::Android.Media.State.Initialized)
                throw new InvalidOperationException("Микрофон не открылся.");

            AttachCaptureEffects(_recorder);
            _capture = true;
            _recorder.StartRecording();
            _captureThread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.Highest,
                Name = "chat-voice-cap"
            };
            _captureThread.Start();
            ConfigureCallAudio(true);
        }

        public void StopCapture()
        {
            _capture = false;
            try { _recorder?.Stop(); } catch { }
            ReleaseCaptureEffects();
            _recorder?.Release();
            _recorder?.Dispose();
            _recorder = null;
            _captureThread?.Join(400);
            _captureThread = null;
        }

        private void AttachCaptureEffects(AudioRecord recorder)
        {
            ReleaseCaptureEffects();
            try
            {
                int session = recorder.AudioSessionId;
                if (AcousticEchoCanceler.IsAvailable)
                {
                    _aec = AcousticEchoCanceler.Create(session);
                    _aec?.SetEnabled(true);
                }

                if (NoiseSuppressor.IsAvailable)
                {
                    _ns = NoiseSuppressor.Create(session);
                    _ns?.SetEnabled(true);
                }
            }
            catch
            {
            }
        }

        private void ReleaseCaptureEffects()
        {
            try { _aec?.Release(); } catch { }
            try { _aec?.Dispose(); } catch { }
            _aec = null;
            try { _ns?.Release(); } catch { }
            try { _ns?.Dispose(); } catch { }
            _ns = null;
        }

        public void PreparePlayback()
        {
            StopTone();
            StopPlayback(releaseAudio: false);
            ConfigureCallAudio(true);
            int min = AudioTrack.GetMinBufferSize(Rate, ChannelOut.Mono, global::Android.Media.Encoding.Pcm16bit);
            if (min <= 0)
                min = FrameBytes * 4;
            // 1× min — меньше аппаратной задержки; софт-очередь режет лаг отдельно.
            int size = Math.Max(min, FrameBytes * 4);
            AudioTrack track = CreateSpeaker(size);
            if (track == null || track.State != AudioTrackState.Initialized)
            {
                try { track?.Release(); } catch { }
                StatusChanged?.Invoke("Голос: динамик не открылся");
                throw new InvalidOperationException("Динамик не открылся.");
            }

            lock (_speakerLock)
            {
                _speaker = track;
                try { _speaker.SetVolume(1f); } catch { }
                _speaker.Play();
                _play = true;
                _queuedBytes = 0;
            }

            while (_playQueue.TryDequeue(out _))
            {
            }

            _playThread = new Thread(PlayLoop)
            {
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.Highest,
                Name = "chat-voice-play"
            };
            _playThread.Start();
            ConfigureCallAudio(true);
        }

        public void Play()
        {
            lock (_speakerLock)
            {
                try
                {
                    if (_speaker != null && _speaker.PlayState != PlayState.Playing)
                        _speaker.Play();
                }
                catch
                {
                }
            }
        }

        public void StopPlayback() => StopPlayback(releaseAudio: true);

        private void StopPlayback(bool releaseAudio)
        {
            _play = false;
            while (_playQueue.TryDequeue(out _))
            {
            }

            _queuedBytes = 0;
            _playThread?.Join(400);
            _playThread = null;
            lock (_speakerLock)
            {
                try { _speaker?.Pause(); } catch { }
                try { _speaker?.Stop(); } catch { }
                try { _speaker?.Release(); } catch { }
                try { _speaker?.Dispose(); } catch { }
                _speaker = null;
            }

            if (releaseAudio && !_callActive)
                ConfigureCallAudio(false);
        }

        public void SetVolume(float volume)
        {
            lock (_speakerLock)
            {
                try
                {
                    float v = Math.Clamp(volume, 0f, 1f);
                    if (v > 0f && v < 0.5f)
                        v = 0.5f;
                    _speaker?.SetVolume(v);
                }
                catch
                {
                }
            }
        }

        public void StartTone(double[] frequencies, double[] cadenceSeconds, double gain)
        {
            StopTone();
            var synth = new ToneSynthesizer(frequencies, cadenceSeconds, gain);
            int min = AudioTrack.GetMinBufferSize(16000, ChannelOut.Mono, global::Android.Media.Encoding.Pcm16bit);
            _toneTrack = new AudioTrack(
                global::Android.Media.Stream.Music,
                16000,
                ChannelOut.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                Math.Max(min, 3200),
                AudioTrackMode.Stream);
            _toneTrack.Play();
            _toneRun = true;
            _toneThread = new Thread(() =>
            {
                var buffer = new byte[1600];
                while (_toneRun)
                {
                    synth.Read(buffer, 0, buffer.Length);
                    try
                    {
                        _toneTrack?.Write(buffer, 0, buffer.Length);
                    }
                    catch
                    {
                        break;
                    }
                }
            })
            { IsBackground = true };
            _toneThread.Start();
        }

        public void StopTone()
        {
            _toneRun = false;
            try { _toneTrack?.Stop(); } catch { }
            _toneThread?.Join(300);
            _toneTrack?.Release();
            _toneTrack?.Dispose();
            _toneTrack = null;
            _toneThread = null;
        }

        public int BufferedBytes => Volatile.Read(ref _queuedBytes);

        public void AddSamples(byte[] pcm, int count)
        {
            if (!_play || pcm == null || count <= 0)
                return;

            const int maxQueued = Rate * 2 / 1000 * MaxPlaybackQueueMs;
            while (Volatile.Read(ref _queuedBytes) > maxQueued && _playQueue.TryDequeue(out byte[] old))
                Interlocked.Add(ref _queuedBytes, -old.Length);

            var copy = new byte[count];
            System.Buffer.BlockCopy(pcm, 0, copy, 0, count);
            ApplyPlaybackGain(copy, count);
            _playQueue.Enqueue(copy);
            Interlocked.Add(ref _queuedBytes, count);
        }

        private static void ApplyPlaybackGain(byte[] pcm, int count)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
                int boosted = (int)(sample * PlaybackGain);
                if (boosted > short.MaxValue)
                    boosted = short.MaxValue;
                else if (boosted < short.MinValue)
                    boosted = short.MinValue;
                pcm[i] = (byte)boosted;
                pcm[i + 1] = (byte)(boosted >> 8);
            }
        }

        public void ClearPlayback()
        {
            while (_playQueue.TryDequeue(out byte[] chunk))
                Interlocked.Add(ref _queuedBytes, -chunk.Length);
            _queuedBytes = 0;
            lock (_speakerLock)
            {
                try { _speaker?.Flush(); } catch { }
            }
        }

        private void PlayLoop()
        {
            byte[] leftover = null;
            int leftoverOffset = 0;
            while (_play)
            {
                byte[] chunk;
                int offset;
                if (leftover != null)
                {
                    chunk = leftover;
                    offset = leftoverOffset;
                    leftover = null;
                    leftoverOffset = 0;
                }
                else if (!_playQueue.TryDequeue(out chunk))
                {
                    Thread.Sleep(2);
                    continue;
                }
                else
                {
                    offset = 0;
                    Interlocked.Add(ref _queuedBytes, -chunk.Length);
                }

                lock (_speakerLock)
                {
                    AudioTrack speaker = _speaker;
                    if (speaker == null)
                        continue;

                    try
                    {
                        if (speaker.PlayState != PlayState.Playing)
                            speaker.Play();

                        while (offset < chunk.Length && _play)
                        {
                            int written;
                            if (OperatingSystem.IsAndroidVersionAtLeast(23))
                                written = speaker.Write(chunk, offset, chunk.Length - offset, WriteMode.NonBlocking);
                            else
                                written = speaker.Write(chunk, offset, chunk.Length - offset);

                            if (written < 0)
                            {
                                offset = chunk.Length;
                                break;
                            }

                            if (written == 0)
                            {
                                // Не выбрасываем хвост — допишем на следующем круге.
                                leftover = chunk;
                                leftoverOffset = offset;
                                Interlocked.Add(ref _queuedBytes, chunk.Length - offset);
                                break;
                            }

                            offset += written;
                        }
                    }
                    catch
                    {
                    }
                }

                if (leftover != null)
                    Thread.Sleep(2);
            }
        }

        public void StartCamera(Action<byte[]> onJpeg)
        {
            StopCamera();
            _onJpeg = onJpeg;
            OpenSelectedCamera();
        }

        public void SwitchCamera()
        {
            if (_onJpeg == null)
                return;

            Action<byte[]> sink = _onJpeg;
            _preferFront = !_preferFront;
            StopCamera();
            _onJpeg = sink;
            try
            {
                OpenSelectedCamera();
            }
            catch (Exception ex)
            {
                _preferFront = !_preferFront;
                StatusChanged?.Invoke("Камера: не удалось переключить — " + ex.Message);
                try
                {
                    _onJpeg = sink;
                    OpenSelectedCamera();
                }
                catch
                {
                    _onJpeg = null;
                }
            }
        }

        public void StopCamera()
        {
            _onJpeg = null;
            try
            {
                _cameraHandler?.Post(() =>
                {
                    try { _session?.StopRepeating(); } catch { }
                    try { _session?.Close(); } catch { }
                    try { _camera?.Close(); } catch { }
                    try { _reader?.Close(); } catch { }
                    _session = null;
                    _camera = null;
                    _reader = null;
                });
            }
            catch
            {
            }

            try { _cameraThread?.QuitSafely(); } catch { }
            try { _cameraThread?.Join(500); } catch { }
            _cameraThread = null;
            _cameraHandler = null;
        }

        private void OpenSelectedCamera()
        {
            var activity = AndroidPermissions.Activity;
            if (activity == null)
                throw new InvalidOperationException("Камера недоступна.");

            _cameraThread = new HandlerThread("chat-camera");
            _cameraThread.Start();
            _cameraHandler = new Handler(_cameraThread.Looper);
            var manager = (Cam)activity.GetSystemService(Context.CameraService);
            string cameraId = ChooseCameraId(manager, _preferFront, out _frontFacing);
            if (cameraId == null)
                throw new InvalidOperationException("Камера не найдена.");

            CaptureCameraOrientation(manager, cameraId, activity);
            global::Android.Util.Size size = ChoosePreviewSize(manager, cameraId);
            _reader = ImageReader.NewInstance(size.Width, size.Height, ImageFormatType.Yuv420888, 2);
            _imageListener = new ImageListener(this);
            _reader.SetOnImageAvailableListener(_imageListener, _cameraHandler);
            _openCallback = new OpenCallback(this);
            manager.OpenCamera(cameraId, _openCallback, _cameraHandler);
        }

        private void CaptureLoop()
        {
            var buffer = new byte[FrameBytes];
            while (_capture && _recorder != null)
            {
                int read = _recorder.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    continue;

                var copy = new byte[read];
                System.Buffer.BlockCopy(buffer, 0, copy, 0, read);
                _onPcm?.Invoke(copy, read);
            }
        }

        private static AudioRecord CreateRecorder(global::Android.Media.Encoding encoding, int size)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                try
                {
                    return new AudioRecord.Builder()
                        .SetAudioSource(AudioSource.VoiceCommunication)
                        .SetAudioFormat(new AudioFormat.Builder()
                            .SetSampleRate(Rate)
                            .SetEncoding(encoding)
                            .SetChannelMask((ChannelOut)ChannelIn.Mono)
                            .Build())
                        .SetBufferSizeInBytes(size)
                        .Build();
                }
                catch
                {
                }
            }

            return new AudioRecord(AudioSource.VoiceCommunication, Rate, ChannelIn.Mono, encoding, size);
        }

        private static AudioTrack CreateSpeaker(int size)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                try
                {
                    var attrs = new AudioAttributes.Builder()
                        .SetUsage(AudioUsageKind.VoiceCommunication)
                        .SetContentType(AudioContentType.Speech)
                        .Build();
                    var format = new AudioFormat.Builder()
                        .SetSampleRate(Rate)
                        .SetEncoding(global::Android.Media.Encoding.Pcm16bit)
                        .SetChannelMask(ChannelOut.Mono)
                        .Build();
                    var builder = new AudioTrack.Builder()
                        .SetAudioAttributes(attrs)
                        .SetAudioFormat(format)
                        .SetBufferSizeInBytes(size)
                        .SetTransferMode(AudioTrackMode.Stream);
                    if (OperatingSystem.IsAndroidVersionAtLeast(26))
                        builder.SetPerformanceMode(AudioTrackPerformanceMode.LowLatency);
                    return builder.Build();
                }
                catch
                {
                }
            }

#pragma warning disable CA1422
            return new AudioTrack(
                global::Android.Media.Stream.VoiceCall,
                Rate,
                ChannelOut.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                size,
                AudioTrackMode.Stream);
#pragma warning restore CA1422
        }

        private void ConfigureCallAudio(bool active)
        {
            try
            {
                var activity = AndroidPermissions.Activity;
                var manager = activity?.GetSystemService(Context.AudioService) as AudioManager;
                if (manager == null)
                    return;

                if (active)
                {
                    RequestCallAudioFocus(manager);
                    manager.Mode = Mode.InCommunication;
                    manager.SpeakerphoneOn = true;
                    TrySetBuiltinSpeaker(manager);
                    BoostStreamVolume(manager, global::Android.Media.Stream.VoiceCall, ref _savedVoiceVolume);
                    BoostStreamVolume(manager, global::Android.Media.Stream.Music, ref _savedMusicVolume);
                    try { manager.SetStreamMute(global::Android.Media.Stream.VoiceCall, false); } catch { }
                    try { manager.SetStreamMute(global::Android.Media.Stream.Music, false); } catch { }
                }
                else
                {
                    RestoreStreamVolume(manager, global::Android.Media.Stream.VoiceCall, ref _savedVoiceVolume);
                    RestoreStreamVolume(manager, global::Android.Media.Stream.Music, ref _savedMusicVolume);
                    try
                    {
                        if (OperatingSystem.IsAndroidVersionAtLeast(31))
                            manager.ClearCommunicationDevice();
                    }
                    catch
                    {
                    }

                    AbandonCallAudioFocus(manager);
                    manager.SpeakerphoneOn = false;
                    manager.Mode = Mode.Normal;
                }
            }
            catch
            {
            }
        }

        private static void TrySetBuiltinSpeaker(AudioManager manager)
        {
            try
            {
                if (!OperatingSystem.IsAndroidVersionAtLeast(31))
                    return;

                foreach (AudioDeviceInfo device in manager.AvailableCommunicationDevices)
                {
                    if (device != null && device.IsSink && device.Type == AudioDeviceType.BuiltinSpeaker)
                    {
                        manager.SetCommunicationDevice(device);
                        return;
                    }
                }
            }
            catch
            {
            }
        }

        private void RequestCallAudioFocus(AudioManager manager)
        {
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                {
                    var attrs = new AudioAttributes.Builder()
                        .SetUsage(AudioUsageKind.VoiceCommunication)
                        .SetContentType(AudioContentType.Speech)
                        .Build();
                    var request = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                        .SetAudioAttributes(attrs)
                        .SetAcceptsDelayedFocusGain(true)
                        .SetWillPauseWhenDucked(false)
                        .Build();
                    manager.RequestAudioFocus(request);
                    _audioFocusRequest = request;
                    return;
                }

#pragma warning disable CA1422
                manager.RequestAudioFocus(null, global::Android.Media.Stream.VoiceCall, AudioFocus.Gain);
#pragma warning restore CA1422
            }
            catch
            {
            }
        }

        private void AbandonCallAudioFocus(AudioManager manager)
        {
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(26) && _audioFocusRequest is AudioFocusRequestClass request)
                {
                    manager.AbandonAudioFocusRequest(request);
                    _audioFocusRequest = null;
                    return;
                }

#pragma warning disable CA1422
                manager.AbandonAudioFocus(null);
#pragma warning restore CA1422
            }
            catch
            {
            }

            _audioFocusRequest = null;
        }

        private static void BoostStreamVolume(AudioManager manager, global::Android.Media.Stream stream, ref int saved)
        {
            try
            {
                if (saved < 0)
                    saved = manager.GetStreamVolume(stream);
                int max = manager.GetStreamMaxVolume(stream);
                if (max > 0)
                    manager.SetStreamVolume(stream, max, 0);
            }
            catch
            {
            }
        }

        private static void RestoreStreamVolume(AudioManager manager, global::Android.Media.Stream stream, ref int saved)
        {
            try
            {
                if (saved >= 0)
                    manager.SetStreamVolume(stream, saved, 0);
            }
            catch
            {
            }

            saved = -1;
        }

        private static void ClearCommunicationMode(MainActivity activity)
        {
            try
            {
                var manager = activity?.GetSystemService(Context.AudioService) as AudioManager;
                if (manager == null)
                    return;

                manager.SpeakerphoneOn = false;
                manager.Mode = Mode.Normal;
            }
            catch
            {
            }
        }

        private void TryAcquireWakeLock(MainActivity activity)
        {
            try
            {
                if (_wakeLock != null && _wakeLock.IsHeld)
                    return;

                var power = activity?.GetSystemService(Context.PowerService) as PowerManager;
                if (power == null)
                    return;

                _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "ru.wcfchat.client:call");
                _wakeLock.SetReferenceCounted(false);
                _wakeLock.Acquire();
            }
            catch
            {
            }
        }

        private void ReleaseWakeLock()
        {
            try
            {
                if (_wakeLock != null && _wakeLock.IsHeld)
                    _wakeLock.Release();
            }
            catch
            {
            }

            try { _wakeLock?.Dispose(); } catch { }
            _wakeLock = null;
        }

        private void OnOpened(CameraDevice camera)
        {
            _camera = camera;
            var surfaces = new List<Surface> { _reader.Surface };
            camera.CreateCaptureSession(surfaces, new SessionCallback(this, camera), _cameraHandler);
        }

        private void OnSession(CameraCaptureSession session, CameraDevice camera)
        {
            _session = session;
            CaptureRequest.Builder request = camera.CreateCaptureRequest(CameraTemplate.Preview);
            request.AddTarget(_reader.Surface);
            try { request.Set(CaptureRequest.ControlAeTargetFpsRange, new global::Android.Util.Range(15, 20)); } catch { }
            session.SetRepeatingRequest(request.Build(), null, _cameraHandler);
        }

        private void OnFrame(Image image)
        {
            try
            {
                if (unchecked(System.Environment.TickCount - _lastJpegTicks) < VideoIntervalMs)
                    return;

                // Не копим очередь: если прошлый кадр ещё кодируется — пропускаем этот.
                if (Interlocked.CompareExchange(ref _encodeBusy, 1, 0) != 0)
                    return;

                if (!TryCopyNv21(image, out byte[] nv21, out int width, out int height))
                {
                    Interlocked.Exchange(ref _encodeBusy, 0);
                    return;
                }

                _lastJpegTicks = System.Environment.TickCount;
                Action<byte[]> sink = _onJpeg;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        // Один проход JPEG: поворот/зеркало в NV21, без decode→encode Bitmap.
                        byte[] oriented = OrientNv21(nv21, width, height, _jpegRotation, _frontFacing, out int ow, out int oh);
                        byte[] jpeg = EncodeNv21Jpeg(oriented, ow, oh);
                        if (jpeg != null)
                            sink?.Invoke(jpeg);
                    }
                    catch (Exception ex)
                    {
                        StatusChanged?.Invoke("Видео: ошибка камеры — " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _encodeBusy, 0);
                    }
                });
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _encodeBusy, 0);
                StatusChanged?.Invoke("Видео: ошибка камеры — " + ex.Message);
            }
            finally
            {
                image?.Close();
            }
        }

        private static string ChooseCameraId(Cam manager, bool preferFront, out bool frontFacing)
        {
            frontFacing = preferFront;
            string[] ids = manager.GetCameraIdList();
            if (ids == null || ids.Length == 0)
                return null;

            int want = (int)(preferFront ? LensFacing.Front : LensFacing.Back);
            string fallback = null;
            bool fallbackFront = false;
            foreach (string id in ids)
            {
                try
                {
                    CameraCharacteristics chars = manager.GetCameraCharacteristics(id);
                    var facing = (Integer)chars.Get(CameraCharacteristics.LensFacing);
                    if (facing == null)
                        continue;

                    bool isFront = facing.IntValue() == (int)LensFacing.Front;
                    if (facing.IntValue() == want)
                    {
                        frontFacing = isFront;
                        return id;
                    }

                    if (fallback == null)
                    {
                        fallback = id;
                        fallbackFront = isFront;
                    }
                }
                catch
                {
                }
            }

            if (fallback != null)
            {
                frontFacing = fallbackFront;
                return fallback;
            }

            frontFacing = false;
            return ids[0];
        }

        private void CaptureCameraOrientation(Cam manager, string cameraId, MainActivity activity)
        {
            _jpegRotation = 0;
            try
            {
                CameraCharacteristics chars = manager.GetCameraCharacteristics(cameraId);
                var sensor = (Integer)chars.Get(CameraCharacteristics.SensorOrientation);
                int sensorDegrees = sensor?.IntValue() ?? 0;
                int deviceDegrees = 0;
                try
                {
                    var rotation = activity?.WindowManager?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0;
                    deviceDegrees = rotation switch
                    {
                        SurfaceOrientation.Rotation90 => 90,
                        SurfaceOrientation.Rotation180 => 180,
                        SurfaceOrientation.Rotation270 => 270,
                        _ => 0
                    };
                }
                catch
                {
                }

                if (_frontFacing)
                    _jpegRotation = (sensorDegrees + deviceDegrees + 180) % 360;
                else
                    _jpegRotation = (sensorDegrees - deviceDegrees + 360) % 360;
            }
            catch
            {
                _jpegRotation = _frontFacing ? 90 : 90;
            }
        }

        private static global::Android.Util.Size ChoosePreviewSize(Cam manager, string cameraId)
        {
            var fallback = new global::Android.Util.Size(TargetWidth, TargetHeight);
            try
            {
                CameraCharacteristics chars = manager.GetCameraCharacteristics(cameraId);
                var map = (global::Android.Hardware.Camera2.Params.StreamConfigurationMap)chars.Get(CameraCharacteristics.ScalerStreamConfigurationMap);
                global::Android.Util.Size[] sizes = map?.GetOutputSizes((int)ImageFormatType.Yuv420888);
                global::Android.Util.Size best = null;
                int bestScore = int.MaxValue;
                if (sizes == null)
                    return fallback;

                const int maxPixels = 640 * 480;
                const int minPixels = 160 * 120;
                int targetPixels = TargetWidth * TargetHeight;
                foreach (global::Android.Util.Size size in sizes)
                {
                    int pixels = size.Width * size.Height;
                    if (pixels < minPixels || pixels > maxPixels)
                        continue;
                    if ((size.Width & 1) != 0 || (size.Height & 1) != 0)
                        continue;

                    int score = Math.Abs(size.Width - TargetWidth) + Math.Abs(size.Height - TargetHeight);
                    if (pixels > targetPixels)
                        score += (pixels - targetPixels) / 500;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = size;
                    }
                }

                return best ?? fallback;
            }
            catch
            {
                return fallback;
            }
        }

        private byte[] EncodeNv21Jpeg(byte[] nv21, int width, int height)
        {
            if (nv21 == null || width <= 0 || height <= 0)
                return null;

            var yuv = new YuvImage(nv21, ImageFormatType.Nv21, width, height, null);
            System.IO.MemoryStream stream = _jpegStream ??= new System.IO.MemoryStream(24 * 1024);
            stream.SetLength(0);
            stream.Position = 0;
            if (!yuv.CompressToJpeg(new Rect(0, 0, width, height), JpegQuality, stream))
                return null;

            if (stream.Length < 32 || stream.Length > 220 * 1024)
                return null;

            return stream.ToArray();
        }

        private byte[] _nv21Orient;

        private byte[] OrientNv21(byte[] src, int width, int height, int rotation, bool mirror, out int outW, out int outH)
        {
            outW = width;
            outH = height;
            if (src == null || width <= 0 || height <= 0)
                return src;

            byte[] work = src;
            int w = width;
            int h = height;

            if (mirror)
            {
                EnsureOrientBuffer(w * h + w * h / 2);
                MirrorNv21(work, _nv21Orient, w, h);
                work = _nv21Orient;
            }

            rotation = ((rotation % 360) + 360) % 360;
            if (rotation == 0)
            {
                outW = w;
                outH = h;
                return work;
            }

            int dstW = (rotation == 90 || rotation == 270) ? h : w;
            int dstH = (rotation == 90 || rotation == 270) ? w : h;
            var rotated = new byte[dstW * dstH + dstW * dstH / 2];
            RotateNv21(work, w, h, rotation, rotated);
            outW = dstW;
            outH = dstH;
            return rotated;
        }

        private void EnsureOrientBuffer(int size)
        {
            if (_nv21Orient == null || _nv21Orient.Length < size)
                _nv21Orient = new byte[size];
        }

        private static void MirrorNv21(byte[] src, byte[] dst, int width, int height)
        {
            int ySize = width * height;
            for (int row = 0; row < height; row++)
            {
                int rowStart = row * width;
                for (int col = 0; col < width; col++)
                    dst[rowStart + col] = src[rowStart + (width - 1 - col)];
            }

            int uvHeight = height / 2;
            for (int row = 0; row < uvHeight; row++)
            {
                int rowStart = ySize + row * width;
                for (int col = 0; col < width; col += 2)
                {
                    int srcCol = width - 2 - col;
                    dst[rowStart + col] = src[rowStart + srcCol];
                    dst[rowStart + col + 1] = src[rowStart + srcCol + 1];
                }
            }
        }

        private static void RotateNv21(byte[] src, int width, int height, int rotation, byte[] dst)
        {
            int ySize = width * height;
            if (rotation == 180)
            {
                for (int i = 0; i < ySize; i++)
                    dst[ySize - 1 - i] = src[i];
                for (int i = 0; i < ySize / 2; i += 2)
                {
                    dst[ySize + ySize / 2 - 2 - i] = src[ySize + i];
                    dst[ySize + ySize / 2 - 1 - i] = src[ySize + i + 1];
                }
                return;
            }

            int dstW = height;
            int dstH = width;
            bool rot90 = rotation == 90;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int srcIndex = y * width + x;
                    int dstX = rot90 ? height - 1 - y : y;
                    int dstY = rot90 ? x : width - 1 - x;
                    dst[dstY * dstW + dstX] = src[srcIndex];
                }
            }

            int srcUv = ySize;
            int dstUv = dstW * dstH;
            for (int y = 0; y < height / 2; y++)
            {
                for (int x = 0; x < width / 2; x++)
                {
                    int srcIndex = srcUv + (y * width) + x * 2;
                    int dstX = rot90 ? (height / 2 - 1 - y) : y;
                    int dstY = rot90 ? x : (width / 2 - 1 - x);
                    int dstIndex = dstUv + (dstY * dstW) + dstX * 2;
                    dst[dstIndex] = src[srcIndex];
                    dst[dstIndex + 1] = src[srcIndex + 1];
                }
            }
        }

        private bool TryCopyNv21(Image image, out byte[] nv21, out int width, out int height)
        {
            nv21 = null;
            width = 0;
            height = 0;
            if (image == null)
                return false;

            Image.Plane[] planes = image.GetPlanes();
            if (planes == null || planes.Length < 3)
                return false;

            width = image.Width;
            height = image.Height;
            if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
                return false;

            int ySize = width * height;
            int need = ySize + ySize / 2;
            _nv21Flip = !_nv21Flip;
            if (_nv21Flip)
            {
                if (_nv21A == null || _nv21A.Length < need)
                    _nv21A = new byte[need];
                nv21 = _nv21A;
            }
            else
            {
                if (_nv21B == null || _nv21B.Length < need)
                    _nv21B = new byte[need];
                nv21 = _nv21B;
            }

            ByteBuffer yBuffer = planes[0].Buffer;
            ByteBuffer uBuffer = planes[1].Buffer;
            ByteBuffer vBuffer = planes[2].Buffer;
            int yRowStride = planes[0].RowStride;
            int yPixelStride = planes[0].PixelStride;
            int uRowStride = planes[1].RowStride;
            int uPixelStride = planes[1].PixelStride;
            int vRowStride = planes[2].RowStride;
            int vPixelStride = planes[2].PixelStride;

            int pos = 0;
            if (yPixelStride == 1)
            {
                for (int row = 0; row < height; row++)
                {
                    yBuffer.Position(row * yRowStride);
                    yBuffer.Get(nv21, pos, width);
                    pos += width;
                }
            }
            else
            {
                CopyPlaneSparse(yBuffer, yRowStride, yPixelStride, width, height, nv21, ref pos);
            }

            // NV21 = YYYY + interleaved VUVU…
            for (int row = 0; row < height / 2; row++)
            {
                int vRow = row * vRowStride;
                int uRow = row * uRowStride;
                for (int col = 0; col < width / 2; col++)
                {
                    nv21[pos++] = (byte)vBuffer.Get(vRow + col * vPixelStride);
                    nv21[pos++] = (byte)uBuffer.Get(uRow + col * uPixelStride);
                }
            }

            return true;
        }

        private void CopyPlaneSparse(ByteBuffer buffer, int rowStride, int pixelStride, int width, int height, byte[] dest, ref int pos)
        {
            int length = buffer.Capacity();
            EnsurePlaneScratch(length);
            buffer.Rewind();
            int got = Math.Min(length, buffer.Remaining());
            buffer.Get(_planeScratch, 0, got);
            for (int row = 0; row < height; row++)
            {
                int rowStart = row * rowStride;
                for (int col = 0; col < width; col++)
                    dest[pos++] = _planeScratch[rowStart + col * pixelStride];
            }
        }

        private void EnsurePlaneScratch(int size)
        {
            if (_planeScratch == null || _planeScratch.Length < size)
                _planeScratch = new byte[size];
        }

        private sealed class ImageListener : Java.Lang.Object, ImageReader.IOnImageAvailableListener
        {
            private readonly AndroidCallDevices _owner;

            public ImageListener(AndroidCallDevices owner) => _owner = owner;

            public void OnImageAvailable(ImageReader reader)
            {
                Image image = null;
                try
                {
                    image = reader.AcquireLatestImage();
                    if (image != null)
                        _owner.OnFrame(image);
                }
                catch
                {
                    image?.Close();
                }
            }
        }

        private sealed class OpenCallback : CameraDevice.StateCallback
        {
            private readonly AndroidCallDevices _owner;

            public OpenCallback(AndroidCallDevices owner) => _owner = owner;

            public override void OnOpened(CameraDevice camera) => _owner.OnOpened(camera);

            public override void OnDisconnected(CameraDevice camera) => camera.Close();

            public override void OnError(CameraDevice camera, CameraError error)
            {
                camera.Close();
                _owner.StatusChanged?.Invoke("Видео: камера недоступна.");
            }
        }

        private sealed class SessionCallback : CameraCaptureSession.StateCallback
        {
            private readonly AndroidCallDevices _owner;
            private readonly CameraDevice _camera;

            public SessionCallback(AndroidCallDevices owner, CameraDevice camera)
            {
                _owner = owner;
                _camera = camera;
            }

            public override void OnConfigured(CameraCaptureSession session) => _owner.OnSession(session, _camera);

            public override void OnConfigureFailed(CameraCaptureSession session) =>
                _owner.StatusChanged?.Invoke("Видео: не удалось открыть камеру.");
        }
    }

    public static class AndroidPermissions
    {
        private const int Code = 4401;
        private static TaskCompletionSource<bool> _pending;

        public static MainActivity Activity { get; set; }

        public static Task EnsureAsync(string permission)
        {
            MainActivity activity = Activity;
            if (activity == null)
                return Task.FromException(new InvalidOperationException("Нет окна приложения."));

            if (activity.CheckSelfPermission(permission) == Permission.Granted)
                return Task.CompletedTask;

            var source = new TaskCompletionSource<bool>();
            _pending = source;
            activity.RunOnUiThread(() => activity.RequestPermissions(new[] { permission }, Code));
            return source.Task.ContinueWith(task =>
            {
                if (!task.Result)
                    throw new InvalidOperationException("Нужно разрешение на микрофон или камеру.");
            });
        }

        public static void Complete(int requestCode, Permission[] grantResults)
        {
            if (requestCode != Code)
                return;

            bool granted = grantResults != null && grantResults.Length > 0 && grantResults.All(item => item == Permission.Granted);
            _pending?.TrySetResult(granted);
        }
    }
}
