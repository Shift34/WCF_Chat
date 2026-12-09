using Android;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.OS;
using Android.Views;
using ChatClient.Cross;
using Java.Nio;
using Math = System.Math;
using System.Collections.Concurrent;
using CameraError = Android.Hardware.Camera2.CameraError;
using Cam = Android.Hardware.Camera2.CameraManager;

namespace ChatClient.Cross.Android
{
    public sealed class AndroidCallDevices : ICallDevices
    {
        private const int Rate = 16000;
        private const int FrameBytes = Rate * 2 / 50;

        private AudioRecord _recorder;
        private AudioTrack _speaker;
        private Thread _captureThread;
        private Thread _playThread;
        private volatile bool _capture;
        private volatile bool _play;
        private Action<byte[], int> _onPcm;
        private Action<byte[]> _onJpeg;
        private readonly ConcurrentQueue<byte[]> _playQueue = new ConcurrentQueue<byte[]>();
        private int _queuedBytes;
        private HandlerThread _cameraThread;
        private Handler _cameraHandler;
        private ImageReader _reader;
        private CameraDevice _camera;
        private CameraCaptureSession _session;
        private ImageListener _imageListener;
        private OpenCallback _openCallback;
        private int _lastJpegTicks;
        private AudioTrack _toneTrack;
        private Thread _toneThread;
        private volatile bool _toneRun;

        public event Action<string> StatusChanged;

        public Task PrepareAudioAsync() => AndroidPermissions.EnsureAsync(Manifest.Permission.RecordAudio);

        public Task PrepareCameraAsync() => AndroidPermissions.EnsureAsync(Manifest.Permission.Camera);

        public void StartCapture(Action<byte[], int> onPcm)
        {
            StopCapture();
            _onPcm = onPcm;
            var encoding = global::Android.Media.Encoding.Pcm16bit;
            int min = AudioRecord.GetMinBufferSize(Rate, ChannelIn.Mono, encoding);
            int size = Math.Max(min, FrameBytes * 4);
            _recorder = new AudioRecord(AudioSource.Mic, Rate, ChannelIn.Mono, encoding, size);
            if (_recorder.State != global::Android.Media.State.Initialized)
                throw new InvalidOperationException("Микрофон не открылся.");

            _capture = true;
            _recorder.StartRecording();
            _captureThread = new Thread(CaptureLoop) { IsBackground = true };
            _captureThread.Start();
        }

        public void StopCapture()
        {
            _capture = false;
            try { _recorder?.Stop(); } catch { }
            _recorder?.Release();
            _recorder?.Dispose();
            _recorder = null;
            _captureThread?.Join(400);
            _captureThread = null;
        }

        public void PreparePlayback()
        {
            StopPlayback();
            int min = AudioTrack.GetMinBufferSize(Rate, ChannelOut.Mono, global::Android.Media.Encoding.Pcm16bit);
            int size = Math.Max(min, FrameBytes * 8);
            _speaker = new AudioTrack(
                global::Android.Media.Stream.Music,
                Rate,
                ChannelOut.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                size,
                AudioTrackMode.Stream);
            _speaker.Play();
            _play = true;
            _playThread = new Thread(PlayLoop) { IsBackground = true };
            _playThread.Start();
            TrySpeakerphone();
        }

        public void Play()
        {
        }

        public void StopPlayback()
        {
            _play = false;
            while (_playQueue.TryDequeue(out _))
            {
            }

            _queuedBytes = 0;
            try { _speaker?.Stop(); } catch { }
            _speaker?.Release();
            _speaker?.Dispose();
            _speaker = null;
            _playThread?.Join(400);
            _playThread = null;
        }

        public void SetVolume(float volume)
        {
            try { _speaker?.SetVolume(Math.Clamp(volume, 0f, 1f)); } catch { }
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

        public int BufferedBytes => _queuedBytes;

        public void AddSamples(byte[] pcm, int count)
        {
            if (!_play || pcm == null || count <= 0)
                return;

            var copy = new byte[count];
            System.Buffer.BlockCopy(pcm, 0, copy, 0, count);
            _playQueue.Enqueue(copy);
            Interlocked.Add(ref _queuedBytes, count);
        }

        public void ClearPlayback()
        {
            while (_playQueue.TryDequeue(out byte[] chunk))
                Interlocked.Add(ref _queuedBytes, -chunk.Length);
        }

        public void StartCamera(Action<byte[]> onJpeg)
        {
            StopCamera();
            _onJpeg = onJpeg;
            var activity = AndroidPermissions.Activity;
            if (activity == null)
                throw new InvalidOperationException("Камера недоступна.");

            _cameraThread = new HandlerThread("chat-camera");
            _cameraThread.Start();
            _cameraHandler = new Handler(_cameraThread.Looper);
            var manager = (Cam)activity.GetSystemService(Context.CameraService);
            string[] ids = manager.GetCameraIdList();
            if (ids == null || ids.Length == 0)
                throw new InvalidOperationException("Камера не найдена.");

            global::Android.Util.Size size = ChooseJpegSize(manager, ids[0]);
            _reader = ImageReader.NewInstance(size.Width, size.Height, ImageFormatType.Jpeg, 2);
            _imageListener = new ImageListener(this);
            _reader.SetOnImageAvailableListener(_imageListener, _cameraHandler);
            _openCallback = new OpenCallback(this);
            manager.OpenCamera(ids[0], _openCallback, _cameraHandler);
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
            _cameraThread = null;
            _cameraHandler = null;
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

        private void PlayLoop()
        {
            while (_play)
            {
                if (!_playQueue.TryDequeue(out byte[] chunk))
                {
                    Thread.Sleep(5);
                    continue;
                }

                Interlocked.Add(ref _queuedBytes, -chunk.Length);
                try { _speaker?.Write(chunk, 0, chunk.Length); } catch { }
            }
        }

        private void TrySpeakerphone()
        {
            try
            {
                var activity = AndroidPermissions.Activity;
                var manager = activity?.GetSystemService(Context.AudioService) as AudioManager;
                if (manager == null)
                    return;

                manager.Mode = Mode.InCommunication;
                manager.SpeakerphoneOn = true;
            }
            catch
            {
            }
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
            request.Set(CaptureRequest.JpegQuality, (sbyte)75);
            session.SetRepeatingRequest(request.Build(), null, _cameraHandler);
        }

        private void OnFrame(Image image)
        {
            try
            {
                if (unchecked(System.Environment.TickCount - _lastJpegTicks) < 33)
                    return;

                byte[] jpeg = ReadJpeg(image);
                if (jpeg == null)
                    return;

                _lastJpegTicks = System.Environment.TickCount;
                _onJpeg?.Invoke(jpeg);
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("Видео: ошибка камеры — " + ex.Message);
            }
            finally
            {
                image?.Close();
            }
        }

        private static global::Android.Util.Size ChooseJpegSize(Cam manager, string cameraId)
        {
            var fallback = new global::Android.Util.Size(640, 480);
            try
            {
                CameraCharacteristics chars = manager.GetCameraCharacteristics(cameraId);
                var map = (global::Android.Hardware.Camera2.Params.StreamConfigurationMap)chars.Get(CameraCharacteristics.ScalerStreamConfigurationMap);
                global::Android.Util.Size[] sizes = map?.GetOutputSizes((int)ImageFormatType.Jpeg);
                global::Android.Util.Size best = null;
                int bestScore = int.MaxValue;
                if (sizes == null)
                    return fallback;

                foreach (global::Android.Util.Size size in sizes)
                {
                    int pixels = size.Width * size.Height;
                    if (pixels < 320 * 240 || pixels > 1280 * 720)
                        continue;

                    int score = Math.Abs(size.Width - 640) + Math.Abs(size.Height - 480);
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

        private static byte[] ReadJpeg(Image image)
        {
            Image.Plane[] planes = image.GetPlanes();
            if (planes == null || planes.Length == 0)
                return null;

            ByteBuffer buffer = planes[0].Buffer;
            int length = buffer?.Remaining() ?? 0;
            if (length < 4 || length > 180 * 1024)
                return null;

            byte[] jpeg = new byte[length];
            buffer.Get(jpeg);
            return jpeg;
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
