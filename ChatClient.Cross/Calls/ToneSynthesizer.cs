namespace ChatClient.Cross
{
    public sealed class ToneSynthesizer
    {
        private readonly double[] _frequencies;
        private readonly double[] _cadence;
        private readonly double[] _phase;
        private readonly double _gain;
        private readonly int _rate;
        private int _cadenceIndex;
        private int _cadenceSamplesLeft;

        public int SampleRate => _rate;

        public ToneSynthesizer(double[] frequencies, double[] cadenceSeconds, double gain, int sampleRate = 16000)
        {
            _frequencies = frequencies;
            _cadence = cadenceSeconds;
            _gain = gain;
            _rate = sampleRate;
            _phase = new double[frequencies.Length];
            StartSegment(0);
        }

        public void Read(byte[] buffer, int offset, int count)
        {
            int samples = count / 2;
            for (int n = 0; n < samples; n++)
            {
                if (_cadenceSamplesLeft <= 0)
                {
                    _cadenceIndex = (_cadenceIndex + 1) % _cadence.Length;
                    StartSegment(_cadenceIndex);
                }

                float sample = 0f;
                if ((_cadenceIndex % 2) == 0)
                {
                    for (int i = 0; i < _frequencies.Length; i++)
                    {
                        sample += (float)(Math.Sin(_phase[i]) * _gain / _frequencies.Length);
                        _phase[i] += 2.0 * Math.PI * _frequencies[i] / _rate;
                        if (_phase[i] > 2.0 * Math.PI)
                            _phase[i] -= 2.0 * Math.PI;
                    }
                }

                short pcm = (short)Math.Clamp(sample * short.MaxValue, short.MinValue, short.MaxValue);
                buffer[offset + n * 2] = (byte)(pcm & 0xff);
                buffer[offset + n * 2 + 1] = (byte)((pcm >> 8) & 0xff);
                _cadenceSamplesLeft--;
            }
        }

        private void StartSegment(int index)
        {
            _cadenceSamplesLeft = Math.Max(1, (int)(_cadence[index] * _rate));
        }
    }
}
