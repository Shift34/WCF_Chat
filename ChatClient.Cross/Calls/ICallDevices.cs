namespace ChatClient.Cross
{
    public interface ICallDevices
    {
        event Action<string> StatusChanged;

        Task PrepareAudioAsync();
        Task PrepareCameraAsync();

        void StartCapture(Action<byte[], int> onPcm);
        void StopCapture();

        void PreparePlayback();
        void Play();
        void StopPlayback();
        void SetVolume(float volume);
        int BufferedBytes { get; }
        void AddSamples(byte[] pcm, int count);
        void ClearPlayback();

        void StartCamera(Action<byte[]> onJpeg);
        void StopCamera();
        void SwitchCamera();

        void StartTone(double[] frequencies, double[] cadenceSeconds, double gain);
        void StopTone();

        void SetCallActive(bool active);
    }

    public static class CallDevices
    {
        public static ICallDevices Shared { get; set; } = new NullCallDevices();
    }

    public sealed class NullCallDevices : ICallDevices
    {
        public event Action<string> StatusChanged { add { } remove { } }

        public Task PrepareAudioAsync() => Task.FromException(new InvalidOperationException("Микрофон не подключён."));
        public Task PrepareCameraAsync() => Task.FromException(new InvalidOperationException("Камера не подключена."));
        public void StartCapture(Action<byte[], int> onPcm) { }
        public void StopCapture() { }
        public void PreparePlayback() { }
        public void Play() { }
        public void StopPlayback() { }
        public void SetVolume(float volume) { }
        public int BufferedBytes => 0;
        public void AddSamples(byte[] pcm, int count) { }
        public void ClearPlayback() { }
        public void StartCamera(Action<byte[]> onJpeg) { }
        public void StopCamera() { }
        public void SwitchCamera() { }
        public void StartTone(double[] frequencies, double[] cadenceSeconds, double gain) { }
        public void StopTone() { }
        public void SetCallActive(bool active) { }
    }
}
