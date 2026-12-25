using System.Text;
using RttStudio.Core;

namespace RttStudio.Tests;

/// <summary>
/// Deterministic in-memory backend used only by the core test runner. It exercises
/// the same session paths as hardware: four up channels, two down channels, partial
/// writes and acknowledgements. It is not part of the application.
/// </summary>
internal sealed class TestRttBackend : IRttBackend
{
    private readonly object _sync = new();
    private readonly Dictionary<int, Queue<byte>> _up = new();
    private readonly Dictionary<int, List<byte>> _partial = new();
    private const int WriteChunkLimit = 24;

    public string Id => "test-memory";
    public string DisplayName => "RTT 测试目标";
    public string VersionText => "1.0";
    public IReadOnlyList<RttChannelInfo> UpChannels { get; } = new[]
    {
        new RttChannelInfo(0, "Test Log", 1024, true),
        new RttChannelInfo(1, "Test Sensor", 1024, true),
        new RttChannelInfo(2, "Test Single", 1024, true),
        new RttChannelInfo(3, "Test Vector", 1024, true)
    };
    public IReadOnlyList<RttChannelInfo> DownChannels { get; } = new[]
    {
        new RttChannelInfo(0, "Test Echo", 64, false),
        new RttChannelInfo(1, "Test Command", 64, false)
    };

    public void Connect(RttConnectOptions options, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _up.Clear();
            _partial.Clear();
            for (var i = 0; i < 4; i++) _up[i] = new Queue<byte>();
            _partial[0] = new List<byte>();
            _partial[1] = new List<byte>();
            Enqueue(0, Encoding.UTF8.GetBytes("RTT Studio 测试目标就绪\r\n"));
            Enqueue(1, Encoding.UTF8.GetBytes("temp=24.5 hum=60 vib=0.125\r\n"));
            Enqueue(2, Encoding.UTF8.GetBytes("12.5\r\n"));
            Enqueue(3, Encoding.UTF8.GetBytes("1,2,3\r\n1 2 3\r\n"));
        }
    }

    public void Disconnect()
    {
        lock (_sync)
        {
            _up.Clear();
            _partial.Clear();
        }
    }

    public int ReadUp(int bufferIndex, byte[] buffer)
    {
        lock (_sync)
        {
            if (!_up.TryGetValue(bufferIndex, out var queue)) return -1;
            var count = 0;
            while (count < buffer.Length && queue.Count > 0) buffer[count++] = queue.Dequeue();
            return count;
        }
    }

    public int WriteDown(int bufferIndex, byte[] data)
    {
        lock (_sync)
        {
            if (!_partial.TryGetValue(bufferIndex, out var pending)) return -1;
            var count = Math.Min(data.Length, WriteChunkLimit);
            pending.AddRange(data.AsSpan(0, count).ToArray());
            if (bufferIndex == 0)
            {
                // Echo complete lines back through the log channel.
                if (pending.Count > 0 && pending[^1] == (byte)'\n')
                {
                    Enqueue(0, pending.ToArray());
                    pending.Clear();
                }
            }
            else if (bufferIndex == 1)
            {
                // The command channel acknowledges each submitted test message.
                if (count == data.Length)
                {
                    Enqueue(0, Encoding.UTF8.GetBytes($"command ack: {pending.Count} bytes\r\n"));
                    pending.Clear();
                }
            }
            else
            {
                return -1;
            }
            return count;
        }
    }

    private void Enqueue(int channelIndex, byte[] bytes)
    {
        var queue = _up[channelIndex];
        foreach (var value in bytes) queue.Enqueue(value);
    }
}
