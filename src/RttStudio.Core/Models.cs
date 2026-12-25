namespace RttStudio.Core;

public enum RttInterfaceKind
{
    Swd = 0,
    Jtag = 1
}

public enum RttSessionState
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting,
    Faulted
}

public sealed class RttConnectOptions
{
    public string DllPath { get; set; } = "";
    public string Device { get; set; } = "STM32F407VG";
    public RttInterfaceKind Interface { get; set; } = RttInterfaceKind.Swd;
    public int SpeedKhz { get; set; } = 4000;
    public bool AutoFindControlBlock { get; set; } = true;
    public bool UseControlBlockSearchRanges { get; set; }
    public string ControlBlockSearchRanges { get; set; } = "";
    public uint ControlBlockAddress { get; set; }
    public bool ResumeTarget { get; set; } = true;
    public int RttSearchTimeoutMs { get; set; } = 4500;
}

public sealed record RttChannelInfo(int Index, string Name, int BufferSize, bool IsUp)
{
    public string DisplayName
    {
        get
        {
            var n = string.IsNullOrWhiteSpace(Name) ? $"Buffer {Index}" : Name.Trim();
            return $"{n}  ·  {BufferSize} B";
        }
    }
}

public sealed record RttFrame(
    int ChannelIndex,
    byte[] Bytes,
    DateTime Timestamp,
    double ElapsedSeconds);

public sealed class RttBackendException : Exception
{
    public RttBackendException(string message) : base(message) { }
    public RttBackendException(string message, Exception inner) : base(message, inner) { }
}

public interface IRttBackend
{
    string Id { get; }
    string DisplayName { get; }
    string VersionText { get; }
    IReadOnlyList<RttChannelInfo> UpChannels { get; }
    IReadOnlyList<RttChannelInfo> DownChannels { get; }

    void Connect(RttConnectOptions options, CancellationToken cancellationToken);
    void Disconnect();

    /// <summary>Returns the number of bytes read, 0 when idle, or a negative value on error.</summary>
    int ReadUp(int bufferIndex, byte[] buffer);

    /// <summary>Returns the number of bytes accepted, 0 when the buffer is full, or a negative value on error.</summary>
    int WriteDown(int bufferIndex, byte[] data);
}
