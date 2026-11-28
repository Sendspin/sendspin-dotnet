using Sendspin.SDK.Audio;
using Sendspin.SDK.Models;

namespace Sendspin.SDK.Tests.Audio;

/// <summary>
/// What a one-shot snap does to the waveform. Its accounting is covered in
/// <see cref="TimedAudioBufferCorrectionTests"/>; these play a continuous tone through one and
/// look at the samples that come out.
/// </summary>
/// <remarks>
/// The tone is phase-continuous across chunks, so the only steps in the output are the ones the
/// buffer makes. A sine of amplitude A at frequency f moves at most A·2πf/rate per sample;
/// anything well above that was not in the signal. Each scenario runs at two phases a quarter
/// cycle apart, because a bare cut can land where its two sides happen to agree.
/// </remarks>
public class HardSyncSpliceTests
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int SamplesPerMs = SampleRate * Channels / 1000;
    private const int ChunkMs = 20;
    private const int StepMs = 10;
    private const long ServerT0 = 1_000_000;
    private const long LocalT0 = 9_000_000_000_000;

    private const double Frequency = 217.0;
    private const double Amplitude = 0.5;
    private const double SlopeBound = Amplitude * 2 * Math.PI * Frequency / SampleRate;

    private static readonly AudioFormat Format = new()
    {
        Codec = "pcm",
        SampleRate = SampleRate,
        Channels = Channels,
    };

    /// <summary>Which way the audio leaves the buffer.</summary>
    public enum ReadPath
    {
        /// <summary><see cref="ITimedAudioBuffer.Read"/>.</summary>
        Internal,

        /// <summary><see cref="ITimedAudioBuffer.ReadRaw"/>.</summary>
        Raw,

        /// <summary>Through <see cref="SyncCorrectedSampleSource"/> and its resampler.</summary>
        CorrectedSource,
    }

    /// <summary>
    /// Playback found 40 ms late skips 40 ms of content, without a step where the two sides meet.
    /// </summary>
    [Theory]
    [InlineData(ReadPath.Internal)]
    [InlineData(ReadPath.Raw)]
    [InlineData(ReadPath.CorrectedSource)]
    public void LateSnap_SkipsAhead_WithoutAStepInTheWaveform(ReadPath path)
    {
        var snap = SnapAcrossBothPhases(path, clockStepMicroseconds: 40_000);

        Assert.InRange(snap.DroppedMs, 38, 42);
        Assert.InRange(Math.Abs(snap.FinalSyncErrorMs), 0, 1);
        AssertNoStep(snap);
    }

    /// <summary>
    /// Playback found 40 ms early holds back for 40 ms, without a step at either edge of the hold.
    /// </summary>
    [Theory]
    [InlineData(ReadPath.Internal)]
    [InlineData(ReadPath.Raw)]
    [InlineData(ReadPath.CorrectedSource)]
    public void EarlySnap_HoldsBack_WithoutAStepInTheWaveform(ReadPath path)
    {
        var snap = SnapAcrossBothPhases(path, clockStepMicroseconds: -40_000);

        Assert.InRange(snap.InsertedMs, 38, 42);
        Assert.InRange(Math.Abs(snap.FinalSyncErrorMs), 0, 1);
        AssertNoStep(snap);
    }

    /// <summary>
    /// With audio buffered ahead, the hold is filled from it: a hole in playing audio is heard as
    /// a dropout even when its edges are clean.
    /// </summary>
    [Theory]
    [InlineData(ReadPath.Internal)]
    [InlineData(ReadPath.Raw)]
    [InlineData(ReadPath.CorrectedSource)]
    public void EarlySnap_DoesNotPunchSilenceIntoPlayingAudio(ReadPath path)
    {
        var snap = SnapAcrossBothPhases(path, clockStepMicroseconds: -40_000);

        Assert.InRange(snap.InsertedMs, 38, 42);
        Assert.True(
            snap.LongestSilenceMs < 1,
            $"{snap.LongestSilenceMs:F1} ms of digital silence was dropped into a playing tone");
    }

    /// <summary>
    /// The fallback: with less buffered than the hold needs, silence is all that is left. The
    /// snap must still land, and the audio fades into the silence and back rather than being cut.
    /// </summary>
    [Theory]
    [InlineData(ReadPath.Internal)]
    [InlineData(ReadPath.Raw)]
    public void EarlySnap_WithTooLittleBuffered_FadesToSilenceAndBack(ReadPath path)
    {
        var snap = SnapAcrossBothPhases(path, clockStepMicroseconds: -40_000, leadMicroseconds: 30_000);

        Assert.InRange(snap.InsertedMs, 38, 42);
        Assert.InRange(Math.Abs(snap.FinalSyncErrorMs), 0, 1);

        // The hold, less the 10 ms the audio takes to fade out at the head of it.
        Assert.InRange(snap.LongestSilenceMs, 28, 32);
        AssertNoStep(snap);
    }

    /// <summary>
    /// An early start is primed with plain silence: nothing has played yet, so there is no audio
    /// to hold back with and nothing to fade.
    /// </summary>
    [Fact]
    public void EarlyStart_IsStillPrimedWithSilence()
    {
        var clockSync = new FakeClockSynchronizer
        {
            OffsetMicroseconds = ServerT0 - LocalT0,
            IsConverged = true,
            HasMinimalSync = true,
        };
        using var buffer = new TimedAudioBuffer(Format, clockSync, bufferCapacityMs: 5_000);

        var chunk = new float[ChunkMs * SamplesPerMs];
        Array.Fill(chunk, 0.5f);
        for (var i = 0; i < 300 / ChunkMs; i++)
        {
            buffer.Write(chunk, ServerT0 + (i * ChunkMs * 1000L));
        }

        // 5 ms early: inside the scheduled-start grace window, so playback starts on this
        // callback and the startup snap primes the difference.
        var output = new float[StepMs * SamplesPerMs];
        buffer.Read(output, LocalT0 - 5_000);

        var primed = 5 * SamplesPerMs;
        Assert.InRange(buffer.GetStats().SamplesInsertedForSync / (double)SamplesPerMs, 4, 6);
        Assert.All(output[..(primed - Channels)], sample => Assert.Equal(0f, sample));
        Assert.All(output[(primed + Channels)..], sample => Assert.Equal(0.5f, sample));
    }

    private static void AssertNoStep(SnapResult snap) =>
        Assert.True(
            snap.WorstStep < 3 * SlopeBound,
            $"the output stepped by {snap.WorstStep:F4} between adjacent samples — " +
            $"{snap.WorstStep / SlopeBound:F1}x the tone's own slope bound of {SlopeBound:F4}");

    /// <summary>
    /// Runs one snap at two signal phases a quarter cycle apart and reports the worse of the two.
    /// </summary>
    private static SnapResult SnapAcrossBothPhases(
        ReadPath path,
        long clockStepMicroseconds,
        long leadMicroseconds = 500_000)
    {
        var first = RunSnap(path, clockStepMicroseconds, phase: 0, leadMicroseconds);
        var second = RunSnap(path, clockStepMicroseconds, phase: Math.PI / 2, leadMicroseconds);

        return new SnapResult(
            Math.Max(first.WorstStep, second.WorstStep),
            Math.Max(first.LongestSilenceMs, second.LongestSilenceMs),
            first.DroppedMs,
            first.InsertedMs,
            Math.Abs(first.FinalSyncErrorMs) > Math.Abs(second.FinalSyncErrorMs)
                ? first.FinalSyncErrorMs
                : second.FinalSyncErrorMs);
    }

    private static SnapResult RunSnap(ReadPath path, long clockStepMicroseconds, double phase, long leadMicroseconds)
    {
        using var player = new TonePlayer(path, phase, leadMicroseconds);

        // Past the startup grace, so the baseline is captured and the error sits at zero.
        player.Run(callbacks: 100);

        var before = player.Buffer.GetStats();
        var from = player.Output.Count;

        player.StepServerClock(clockStepMicroseconds);
        player.Run(callbacks: 60);

        var after = player.Buffer.GetStats();
        Assert.Equal(before.HardSyncCount + 1, after.HardSyncCount);

        return new SnapResult(
            WorstStep(player.Output, from),
            LongestSilenceMs(player.Output, from),
            (after.SamplesDroppedForSync - before.SamplesDroppedForSync) / (double)SamplesPerMs,
            (after.SamplesInsertedForSync - before.SamplesInsertedForSync) / (double)SamplesPerMs,
            after.SyncErrorMs);
    }

    /// <summary>
    /// The largest sample-to-sample move from <paramref name="from"/> on, including the move
    /// into it from the sample before.
    /// </summary>
    private static double WorstStep(List<float> output, int from)
    {
        var worst = 0.0;
        for (var i = Math.Max(from, 1); i < output.Count; i++)
        {
            worst = Math.Max(worst, Math.Abs(output[i] - output[i - 1]));
        }

        return worst;
    }

    /// <summary>The longest run of exactly-zero samples, in milliseconds.</summary>
    private static double LongestSilenceMs(List<float> output, int from)
    {
        var longest = 0;
        var run = 0;
        for (var i = from; i < output.Count; i++)
        {
            run = output[i] == 0f ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest * 1000.0 / SampleRate;
    }

    private readonly record struct SnapResult(
        double WorstStep,
        double LongestSilenceMs,
        double DroppedMs,
        double InsertedMs,
        double FinalSyncErrorMs);

    /// <summary>
    /// A player in real time: 10 ms callbacks against a wall clock the test advances, fed a
    /// phase-continuous tone by a producer that stays a fixed lead ahead on the server's own
    /// timeline. Everything it plays is recorded.
    /// </summary>
    private sealed class TonePlayer : IDisposable
    {
        private readonly float[] _chunk = new float[ChunkMs * SamplesPerMs];
        private readonly float[] _callback = new float[StepMs * SamplesPerMs];
        private readonly FakeClockSynchronizer _clockSync = new();
        private readonly SyncCorrectedSampleSource? _source;
        private readonly ReadPath _path;
        private readonly double _phase;
        private readonly long _leadMicroseconds;

        // The server's clock as it really is. The client's estimate of it lives in _clockSync and
        // is what StepServerClock moves; the producer keeps writing on this one regardless.
        private readonly long _trueOffsetMicroseconds = ServerT0 - LocalT0;

        private long _wallNow = LocalT0;
        private long _writeServerTs = ServerT0;
        private long _writeFrame;

        public TonePlayer(ReadPath path, double phase, long leadMicroseconds)
        {
            _path = path;
            _phase = phase;
            _leadMicroseconds = leadMicroseconds;

            _clockSync.OffsetMicroseconds = _trueOffsetMicroseconds;
            _clockSync.IsConverged = true;
            _clockSync.HasMinimalSync = true;

            Buffer = new TimedAudioBuffer(Format, _clockSync, bufferCapacityMs: 5_000);
            if (path == ReadPath.CorrectedSource)
            {
                _source = new SyncCorrectedSampleSource(Buffer, () => _wallNow);
            }

            PumpProducer();
            Read();
        }

        public TimedAudioBuffer Buffer { get; }

        /// <summary>Everything played so far, left channel only.</summary>
        public List<float> Output { get; } = [];

        public void Run(int callbacks)
        {
            for (var i = 0; i < callbacks; i++)
            {
                _wallNow += StepMs * 1000L;
                PumpProducer();
                Read();
            }
        }

        /// <summary>
        /// Moves the client's estimate of the server clock, as a time-filter update does. A
        /// positive step moves the schedule earlier, so playback is suddenly late by that much; a
        /// negative one leaves it early.
        /// </summary>
        public void StepServerClock(long microseconds) => _clockSync.OffsetMicroseconds += microseconds;

        public void Dispose()
        {
            _source?.Dispose();
            Buffer.Dispose();
        }

        private void PumpProducer()
        {
            var serverNow = _wallNow + _trueOffsetMicroseconds;
            while (_writeServerTs < serverNow + _leadMicroseconds)
            {
                for (var i = 0; i < _chunk.Length; i += Channels)
                {
                    var sample = (float)(Amplitude * Math.Sin(
                        (_writeFrame++ * 2 * Math.PI * Frequency / SampleRate) + _phase));
                    for (var c = 0; c < Channels; c++)
                    {
                        _chunk[i + c] = sample;
                    }
                }

                Buffer.Write(_chunk, _writeServerTs);
                _writeServerTs += ChunkMs * 1000L;
            }
        }

        private void Read()
        {
            switch (_path)
            {
                case ReadPath.Internal:
                    Buffer.Read(_callback, _wallNow);
                    break;
                case ReadPath.Raw:
                    Buffer.ReadRaw(_callback, _wallNow);
                    break;
                default:
                    _source!.Read(_callback, 0, _callback.Length);
                    break;
            }

            for (var i = 0; i < _callback.Length; i += Channels)
            {
                Output.Add(_callback[i]);
            }
        }
    }
}
