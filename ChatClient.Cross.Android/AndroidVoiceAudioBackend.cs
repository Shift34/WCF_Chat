using Android.Media;
using ChatClient;
using System.Collections.Concurrent;

namespace ChatClient.Cross.Android
{
    public sealed class AndroidVoiceAudioBackend : IVoiceAudioBackend
    {
        private const int SampleRate = 16000;
        private const ChannelIn ChannelsIn = ChannelIn.Mono;
        private const Encoding PcmEncoding = Encoding.Pcm16bit;
        private const ChannelOut ChannelsOut = ChannelOut.Mono;

        private AudioRecord _record;
        private AudioTrack _track;
        private Thread _captureThread;
        private Thread _playbackThread;
        private volatile bool _capturing;
        private volatile bool _playing;
        private readonly ConcurrentQueue<byte[]> _playbackQueue = new();
        private int _bufferedBytes;
        private float _volume = 1f;
        private readonly object _bufferLock = new();

        public event Action<byte[], int> CaptureDataAvailable;

        public int BufferedPlaybackBytes
        {
            get { lock (_bufferLock) return _bufferedBytes; }
        }

        public void StartCapture()
        {
            if (_capturing)
                return;

            int minBuf = AudioRecord.GetMinBufferSize(SampleRate, ChannelsIn, PcmEncoding);
            if (minBuf <= 0)
                minBuf = SampleRate * 2;

            _record = new AudioRecord(
                AudioSource.Mic,
                SampleRate,
                ChannelsIn,
                PcmEncoding,
                Math.Max(minBuf * 2, 1280));

            if (_record.State != global::Android.Media.State.Initialized)
            {
                _record.Release();
                _record = null;
                return;
            }

            _capturing = true;
            _record.StartRecording();
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "chat-voice-cap" };
            _captureThread.Start();
        }

        public void StopCapture()
        {
            _capturing = false;
            try { _captureThread?.Join(500); } catch { }
            _captureThread = null;
            try
            {
                _record?.Stop();
                _record?.Release();
            }
            catch { }
            _record = null;
        }

        private void CaptureLoop()
        {
            byte[] buffer = new byte[640];
            while (_capturing && _record != null)
            {
                int read = _record.Read(buffer, 0, buffer.Length);
                if (read > 0)
                    CaptureDataAvailable?.Invoke(buffer, read);
            }
        }

        public void EnqueuePlayback(byte[] pcm16Mono)
        {
            if (pcm16Mono == null || pcm16Mono.Length == 0)
                return;

            byte[] copy = new byte[pcm16Mono.Length];
            Buffer.BlockCopy(pcm16Mono, 0, copy, 0, pcm16Mono.Length);
            _playbackQueue.Enqueue(copy);
            lock (_bufferLock)
                _bufferedBytes += copy.Length;
        }

        public void ClearPlayback()
        {
            while (_playbackQueue.TryDequeue(out _))
            {
            }

            lock (_bufferLock)
                _bufferedBytes = 0;
        }

        public void StartPlayback()
        {
            if (_playing)
                return;

            int minBuf = AudioTrack.GetMinBufferSize(SampleRate, ChannelsOut, PcmEncoding);
            if (minBuf <= 0)
                minBuf = SampleRate * 2;

            _track = new AudioTrack(
                global::Android.Media.Stream.Music,
                SampleRate,
                ChannelsOut,
                PcmEncoding,
                Math.Max(minBuf * 2, 1280),
                AudioTrackMode.Stream);

            if (_track.State != global::Android.Media.AudioTrackState.Initialized)
            {
                _track.Release();
                _track = null;
                return;
            }

            _playing = true;
            _track.Play();
            _playbackThread = new Thread(PlaybackLoop) { IsBackground = true, Name = "chat-voice-play" };
            _playbackThread.Start();
        }

        public void StopPlayback()
        {
            _playing = false;
            try { _playbackThread?.Join(500); } catch { }
            _playbackThread = null;
            try
            {
                _track?.Stop();
                _track?.Release();
            }
            catch { }
            _track = null;
            ClearPlayback();
        }

        private void PlaybackLoop()
        {
            while (_playing)
            {
                if (!_playbackQueue.TryDequeue(out byte[] chunk))
                {
                    Thread.Sleep(5);
                    continue;
                }

                lock (_bufferLock)
                    _bufferedBytes = Math.Max(0, _bufferedBytes - chunk.Length);

                if (_track != null)
                {
                    if (_volume < 0.99f || _volume > 1.01f)
                        ScaleVolume(chunk, _volume);
                    _track.Write(chunk, 0, chunk.Length);
                }
            }
        }

        private static void ScaleVolume(byte[] pcm, float volume)
        {
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                short sample = (short)(pcm[i] | (pcm[i + 1] << 8));
                sample = (short)Math.Clamp(sample * volume, short.MinValue, short.MaxValue);
                pcm[i] = (byte)sample;
                pcm[i + 1] = (byte)(sample >> 8);
            }
        }

        public void SetVolume(float volume01) => _volume = Math.Clamp(volume01, 0f, 1f);

        public void Dispose()
        {
            StopCapture();
            StopPlayback();
        }
    }
}