using ChatClient.Cross;
using NAudio.Wave;
using OpenCvSharp;

namespace ChatClient.Cross.Desktop
{
    public sealed class DesktopCallDevices : ICallDevices
    {
        private WaveInEvent _microphone;
        private WaveOutEvent _speaker;
        private BufferedWaveProvider _playback;
        private Action<byte[], int> _onPcm;
        private Action<byte[]> _onJpeg;
        private Thread _cameraThread;
        private CancellationTokenSource _cameraCts;
        private int _lastCameraTicks;
        private WaveOutEvent _tone;
        private readonly object _toneLock = new object();

        public event Action<string> StatusChanged;

        public Task PrepareAudioAsync()
        {
            if (!OperatingSystem.IsWindows())
                return Task.FromException(new PlatformNotSupportedException("Микрофон в desktop-клиенте работает на Windows."));

            return Task.CompletedTask;
        }

        public Task PrepareCameraAsync()
        {
            if (!OperatingSystem.IsWindows())
                return Task.FromException(new PlatformNotSupportedException("Камера в desktop-клиенте работает на Windows."));

            return Task.CompletedTask;
        }

        public void StartCapture(Action<byte[], int> onPcm)
        {
            StopCapture();
            _onPcm = onPcm;
            var format = new WaveFormat(16000, 16, 1);
            _microphone = new WaveInEvent
            {
                WaveFormat = format,
                BufferMilliseconds = 20,
                NumberOfBuffers = 4
            };
            _microphone.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded > 0)
                    _onPcm?.Invoke(e.Buffer, e.BytesRecorded);
            };
            _microphone.StartRecording();
        }

        public void StopCapture()
        {
            try { _microphone?.StopRecording(); } catch { }
            _microphone?.Dispose();
            _microphone = null;
        }

        public void PreparePlayback()
        {
            StopPlayback();
            var format = new WaveFormat(16000, 16, 1);
            _playback = new BufferedWaveProvider(format)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
                BufferLength = 16000 * 2 / 1000 * 240
            };
            _speaker = new WaveOutEvent
            {
                DesiredLatency = 60,
                NumberOfBuffers = 3
            };
            _speaker.Init(_playback);
        }

        public void Play()
        {
            if (_speaker != null && _speaker.PlaybackState != PlaybackState.Playing)
                _speaker.Play();
        }

        public void StopPlayback()
        {
            try { _speaker?.Stop(); } catch { }
            _speaker?.Dispose();
            _speaker = null;
            _playback = null;
        }

        public void SetVolume(float volume)
        {
            if (_speaker != null)
                _speaker.Volume = Math.Clamp(volume, 0f, 1f);
        }

        public int BufferedBytes => _playback?.BufferedBytes ?? 0;

        public void AddSamples(byte[] pcm, int count)
        {
            if (_playback == null || pcm == null || count <= 0)
                return;

            _playback.AddSamples(pcm, 0, count);
        }

        public void ClearPlayback()
        {
            try { _playback?.ClearBuffer(); } catch { }
        }

        public void StartCamera(Action<byte[]> onJpeg)
        {
            StopCamera();
            _onJpeg = onJpeg;
            _cameraCts = new CancellationTokenSource();
            CancellationToken token = _cameraCts.Token;
            _cameraThread = new Thread(() => CameraLoop(token)) { IsBackground = true };
            _cameraThread.Start();
        }

        public void StartTone(double[] frequencies, double[] cadenceSeconds, double gain)
        {
            lock (_toneLock)
            {
                StopToneUnlocked();
                var synth = new ToneSynthesizer(frequencies, cadenceSeconds, gain);
                _tone = new WaveOutEvent { DesiredLatency = 80 };
                _tone.Init(new ToneWaveProvider(synth));
                _tone.Play();
            }
        }

        public void StopTone()
        {
            lock (_toneLock)
                StopToneUnlocked();
        }

        private void StopToneUnlocked()
        {
            if (_tone == null)
                return;

            try { _tone.Stop(); } catch { }
            _tone.Dispose();
            _tone = null;
        }

        public void StopCamera()
        {
            try { _cameraCts?.Cancel(); } catch { }
            if (_cameraThread != null && _cameraThread.IsAlive)
                _cameraThread.Join(800);
            _cameraThread = null;
            _cameraCts?.Dispose();
            _cameraCts = null;
        }

        private void CameraLoop(CancellationToken token)
        {
            VideoCapture capture = null;
            try
            {
                capture = new VideoCapture(0);
                if (!capture.IsOpened())
                {
                    StatusChanged?.Invoke("Видео: камера не найдена");
                    return;
                }

                capture.Set(VideoCaptureProperties.FrameWidth, 640);
                capture.Set(VideoCaptureProperties.FrameHeight, 480);
                using var frame = new Mat();
                using var scaled = new Mat();
                while (!token.IsCancellationRequested)
                {
                    if (!capture.Read(frame) || frame.Empty())
                    {
                        Thread.Sleep(30);
                        continue;
                    }

                    if (unchecked(Environment.TickCount - _lastCameraTicks) < 33)
                        continue;

                    _lastCameraTicks = Environment.TickCount;
                    Cv2.Resize(frame, scaled, new OpenCvSharp.Size(640, 480));
                    if (Cv2.ImEncode(".jpg", scaled, out byte[] jpeg, new[] { (int)ImwriteFlags.JpegQuality, 80 }))
                        _onJpeg?.Invoke(jpeg);
                }
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("Видео: ошибка камеры — " + ex.Message);
            }
            finally
            {
                capture?.Release();
                capture?.Dispose();
            }
        }

        private sealed class ToneWaveProvider : IWaveProvider
        {
            private readonly ToneSynthesizer _synth;

            public ToneWaveProvider(ToneSynthesizer synth) => _synth = synth;

            public WaveFormat WaveFormat { get; } = new WaveFormat(16000, 16, 1);

            public int Read(byte[] buffer, int offset, int count)
            {
                _synth.Read(buffer, offset, count);
                return count;
            }
        }
    }
}
