using NAudio.Dsp;
using NAudio.Wave;

namespace SimulAudio.Services
{
    /// <summary>
    /// Sample-rate converter built on the same WDL resampler NAudio's stock
    /// WdlResamplingSampleProvider uses, but with sinc-based filtering enabled.
    ///
    /// Stock WdlResamplingSampleProvider calls SetMode(true, 2, false) - the
    /// third argument is "sinc", which it leaves off. That falls back to linear
    /// interpolation between input samples, which is audibly poor on music.
    /// We flip sinc on, which uses a windowed-sinc kernel and is comparable to
    /// MediaFoundationResampler at quality ~50-60.
    ///
    /// Stays pure managed code, so the WASAPI render thread doesn't have to
    /// cross COM/MFT boundaries on every Read - the source of the 0x80131506 /
    /// 0xc0000005 / 0xc0000409 fast-fails we hit with MediaFoundationResampler.
    /// </summary>
    public class HighQualityResamplingSampleProvider : ISampleProvider
    {
        private readonly WdlResampler _resampler;
        private readonly WaveFormat _outputFormat;
        private readonly ISampleProvider _source;
        private readonly int _channels;

        public WaveFormat WaveFormat => _outputFormat;

        // Default WDL sinc filter is 64 taps. Bumping to 256 trades CPU for
        // appreciably cleaner high-frequency response. 512 is also viable if
        // 256 still isn't enough.
        public const int DefaultSincFilterTaps = 256;

        public HighQualityResamplingSampleProvider(ISampleProvider source, int newSampleRate)
            : this(source, newSampleRate, DefaultSincFilterTaps) { }

        public HighQualityResamplingSampleProvider(ISampleProvider source, int newSampleRate, int sincFilterTaps)
        {
            _channels = source.WaveFormat.Channels;
            _outputFormat = WaveFormat.CreateIeeeFloatWaveFormat(newSampleRate, _channels);
            _source = source;

            _resampler = new WdlResampler();
            // SetMode(interp, filtercnt, sinc, sincsize, sincinterpsize)
            // sinc=true selects windowed-sinc kernel; sincsize=N is filter length in taps.
            _resampler.SetMode(true, 2, true, sincFilterTaps);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(false); // output-driven: caller asks for N frames, we ask source for what we need
            _resampler.SetRates(source.WaveFormat.SampleRate, newSampleRate);

            System.Diagnostics.Debug.WriteLine(
                $"[Resampler] {source.WaveFormat.SampleRate}Hz -> {newSampleRate}Hz, sinc filter taps={sincFilterTaps}, channels={_channels}");
        }

        public int Read(float[] buffer, int offset, int sampleCount)
        {
            int framesRequested = sampleCount / _channels;
            int inNeeded = _resampler.ResamplePrepare(framesRequested, _channels, out var inBuffer, out var inBufferOffset);
            int inAvailable = _source.Read(inBuffer, inBufferOffset, inNeeded * _channels) / _channels;
            int outAvailable = _resampler.ResampleOut(buffer, offset, inAvailable, framesRequested, _channels);
            return outAvailable * _channels;
        }
    }
}
