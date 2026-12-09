using AForge.Video;
using AForge.Video.DirectShow;
using ChatClient;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace ChatClient.Cross.Desktop
{
    public sealed class WindowsVideoFrameSource : IVideoFrameSource, IDisposable
    {
        private const int MaxWidth = 640;
        private const int MaxHeight = 480;
        private const long JpegQuality = 58L;
        private VideoCaptureDevice _camera;

        public event Action<byte[]> FrameCaptured;

        public bool IsAvailable { get; private set; }

        public void Start()
        {
            if (_camera != null)
                return;

            var devices = new FilterInfoCollection(FilterCategory.VideoInputDevice);
            if (devices.Count == 0)
            {
                IsAvailable = false;
                return;
            }

            _camera = new VideoCaptureDevice(devices[0].MonikerString);
            VideoCapabilities mode = ChooseMode(_camera.VideoCapabilities);
            if (mode != null)
                _camera.VideoResolution = mode;
            _camera.NewFrame += OnNewFrame;
            _camera.Start();
            IsAvailable = true;
        }

        public void Stop()
        {
            if (_camera == null)
                return;

            _camera.NewFrame -= OnNewFrame;
            try
            {
                _camera.SignalToStop();
                _camera.WaitForStop();
            }
            catch
            {
            }

            _camera = null;
            IsAvailable = false;
        }

        private void OnNewFrame(object sender, NewFrameEventArgs eventArgs)
        {
            try
            {
                using Bitmap frame = (Bitmap)eventArgs.Frame.Clone();
                using Bitmap scaled = Fit(frame, MaxWidth, MaxHeight);
                FrameCaptured?.Invoke(EncodeJpeg(scaled, JpegQuality));
            }
            catch
            {
            }
        }

        public void Dispose() => Stop();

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
                if (mode.AverageFrameRate < 12 || mode.AverageFrameRate > 30)
                    score += 400;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = mode;
                }
            }

            return best ?? modes[0];
        }

        private static Bitmap Fit(Bitmap source, int maxWidth, int maxHeight)
        {
            double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
            if (scale > 1)
                scale = 1;
            int width = Math.Max(2, (int)Math.Round(source.Width * scale));
            int height = Math.Max(2, (int)Math.Round(source.Height * scale));
            if (width == source.Width && height == source.Height)
                return (Bitmap)source.Clone();

            var dest = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(dest))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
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

            using var stream = new MemoryStream();
            if (codec == null)
            {
                bitmap.Save(stream, ImageFormat.Jpeg);
                return stream.ToArray();
            }

            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            bitmap.Save(stream, codec, parameters);
            return stream.ToArray();
        }
    }
}