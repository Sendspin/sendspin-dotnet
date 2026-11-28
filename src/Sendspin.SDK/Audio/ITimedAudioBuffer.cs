// <copyright file="ITimedAudioBuffer.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using Sendspin.SDK.Models;

namespace Sendspin.SDK.Audio;

/// <summary>
/// Thread-safe circular buffer for timestamped PCM audio.
/// Handles jitter compensation and timed release of audio samples.
/// </summary>
public interface ITimedAudioBuffer : IDisposable
{
    /// <summary>
    /// Gets the audio format for samples in the buffer.
    /// </summary>
    AudioFormat Format { get; }

    /// <summary>
    /// Gets the sync correction options used by this buffer.
    /// </summary>
    /// <remarks>
    /// Returns a clone of the options to prevent modification after construction.
    /// </remarks>
    SyncCorrectionOptions SyncOptions { get; }

    /// <summary>
    /// Gets the current buffer fill level in milliseconds.
    /// </summary>
    double BufferedMilliseconds { get; }

    /// <summary>
    /// Gets or sets the target buffer level in milliseconds (for jitter compensation).
    /// </summary>
    double TargetBufferMilliseconds { get; set; }

    /// <summary>
    /// Gets or sets the negotiated minimum ongoing buffer depth in milliseconds — the same
    /// value the client reports to the server as <c>min_buffer_ms</c>. Defaults to
    /// <see cref="PlayerBufferCapacity.DefaultMinBufferMilliseconds"/> (150 ms), matching
    /// <c>ClientCapabilities.MinBufferMs</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This bounds <see cref="IsReadyForPlayback"/>. A live stream's first chunk is scheduled
    /// only <c>min_buffer_ms + output_delay_ms</c> ahead (spec roles/player/v1.md:30), so the
    /// buffer will never hold more than this before the scheduled start arrives. Gating
    /// readiness on the (larger) target depth therefore guarantees a late start on exactly the
    /// streams that can least afford one.
    /// </para>
    /// <para>
    /// <see cref="IAudioPipeline.SetMinBufferMilliseconds"/> keeps this in step with what the
    /// app advertises, including a mid-session change through
    /// <c>ISendspinClient.UpdateTimingAsync</c>. Set it directly only when driving a buffer
    /// outside a pipeline.
    /// </para>
    /// </remarks>
    double MinBufferMilliseconds { get; set; }

    /// <summary>
    /// Gets whether the buffer has enough data to start playback.
    /// </summary>
    bool IsReadyForPlayback { get; }

    /// <summary>
    /// Gets or sets the output latency in microseconds: the delay between when samples are read from
    /// the buffer and when they actually play through the speakers (output buffer + engine latency).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Since 9.0.6 this is <b>subtracted from the scheduled start</b> (pre-roll): the buffer hands
    /// samples to the output this much earlier so they reach the speaker at the server's intended time.
    /// That is what keeps outputs of different latencies aligned in a multi-room group without a manual
    /// per-device offset. Defaults to 0 (no shift).
    /// </para>
    /// <para>
    /// Distinct from <see cref="CalibratedStartupLatencyMicroseconds"/>, which trims the constant
    /// sync-error baseline introduced by push-model prefill rather than shifting the absolute schedule.
    /// </para>
    /// </remarks>
    long OutputLatencyMicroseconds { get; set; }

    /// <summary>
    /// Gets or sets the calibrated startup latency in microseconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This value compensates for audio consumed to pre-fill the output buffer before
    /// playback starts. Push-model backends (like ALSA) fill the buffer explicitly;
    /// pull-model backends can gulp their full buffer on the first callback (WASAPI
    /// reads its entire ~100ms buffer at Play()). Either way the prefill causes a
    /// constant negative sync error if uncompensated.
    /// </para>
    /// <para>
    /// This property is an immediate seed for backends that have measured their startup
    /// latency. Any residual constant offset (undeclared prefill, engine overhead,
    /// resampler priming) is self-measured at the end of the startup grace period and
    /// subtracted automatically, so leaving this at 0 no longer causes an audible
    /// correction phase — it only delays accurate error reporting until the baseline
    /// snapshot is taken.
    /// </para>
    /// <para>
    /// Implementation: the playback anchor is backdated by this value at start, i.e.
    /// syncError = (elapsed - CalibratedStartupLatency) - samplesReadTime - selfMeasuredBaseline.
    /// </para>
    /// </remarks>
    long CalibratedStartupLatencyMicroseconds { get; set; }

    /// <summary>
    /// Gets or sets a descriptive name for the timing source used for sync calculations.
    /// </summary>
    /// <remarks>
    /// Set by the pipeline to indicate which timing source is providing timestamps:
    /// "audio-clock" for hardware audio clock, "monotonic" for MonotonicTimer, "wall-clock" for raw timer.
    /// Included in sync correction diagnostic logs to help identify timing-related issues.
    /// </remarks>
    string? TimingSourceName { get; set; }

    /// <summary>
    /// Gets the current raw sync error in microseconds.
    /// Positive = behind (need to speed up/drop), Negative = ahead (need to slow down/insert).
    /// </summary>
    /// <remarks>
    /// This is the unsmoothed sync error, updated on every Read/ReadRaw call.
    /// For correction decisions, consider using <see cref="SmoothedSyncErrorMicroseconds"/>.
    /// </remarks>
    long SyncErrorMicroseconds { get; }

    /// <summary>
    /// Gets the smoothed sync error in microseconds (EMA-filtered).
    /// Positive = behind (need to speed up/drop), Negative = ahead (need to slow down/insert).
    /// </summary>
    /// <remarks>
    /// This is filtered with an exponential moving average to reduce jitter.
    /// Use this value for correction decisions to avoid reacting to transient noise.
    /// </remarks>
    double SmoothedSyncErrorMicroseconds { get; }

    /// <summary>
    /// Gets whether a one-shot hard sync is in flight right now — the buffer is skipping
    /// buffered content, or holding the read cursor back, to close the error in a single
    /// discontinuity.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An external corrector must stand down while this is true</b>: rate 1.0, no stepping.
    /// The snap is exempt from the ±0.5% cap precisely because it is one discontinuity rather
    /// than a speed change, and correcting on top of it corrects the same error twice.
    /// </para>
    /// <para>
    /// Ask this rather than inferring it from
    /// <see cref="ISyncCorrectionProvider.CurrentMode"/>. A provider predicts
    /// <see cref="SyncCorrectionMode.HardSync"/> from the smoothed error alone, while the buffer
    /// declines to snap when the raw and smoothed errors disagree in sign, when the raw error is
    /// past the re-anchor ceiling, and inside its startup and reconnect windows — so the two
    /// disagree in both directions. This is the actor; the mode is a forecast.
    /// </para>
    /// </remarks>
    bool IsHardSyncPending { get; }

    /// <summary>
    /// Gets the target playback rate for smooth sync correction via resampling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Values: 1.0 = normal speed, &gt;1.0 = speed up (behind), &lt;1.0 = slow down (ahead),
    /// bounded by <see cref="SyncCorrectionOptions.EffectiveMaxSpeedCorrection"/> — the spec's
    /// ±0.5%.
    /// </para>
    /// <para>
    /// <b>Meaningful only alongside <see cref="ReadRaw"/>.</b> A rate is a request to a
    /// resampler, and the <see cref="Read"/> path has none: it corrects by stepping frames
    /// itself and holds this at 1.0 throughout. It used to advise a rate there that nothing
    /// applied, which let ordinary drift accumulate until the one-shot tier spliced it.
    /// </para>
    /// </remarks>
    [Obsolete("Use SyncErrorMicroseconds with external ISyncCorrectionProvider instead. SDK no longer calculates correction rate.")]
    double TargetPlaybackRate { get; }

    /// <summary>
    /// Event raised when target playback rate changes.
    /// Subscribers should update their resampler ratio accordingly.
    /// </summary>
    /// <remarks>
    /// Fires only for callers driving <see cref="ReadRaw"/>; see
    /// <see cref="TargetPlaybackRate"/> for why the <see cref="Read"/> path stays at 1.0.
    /// </remarks>
    [Obsolete("Use SyncErrorMicroseconds with external ISyncCorrectionProvider instead. SDK no longer calculates correction rate.")]
    event Action<double>? TargetPlaybackRateChanged;

    /// <summary>
    /// Adds decoded audio samples with their target playback timestamp.
    /// Called from decoder thread.
    /// </summary>
    /// <param name="samples">Interleaved float PCM samples.</param>
    /// <param name="serverTimestamp">Server timestamp (microseconds) when audio should play.</param>
    void Write(ReadOnlySpan<float> samples, long serverTimestamp);

    /// <summary>
    /// Reads samples that are ready for playback at the current time, applying the spec's
    /// sync correction. Called from audio output thread. <b>This is the default read path.</b>
    /// </summary>
    /// <param name="buffer">Buffer to fill with samples.</param>
    /// <param name="currentLocalTime">Current local time in microseconds.</param>
    /// <returns>Number of samples written.</returns>
    /// <remarks>
    /// <para>
    /// New players should start here. This path corrects end to end and needs nothing from the
    /// caller: below the dead band it leaves the audio alone, between the dead band and
    /// <see cref="SyncCorrectionOptions.HardSyncThresholdMicroseconds"/> it drops or duplicates
    /// whole frames at an interval bounded by the spec's ±0.5% cap (the strategy
    /// roles/player/v1.md:169-176 suggests, and what the C++ reference does per chunk), and
    /// above that threshold it snaps in one discontinuity. Hand it the buffer your audio
    /// callback wants filled and the player is conformant with no correction code of its own.
    /// </para>
    /// <para>
    /// Every tolerance in that ladder is a spec constant, so there is no correction <em>policy</em>
    /// left for an application to pick — only the <em>mechanism</em>. <see cref="ReadRaw"/> is the
    /// advanced seam for platforms that own a smoother mechanism than stepping whole frames
    /// (hardware rate adjust, device-clock steering, a resampler already in the output chain);
    /// it is the exception, not the starting point.
    /// </para>
    /// <para>
    /// Because it applies the correction itself, <see cref="TargetPlaybackRate"/> stays at 1.0
    /// here — do not also drive a resampler from it, or the same error is corrected twice.
    /// </para>
    /// </remarks>
    int Read(Span<float> buffer, long currentLocalTime);

    /// <summary>
    /// Reads samples without applying the continuous sync correction, leaving it to an external
    /// <see cref="ISyncCorrectionProvider"/>. <b>Advanced seam — see <see cref="Read"/> first.</b>
    /// </summary>
    /// <param name="buffer">Buffer to fill with samples.</param>
    /// <param name="currentLocalTime">Current local time in microseconds.</param>
    /// <returns>Number of samples written (always matches samples read from buffer).</returns>
    /// <remarks>
    /// <para>
    /// Take this path when the platform owns a smooth-correction mechanism the buffer cannot
    /// drive from the inside — hardware rate adjust, device-clock steering, or a resampler
    /// already in the output chain. What to correct, and by how much, is fixed by the spec on
    /// both paths, so a player with no such mechanism gains nothing here: it would be
    /// reimplementing <see cref="Read"/>'s frame stepping outside the SDK.
    /// </para>
    /// <para>
    /// Unlike <see cref="Read"/>, this method does NOT apply continuous drop/insert or
    /// rate correction. It still calculates and updates <see cref="SyncErrorMicroseconds"/>
    /// and <see cref="SmoothedSyncErrorMicroseconds"/>.
    /// </para>
    /// <para>
    /// <b>It does apply the one-shot hard sync</b>
    /// (<see cref="SyncCorrectionOptions.HardSyncThresholdMicroseconds"/>). Skipping buffered
    /// content, or emitting output without advancing the cursor, is a timeline operation no
    /// external corrector can perform on the samples it has already been handed — so the snap
    /// belongs to the buffer on both paths, and what it returns around one is blended rather
    /// than bit-exact buffer content. While one is in flight, a
    /// <see cref="SyncCorrectionCalculator"/> reports
    /// <see cref="SyncCorrectionMode.HardSync"/> with a neutral rate; a custom
    /// <see cref="ISyncCorrectionProvider"/> should treat that mode the same way rather than
    /// correcting on top of it.
    /// </para>
    /// <para>
    /// The caller is responsible for:
    /// 1. Reading sync error from this buffer
    /// 2. Calculating correction strategy (via ISyncCorrectionProvider)
    /// 3. Applying correction (drop/insert/resampling) externally
    /// 4. Calling <see cref="NotifyExternalCorrection"/> to update tracking
    /// </para>
    /// </remarks>
    int ReadRaw(Span<float> buffer, long currentLocalTime);

    /// <summary>
    /// Notifies the buffer that external sync correction was applied.
    /// Call this after applying drop/insert correction externally.
    /// </summary>
    /// <param name="samplesDropped">Number of samples dropped (consumed but not output). Must be non-negative.</param>
    /// <param name="samplesInserted">Number of samples inserted (output without consuming). Must be non-negative.</param>
    /// <remarks>
    /// <para>
    /// This feeds <see cref="AudioBufferStats.SamplesDroppedForSync"/> and
    /// <see cref="AudioBufferStats.SamplesInsertedForSync"/>. It does <b>not</b> move the read
    /// cursor <see cref="SyncErrorMicroseconds"/> is measured against, and callers must not
    /// expect it to: <see cref="ReadRaw"/> already credits every sample it hands over, and a
    /// corrector has to size its read to the correction — dropping consumes an extra frame per
    /// splice, inserting one fewer — so the consumption is fully counted before this is called.
    /// It used to adjust the cursor as well, which counted the same frames twice and made the
    /// error converge at twice the physical correction.
    /// </para>
    /// <para>
    /// <b>Contract:</b> Either <paramref name="samplesDropped"/> OR <paramref name="samplesInserted"/>
    /// should be non-zero, but not both simultaneously. Dropping and inserting in the same correction
    /// cycle is logically invalid. The <see cref="SyncCorrectionCalculator"/> enforces this by design.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="samplesDropped"/> or <paramref name="samplesInserted"/> is negative.
    /// </exception>
    void NotifyExternalCorrection(int samplesDropped, int samplesInserted);

    /// <summary>
    /// Reports the playback rate an external corrector is currently applying, so it appears in
    /// <see cref="GetStats"/> (and thus the stats UI).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The internal corrector sets <see cref="TargetPlaybackRate"/> directly; external correctors
    /// (e.g. an app-side resampler driven by <see cref="ISyncCorrectionProvider"/>) apply the rate
    /// outside the buffer, so without this call the reported rate would always read 1.0 even while
    /// the audio is being resampled. The two paths are mutually exclusive — whichever is idle stays
    /// at 1.0 — so <see cref="GetStats"/> surfaces whichever is actually correcting.
    /// </para>
    /// <para>
    /// The caller is responsible for reporting EVERY rate change, including the reset back to 1.0
    /// when correction stops; otherwise the stats would latch on the last reported value.
    /// </para>
    /// </remarks>
    /// <param name="rate">The applied playback rate (1.0 = no correction).</param>
    void ReportExternalPlaybackRate(double rate);

    /// <summary>
    /// Notifies the buffer that a WebSocket reconnect occurred.
    /// </summary>
    /// <remarks>
    /// <para>
    /// After reconnect, the clock synchronizer is reset and sync error measurements
    /// become unreliable. This method resets the smoothed sync error (EMA) and
    /// suppresses internal sync corrections during the reconnect stabilization period
    /// configured in <see cref="SyncCorrectionOptions.ReconnectStabilizationMicroseconds"/>.
    /// </para>
    /// <para>
    /// The re-anchor threshold is NOT suppressed — catastrophic drift (&gt;500ms)
    /// is still handled even during stabilization.
    /// </para>
    /// </remarks>
    void NotifyReconnect();

    /// <summary>
    /// Clears all buffered audio (for seek/stream clear).
    /// </summary>
    void Clear();

    /// <summary>
    /// Gets buffer statistics for monitoring.
    /// </summary>
    /// <returns>Current buffer statistics.</returns>
    AudioBufferStats GetStats();
}

/// <summary>
/// Statistics for audio buffer monitoring.
/// </summary>
public record AudioBufferStats
{
    /// <summary>
    /// Gets the current buffered time in milliseconds.
    /// </summary>
    public double BufferedMs { get; init; }

    /// <summary>
    /// Gets the target buffer time in milliseconds.
    /// </summary>
    public double TargetMs { get; init; }

    /// <summary>
    /// Gets the number of underrun events (buffer empty when reading).
    /// </summary>
    public long UnderrunCount { get; init; }

    /// <summary>
    /// Gets the number of overrun events (buffer full when writing).
    /// </summary>
    public long OverrunCount { get; init; }

    /// <summary>
    /// Gets the number of samples dropped due to overflow.
    /// </summary>
    public long DroppedSamples { get; init; }

    /// <summary>
    /// Gets the total samples written to the buffer.
    /// </summary>
    public long TotalSamplesWritten { get; init; }

    /// <summary>
    /// Gets the total samples read from the buffer.
    /// </summary>
    public long TotalSamplesRead { get; init; }

    /// <summary>
    /// Gets the current raw sync error in microseconds.
    /// Positive = playing late (behind schedule), Negative = playing early (ahead of schedule).
    /// </summary>
    /// <remarks>
    /// This is the difference between where playback SHOULD be based on elapsed time
    /// versus where it actually IS based on samples output. Used to detect drift
    /// that may require correction via sample drop/insert.
    /// </remarks>
    public long SyncErrorMicroseconds { get; init; }

    /// <summary>
    /// Gets the smoothed sync error in microseconds (EMA-filtered).
    /// </summary>
    /// <remarks>
    /// This is the value used for correction decisions, filtered to reduce jitter.
    /// </remarks>
    public double SmoothedSyncErrorMicroseconds { get; init; }

    /// <summary>
    /// Gets the raw sync error in milliseconds (convenience property).
    /// </summary>
    public double SyncErrorMs => SyncErrorMicroseconds / 1000.0;

    /// <summary>
    /// Gets the smoothed sync error in milliseconds (convenience property).
    /// </summary>
    public double SmoothedSyncErrorMs => SmoothedSyncErrorMicroseconds / 1000.0;

    /// <summary>
    /// Gets the post-anchor clock-drift term currently applied to the sync error,
    /// in milliseconds (see <see cref="SyncCorrectionOptions.TrackClockDrift"/>).
    /// Non-zero values show the server-client clock relationship moving since the
    /// playback anchor; sustained growth indicates relative crystal drift being
    /// actively compensated. Always 0 when drift tracking is disabled.
    /// </summary>
    public double ClockDriftMs { get; init; }

    /// <summary>
    /// Gets whether playback is currently active.
    /// </summary>
    public bool IsPlaybackActive { get; init; }

    /// <summary>
    /// Gets the number of samples dropped for sync correction (to speed up playback).
    /// </summary>
    public long SamplesDroppedForSync { get; init; }

    /// <summary>
    /// Gets the number of samples inserted for sync correction (to slow down playback).
    /// </summary>
    public long SamplesInsertedForSync { get; init; }

    /// <summary>
    /// Gets the current sync correction mode.
    /// </summary>
    public SyncCorrectionMode CurrentCorrectionMode { get; init; }

    /// <summary>
    /// Gets the target playback rate for resampling-based sync correction.
    /// </summary>
    /// <remarks>
    /// 1.0 = normal, &gt;1.0 = speed up, &lt;1.0 = slow down.
    /// Only meaningful when <see cref="CurrentCorrectionMode"/> is <see cref="SyncCorrectionMode.Resampling"/>.
    /// </remarks>
    public double TargetPlaybackRate { get; init; } = 1.0;

    /// <summary>
    /// Gets the total samples read since playback started (for sync debugging).
    /// </summary>
    public long SamplesReadSinceStart { get; init; }

    /// <summary>
    /// Gets the total samples output since playback started (for sync debugging).
    /// </summary>
    public long SamplesOutputSinceStart { get; init; }

    /// <summary>
    /// Gets elapsed time since playback started in milliseconds (for sync debugging).
    /// </summary>
    public double ElapsedSinceStartMs { get; init; }

    /// <summary>
    /// Gets the active timing source name ("audio-clock", "monotonic", or "wall-clock").
    /// </summary>
    public string? TimingSourceName { get; init; }

    // ── Network / chunk-arrival diagnostics ────────────────────────────────

    /// <summary>
    /// Gets the total number of encoded audio chunks received from the network since the pipeline was started.
    /// Monotonic counter — does not reset on re-anchor or buffer clear.
    /// </summary>
    public long ChunksReceived { get; init; }

    /// <summary>
    /// Gets the total bytes of encoded audio data received from the network since the pipeline was started.
    /// Monotonic counter — clients can derive bitrate from the delta over a sampling window.
    /// </summary>
    public long BytesReceived { get; init; }

    /// <summary>
    /// Gets the time in milliseconds since the most recent audio chunk arrived.
    /// Zero when no chunk has been received yet in the current session.
    /// A growing value while playback is active indicates a network stall.
    /// </summary>
    public double LastChunkAgeMs { get; init; }

    /// <summary>
    /// Gets the maximum inter-chunk arrival gap observed over a rolling ~10-second window.
    /// A large spike here indicates a burst/stall event that may explain subsequent underruns.
    /// </summary>
    public double MaxChunkGapMs { get; init; }

    /// <summary>
    /// Gets the chunk arrival jitter: EWMA of |inter-arrival − average inter-arrival| (ms).
    /// Elevated values indicate irregular network delivery independent of average throughput.
    /// </summary>
    public double ChunkJitterMs { get; init; }

    // ── Re-anchor / severity ────────────────────────────────────────────────

    /// <summary>
    /// Gets the total number of re-anchor events fired since the pipeline was started.
    /// Each event represents a sync error exceeding threshold that triggered a buffer clear.
    /// Monotonic counter — a poller cannot miss events by polling too slowly.
    /// </summary>
    public long ReanchorCount { get; init; }

    // ── Buffer depth ────────────────────────────────────────────────────────

    /// <summary>
    /// Gets the minimum buffer depth in milliseconds observed over the most recent ~1-second window.
    /// A 10 Hz poller can miss transient dips between samples; this low-water mark exposes them.
    /// Zero until the first stats poll after pipeline start.
    /// </summary>
    public double MinBufferedMsRecent { get; init; }

    /// <summary>
    /// Gets the number of one-shot hard syncs applied since the pipeline was started
    /// (see <see cref="SyncCorrectionOptions.HardSyncThresholdMicroseconds"/>).
    /// </summary>
    /// <remarks>
    /// The spec requires these to be rare. A count that keeps climbing during steady playback
    /// means the continuous corrector cannot keep up — investigate the clock or the network
    /// rather than raising the threshold.
    /// </remarks>
    public long HardSyncCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether the one-shot tier has stood down because snapping stopped
    /// closing the error, leaving the capped continuous tier to correct (issue #252).
    /// </summary>
    /// <remarks>
    /// True means the residual error is real and the SDK has decided splicing cannot remove it —
    /// the usual cause is a host-side output latency the player reports wrongly, not a threshold
    /// that needs raising. It clears as soon as the error leaves the snap tier's band.
    /// </remarks>
    public bool HardSyncStalled { get; init; }

    /// <summary>
    /// Gets the number of breaks detected in the delivered content timeline — a chunk boundary
    /// whose timestamp did not continue where the previous one ended, or audio discarded
    /// mid-play. Each is folded into the sync error so alignment is restored.
    /// </summary>
    public long ContentHolesDetected { get; init; }

    /// <summary>
    /// Gets the number of incoming chunks discarded because their timestamps were already
    /// behind the read cursor (spec roles/player/v1.md:145).
    /// </summary>
    public long LateChunksDropped { get; init; }
}

/// <summary>
/// Indicates the current sync correction mode.
/// </summary>
public enum SyncCorrectionMode
{
    /// <summary>
    /// No correction needed - sync error within deadband.
    /// </summary>
    None,

    /// <summary>
    /// Using playback rate adjustment via resampling (smooth, imperceptible correction).
    /// This is the preferred mode for errors between the dead band and
    /// <see cref="SyncCorrectionOptions.HardSyncThresholdMicroseconds"/>.
    /// </summary>
    Resampling,

    /// <summary>
    /// Dropping samples to catch up (playing too slow), one frame every N.
    /// Reached when the error is above the derived
    /// <see cref="SyncCorrectionOptions.ResamplingThresholdMicroseconds"/> and the one-shot snap
    /// tier is not taking it — because that tier is disabled, has stood down, or the error is past
    /// the re-anchor ceiling.
    /// </summary>
    Dropping,

    /// <summary>
    /// Inserting samples to slow down (playing too fast), one frame every N.
    /// Reached under the same conditions as <see cref="Dropping"/>.
    /// </summary>
    Inserting,

    /// <summary>
    /// Closing the error in a single discontinuity: skipping the late excess or emitting
    /// silence for the early excess (see
    /// <see cref="SyncCorrectionOptions.HardSyncThresholdMicroseconds"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="TimedAudioBuffer"/> performs the snap itself on both read paths. An
    /// external <see cref="ISyncCorrectionProvider"/> reporting this mode is telling its
    /// caller to stand down for the duration, not to apply a correction of its own.
    /// </remarks>
    HardSync,
}
