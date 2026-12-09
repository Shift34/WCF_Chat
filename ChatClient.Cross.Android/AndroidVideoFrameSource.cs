using Android.Hardware;
using ChatClient;
using AndroidCamera = Android.Hardware.Camera;

namespace ChatClient.Cross.Android
{
#pragma warning disable CS0618
    /// <summary>Front camera JPEG frames for P2P video (legacy Camera API).</summary>
    public sealed class AndroidVideoFrameSource : IVideoFrameSource, IDisposable
    {
        private const int TargetWidth = 320;
        private const int TargetHeight = 240;

        private AndroidCamera _camera;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private volatile bool _running;
        private Thread _repeatThread;
        private PictureHandler _handler;

        public event Action<byte[]> FrameCaptured;

        public bool IsAvailable { get; private set; }

        public void Start()
        {
            if (_running)
                return;

            int id = FindFrontCameraId();
            if (id < 0)
            {
                IsAvailable = false;
                return;
            }

            _camera = AndroidCamera.Open(id);
            if (_camera == null)
            {
                IsAvailable = false;
                return;
            }

            _handler = new PictureHandler(this);
            var parameters = _camera.GetParameters();
            parameters.SetPictureSize(TargetWidth, TargetHeight);
            parameters.JpegQuality = 72;
            if (parameters.SupportedFocusModes?.Contains(AndroidCamera.Parameters.FocusModeContinuousPicture) == true)
                parameters.FocusMode = AndroidCamera.Parameters.FocusModeContinuousPicture;
            _camera.SetParameters(parameters);
            _camera.StartPreview();
            _running = true;
            IsAvailable = true;
            _repeatThread = new Thread(CaptureLoop) { IsBackground = true, Name = "chat-video-cap" };
            _repeatThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { _repeatThread?.Join(800); } catch { }
            _repeatThread = null;
            try
            {
                _camera?.StopPreview();
                _camera?.Release();
            }
            catch { }
            _camera = null;
            _handler = null;
            IsAvailable = false;
        }

        private void CaptureLoop()
        {
            while (_running && _camera != null && _handler != null)
            {
                try
                {
                    if (_gate.Wait(0))
                    {
                        _camera.TakePicture(null, null, _handler);
                    }
                    else
                    {
                        Thread.Sleep(40);
                    }
                }
                catch
                {
                    try { _gate.Release(); } catch { }
                    Thread.Sleep(120);
                }
                Thread.Sleep(100);
            }
        }

        internal void OnPictureTaken(byte[] data)
        {
            try
            {
                if (data != null && data.Length > 0)
                    FrameCaptured?.Invoke(data);
            }
            finally
            {
                try
                {
                    if (_running && _camera != null)
                        _camera.StartPreview();
                }
                catch { }
                try { _gate.Release(); } catch { }
            }
        }

        private static int FindFrontCameraId()
        {
            int count = AndroidCamera.NumberOfCameras;
            for (int i = 0; i < count; i++)
            {
                var info = new AndroidCamera.CameraInfo();
                AndroidCamera.GetCameraInfo(i, info);
                if (info.Facing == CameraFacing.Front)
                    return i;
            }

            return count > 0 ? 0 : -1;
        }

        public void Dispose() => Stop();

        private sealed class PictureHandler : Java.Lang.Object, AndroidCamera.IPictureCallback
        {
            private readonly AndroidVideoFrameSource _owner;
            public PictureHandler(AndroidVideoFrameSource owner) => _owner = owner;
            public void OnPictureTaken(byte[] data, AndroidCamera camera) => _owner.OnPictureTaken(data);
        }
    }
#pragma warning restore CS0618
}