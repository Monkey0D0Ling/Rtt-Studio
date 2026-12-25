namespace RttStudio.Core.Parsing;

/// <summary>
/// Splits a byte stream into logical messages on LF, keeps every received byte
/// (including line endings), and flushes an unterminated line after a short idle
/// period or when it exceeds the maximum message size.
/// </summary>
public sealed class RttStreamFramer
{
    private sealed class ChannelState
    {
        public int ChannelIndex;
        public readonly List<byte> Pending = new();
        public DateTime FirstTimestamp;
        public double FirstElapsed;
        public double LastActivityElapsed;
        public bool HasPending;
        public int Sequence;
    }

    public const int DefaultMaxMessageBytes = 4096;
    public const double DefaultIdleFlushMilliseconds = 35.0;
    private readonly Dictionary<int, ChannelState> _channels = new();
    private readonly int _maxMessageBytes;
    private readonly double _idleFlushSeconds;

    public RttStreamFramer(int maxMessageBytes = DefaultMaxMessageBytes,
        double idleFlushMilliseconds = DefaultIdleFlushMilliseconds)
    {
        _maxMessageBytes = Math.Max(16, maxMessageBytes);
        _idleFlushSeconds = Math.Max(0.001, idleFlushMilliseconds / 1000.0);
    }

    public List<RttFrame> Push(int channelIndex, ReadOnlySpan<byte> data, DateTime timestamp, double elapsedSeconds)
    {
        var frames = new List<RttFrame>();
        if (data.Length == 0) return frames;
        var state = GetState(channelIndex);
        var added = 0;
        foreach (var b in data)
        {
            if (!state.HasPending)
            {
                state.HasPending = true;
                state.FirstTimestamp = timestamp.AddTicks(added);
                state.FirstElapsed = elapsedSeconds + added / 10_000_000.0;
                state.Pending.Clear();
            }
            state.Pending.Add(b);
            state.LastActivityElapsed = elapsedSeconds;
            added++;
            if (b == (byte)'\n' || state.Pending.Count >= _maxMessageBytes)
            {
                Emit(state, frames);
            }
        }
        return frames;
    }

    public List<RttFrame> FlushIdle(int channelIndex, double nowElapsedSeconds)
    {
        var frames = new List<RttFrame>();
        if (_channels.TryGetValue(channelIndex, out var state) && state.HasPending &&
            nowElapsedSeconds - state.LastActivityElapsed >= _idleFlushSeconds)
        {
            Emit(state, frames);
        }
        return frames;
    }

    public List<RttFrame> FlushAll(double nowElapsedSeconds = 0)
    {
        var frames = new List<RttFrame>();
        foreach (var state in _channels.Values)
        {
            if (state.HasPending) Emit(state, frames);
        }
        return frames.OrderBy(f => f.Timestamp).ToList();
    }

    public void Reset()
    {
        _channels.Clear();
    }

    private ChannelState GetState(int channel)
    {
        if (!_channels.TryGetValue(channel, out var state))
        {
            state = new ChannelState { ChannelIndex = channel };
            _channels[channel] = state;
        }
        return state;
    }

    private static void Emit(ChannelState state, List<RttFrame> frames)
    {
        if (!state.HasPending) return;
        frames.Add(new RttFrame(state.ChannelIndex, state.Pending.ToArray(), state.FirstTimestamp, state.FirstElapsed));
        state.Sequence++;
        state.Pending.Clear();
        state.HasPending = false;
    }
}
