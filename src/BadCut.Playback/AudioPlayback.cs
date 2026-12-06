using BadCut.Core.Model;
using BadCut.Core.Time;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BadCut.Playback;

/// <summary>
/// Live audio playback of a sequence through WASAPI (shared mode, default device), Milestone 2, step 5.
///
/// The CLOCK is what the sound card has actually played (WasapiOut's device position), so <see cref="Position"/> is
/// the time you are hearing; the video follows it and drops frames if it must, never the audio.
/// A feeder thread runs the <see cref="TimelineAudioMixer"/> ~300 ms ahead into a buffer, so decoding and seeking never
/// happen inside the sound card's callback. A seek = stop and start a new playback (simple; a few ms of silence).
/// </summary>
public sealed class AudioPlayback : IDisposable
{
    private const int BlockFrames = 1024;
    private static readonly TimeSpan Ahead = TimeSpan.FromMilliseconds(300);

    private readonly TimelineAudioMixer _mixer;
    private readonly WasapiOut _out;
    private readonly BufferedWaveProvider _buffer;
    private readonly Thread _feeder;
    private readonly long _startTime, _endSample;
    private long _nextSample;
    private volatile bool _stop;

    public IReadOnlyList<string> NotExact => _mixer.NotExact;
    /// <summary>Live levels and loudness of what's playing (ask with the sample being heard: <see cref="HeardSample"/>).</summary>
    public MixMeters Meters { get; } = new();
    /// <summary>The timeline sample being heard now.</summary>
    public long HeardSample => TimelineAudioMixer.SampleAt(Position);
    /// <summary>Times the feeder fell behind and the device played silence (0 on a healthy run).</summary>
    public int Underruns { get; private set; }
    public string DeviceDescription { get; }

    private AudioPlayback(Project snapshot, Guid sequenceId, long startTime)
    {
        _startTime = startTime;
        var seq = snapshot.Sequences.First(s => s.Id == sequenceId);
        _endSample = TimelineAudioMixer.SampleAt(seq.Duration);
        _nextSample = TimelineAudioMixer.SampleAt(startTime);
        _mixer = new TimelineAudioMixer(snapshot, sequenceId) { Meters = Meters };
        _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(TimelineAudioMixer.SampleRate, 2), TimeSpan.FromSeconds(2))
        {
            ReadFully = true,                       // an empty buffer plays silence instead of stopping the device
            DiscardOnBufferOverflow = false,
        };
        _out = new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 60);
        using (var enumerator = new MMDeviceEnumerator())
            DeviceDescription = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName;
        Fill();                                     // start with a full buffer: no glitch on the first callback
        _out.Init(_buffer);
        _feeder = new Thread(Feed) { IsBackground = true, Name = "BadCUT audio feeder", Priority = ThreadPriority.AboveNormal };
        _feeder.Start();
        _out.Play();
    }

    /// <summary>Starts playing at <paramref name="startTime"/>, or returns null with the reason (no audio device…).</summary>
    public static AudioPlayback? TryStart(Project snapshot, Guid sequenceId, long startTime, out string reason)
    {
        try { reason = ""; return new AudioPlayback(snapshot, sequenceId, startTime); }
        catch (Exception ex) { reason = "audio output unavailable: " + ex.Message; return null; }
    }

    /// <summary>The timeline time being heard now (flicks): start + what the device has played.</summary>
    public long Position
    {
        get
        {
            long bytes = _out.GetPosition();
            double seconds = bytes / (double)_out.OutputWaveFormat.AverageBytesPerSecond;
            return _startTime + Flicks.FromSeconds(seconds);
        }
    }

    /// <summary>True once everything up to the end of the sequence has been heard.</summary>
    public bool Ended => TimelineAudioMixer.SampleAt(Position) >= _endSample;

    private void Feed()
    {
        while (!_stop)
        {
            if (_buffer.BufferedDuration >= Ahead) { Thread.Sleep(5); continue; }
            if (_buffer.BufferedBytes == 0 && _nextSample > TimelineAudioMixer.SampleAt(_startTime) && _nextSample < _endSample) Underruns++;
            Fill();
        }
    }

    private readonly float[] _block = new float[BlockFrames * 2];
    private readonly byte[] _bytes = new byte[BlockFrames * 2 * 4];

    private void Fill()
    {
        while (!_stop && _buffer.BufferedDuration < Ahead)
        {
            if (_nextSample >= _endSample) Array.Clear(_block);            // past the end: silence until stopped
            else _mixer.Render(_nextSample, _block);
            Buffer.BlockCopy(_block, 0, _bytes, 0, _bytes.Length);
            _buffer.AddSamples(_bytes, 0, _bytes.Length);
            _nextSample += BlockFrames;
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { _out.Stop(); } catch { /* device gone */ }
        _feeder?.Join(TimeSpan.FromSeconds(2));
        _out.Dispose();
        _mixer.Dispose();
    }
}
