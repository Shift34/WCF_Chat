using System;

namespace ChatClient
{
    /// <summary>Platform microphone/speaker (NAudio on desktop, AudioRecord/AudioTrack on Android).</summary>
    public interface IVoiceAudioBackend : IDisposable
    {
        event Action<byte[], int> CaptureDataAvailable;

        void StartCapture();
        void StopCapture();

        void EnqueuePlayback(byte[] pcm16Mono);
        void ClearPlayback();
        int BufferedPlaybackBytes { get; }
        void StartPlayback();
        void StopPlayback();
        void SetVolume(float volume01);
    }
}