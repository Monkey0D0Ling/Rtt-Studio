using System.Collections.Concurrent;
using System.Diagnostics;
using RttStudio.Core.Parsing;

namespace RttStudio.Core.Services;

/// <summary>
/// Owns one RTT session: a single polling loop performs every DLL call (read, write,
/// control), splits incoming bytes into messages, and retries partial downstream writes.
/// </summary>
public sealed class RttSessionService : IDisposable
{
    private const int MaxQueuedFrames = 100_000;
    private const int MaxWriteChunk = 1024;
    private const double SendStallTimeoutSeconds = 2.8;

    private sealed class PendingSend
    {
        public required byte[] Data { get; init; }
        public required TaskCompletionSource<bool> Completion { get; init; }
        public int Offset { get; set; }
        public double LastProgressSeconds { get; set; } = -1;
    }

    private readonly object _lifecycleLock = new();
    private readonly object _sendLock = new();
    private readonly Stopwatch _clock = new();
    private readonly ConcurrentQueue<RttFrame> _frames = new();
    private readonly Dictionary<int, Queue<PendingSend>> _pendingByDown = new();
    private RttStreamFramer _framer = new();
    private IRttBackend? _backend;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private RttChannelInfo[] _upChannels = Array.Empty<RttChannelInfo>();
    private RttChannelInfo[] _downChannels = Array.Empty<RttChannelInfo>();
    private HashSet<int> _downIds = new();
    private int _stateCode = (int)RttSessionState.Disconnected;
    private volatile string _stateDetail = "";
    private int _queuedFrames;
    private long _rxBytes;
    private long _txBytes;
    private long _droppedFrames;

    public RttSessionState State => (RttSessionState)Volatile.Read(ref _stateCode);
    public string StateDetail => _stateDetail;
    public IReadOnlyList<RttChannelInfo> UpChannels => _upChannels;
    public IReadOnlyList<RttChannelInfo> DownChannels => _downChannels;
    public long RxBytes => Interlocked.Read(ref _rxBytes);
    public long TxBytes => Interlocked.Read(ref _txBytes);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>Raised from a worker thread. UI subscribers must marshal to the dispatcher.</summary>
    public event Action<RttSessionState, string>? StateChanged;

    public async Task ConnectAsync(IRttBackend backend, RttConnectOptions options)
    {
        await DisconnectAsync().ConfigureAwait(false);
        CancellationTokenSource cts;
        lock (_lifecycleLock)
        {
            while (_frames.TryDequeue(out _)) Interlocked.Decrement(ref _queuedFrames);
            Interlocked.Exchange(ref _rxBytes, 0);
            Interlocked.Exchange(ref _txBytes, 0);
            Interlocked.Exchange(ref _droppedFrames, 0);
            Interlocked.Exchange(ref _queuedFrames, 0);
            _framer = new RttStreamFramer();
            _backend = backend;
            cts = new CancellationTokenSource();
            _pumpCts = cts;
            _upChannels = Array.Empty<RttChannelInfo>();
            _downChannels = Array.Empty<RttChannelInfo>();
            _downIds = new HashSet<int>();
        }

        SetState(RttSessionState.Connecting, $"正在连接 {backend.DisplayName}…");
        try
        {
            await Task.Run(() => backend.Connect(options, cts.Token), cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();

            var up = backend.UpChannels.ToArray();
            var down = backend.DownChannels.ToArray();
            if (up.Length == 0)
                throw new RttBackendException("没有可用的 RTT 上行通道。");

            lock (_lifecycleLock)
            {
                _upChannels = up;
                _downChannels = down;
                _downIds = down.Select(d => d.Index).ToHashSet();
                _clock.Restart();
                _pumpTask = Task.Run(() => PollLoop(backend, cts.Token));
            }
            SetState(RttSessionState.Connected,
                $"{backend.DisplayName} {backend.VersionText} · {up.Length} 上行 / {down.Length} 下行");
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? "连接已取消。" : ex.Message;
            try { await Task.Run(backend.Disconnect).ConfigureAwait(false); } catch { /* ignore */ }
            FailAllPending(message);
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_backend, backend))
                {
                    _backend = null;
                    _pumpCts = null;
                    _pumpTask = null;
                }
            }
            cts.Dispose();
            SetState(ex is OperationCanceledException ? RttSessionState.Disconnected : RttSessionState.Faulted, message);
            if (ex is OperationCanceledException) throw;
            throw new RttBackendException(message, ex);
        }
    }

    public async Task DisconnectAsync()
    {
        IRttBackend? backend;
        CancellationTokenSource? cts;
        Task? pump;
        lock (_lifecycleLock)
        {
            backend = _backend;
            cts = _pumpCts;
            pump = _pumpTask;
            _pumpCts = null;
            _pumpTask = null;
            _backend = null;
        }

        if (backend == null && cts == null)
        {
            if (State != RttSessionState.Disconnected) SetState(RttSessionState.Disconnected, "");
            return;
        }

        SetState(RttSessionState.Disconnecting, "正在断开…");
        try { cts?.Cancel(); } catch { /* ignore */ }
        if (pump != null)
        {
            try { await pump.ConfigureAwait(false); } catch { /* poll errors are reported by the loop */ }
        }
        if (backend != null)
        {
            try { await Task.Run(backend.Disconnect).ConfigureAwait(false); } catch { /* best effort */ }
        }
        cts?.Dispose();
        FailAllPending("连接已断开，未发送完的数据已被取消。");
        lock (_lifecycleLock)
        {
            _upChannels = Array.Empty<RttChannelInfo>();
            _downChannels = Array.Empty<RttChannelInfo>();
            _downIds = new HashSet<int>();
        }
        SetState(RttSessionState.Disconnected, "已断开连接");
    }

    public Task SendAsync(int downBufferIndex, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0) return Task.CompletedTask;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new PendingSend { Data = data.ToArray(), Completion = tcs };

        lock (_sendLock)
        {
            if (State != RttSessionState.Connected || !_downIds.Contains(downBufferIndex))
            {
                return Task.FromException(new RttBackendException(
                    $"无法发送：RTT 下行缓冲区 {downBufferIndex} 不可用，或连接已断开。"));
            }
            if (!_pendingByDown.TryGetValue(downBufferIndex, out var queue))
            {
                queue = new Queue<PendingSend>();
                _pendingByDown[downBufferIndex] = queue;
            }
            queue.Enqueue(request);
        }

        if (cancellationToken.CanBeCanceled)
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return tcs.Task;
    }

    public List<RttFrame> ReadAvailableFrames(int maxFrames = 500)
    {
        var result = new List<RttFrame>(Math.Min(maxFrames, 128));
        while (result.Count < maxFrames && _frames.TryDequeue(out var frame))
        {
            Interlocked.Decrement(ref _queuedFrames);
            result.Add(frame);
        }
        return result;
    }

    private void PollLoop(IRttBackend backend, CancellationToken token)
    {
        var buffer = new byte[4096];
        var up = _upChannels;
        try
        {
            while (!token.IsCancellationRequested)
            {
                token.ThrowIfCancellationRequested();
                foreach (var channel in up)
                {
                    var read = backend.ReadUp(channel.Index, buffer);
                    if (read > 0)
                    {
                        Interlocked.Add(ref _rxBytes, read);
                        var now = _clock.Elapsed.TotalSeconds;
                        var frames = _framer.Push(channel.Index, buffer.AsSpan(0, read), DateTime.Now, now);
                        Enqueue(frames);
                    }
                    else if (read < 0)
                    {
                        throw new RttBackendException($"读取 RTT 上行通道 {channel.Index} 失败（J-Link 返回 {read}）。");
                    }
                }

                var flushNow = _clock.Elapsed.TotalSeconds;
                foreach (var channel in up)
                    Enqueue(_framer.FlushIdle(channel.Index, flushNow));

                ProcessSends(backend, token);
                Thread.Sleep(8);
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (Exception ex)
        {
            var message = ex is RttBackendException ? ex.Message : $"RTT 通信中断：{ex.Message}";
            SetState(RttSessionState.Faulted, message);
            FailAllPending(message);
            try { backend.Disconnect(); } catch { /* ignore */ }
        }
        finally
        {
            try { Enqueue(_framer.FlushAll(_clock.Elapsed.TotalSeconds)); } catch { /* ignore */ }
        }
    }

    private void ProcessSends(IRttBackend backend, CancellationToken token)
    {
        int[] downIds;
        lock (_sendLock) downIds = _pendingByDown.Keys.ToArray();
        foreach (var downId in downIds)
        {
            while (!token.IsCancellationRequested)
            {
                PendingSend? request = null;
                lock (_sendLock)
                {
                    if (!_pendingByDown.TryGetValue(downId, out var queue) || queue.Count == 0) break;
                    while (queue.Count > 0)
                    {
                        var head = queue.Peek();
                        if (head.Completion.Task.IsCompleted) queue.Dequeue();
                        else { request = head; break; }
                    }
                    if (request == null)
                    {
                        _pendingByDown.Remove(downId);
                        break;
                    }
                }

                var remaining = request.Data.Length - request.Offset;
                var chunkLength = Math.Min(remaining, MaxWriteChunk);
                var chunk = new byte[chunkLength];
                Buffer.BlockCopy(request.Data, request.Offset, chunk, 0, chunkLength);
                var written = backend.WriteDown(downId, chunk);
                if (written > chunkLength) written = chunkLength;
                var now = _clock.Elapsed.TotalSeconds;

                if (written > 0)
                {
                    request.Offset += written;
                    request.LastProgressSeconds = now;
                    Interlocked.Add(ref _txBytes, written);
                    if (request.Offset >= request.Data.Length)
                    {
                        lock (_sendLock)
                        {
                            if (_pendingByDown.TryGetValue(downId, out var q) && q.Count > 0 && ReferenceEquals(q.Peek(), request))
                                q.Dequeue();
                        }
                        request.Completion.TrySetResult(true);
                        continue;
                    }
                }
                else
                {
                    if (request.LastProgressSeconds < 0) request.LastProgressSeconds = now;
                    if (now - request.LastProgressSeconds >= SendStallTimeoutSeconds)
                    {
                        lock (_sendLock)
                        {
                            if (_pendingByDown.TryGetValue(downId, out var q) && q.Count > 0 && ReferenceEquals(q.Peek(), request))
                                q.Dequeue();
                        }
                        request.Completion.TrySetException(new RttBackendException(
                            $"发送超时：RTT 下行通道 {downId} 已满或目标没有读取（已写入 {request.Offset}/{request.Data.Length} 字节）。" +
                            "请确认目标在轮询该下行缓冲区，然后重试。"));
                        continue;
                    }
                    break;
                }
            }
        }
    }

    private void Enqueue(List<RttFrame> frames)
    {
        foreach (var frame in frames)
        {
            _frames.Enqueue(frame);
            var count = Interlocked.Increment(ref _queuedFrames);
            while (count > MaxQueuedFrames && _frames.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _queuedFrames);
                Interlocked.Increment(ref _droppedFrames);
                count--;
            }
        }
    }

    private void FailAllPending(string message)
    {
        lock (_sendLock)
        {
            foreach (var queue in _pendingByDown.Values)
            {
                while (queue.Count > 0)
                    queue.Dequeue().Completion.TrySetException(new RttBackendException(message));
            }
            _pendingByDown.Clear();
        }
    }

    private void SetState(RttSessionState state, string detail)
    {
        var code = (int)state;
        var old = Interlocked.Exchange(ref _stateCode, code);
        if (old == code && string.Equals(_stateDetail, detail, StringComparison.Ordinal)) return;
        _stateDetail = detail ?? "";
        try { StateChanged?.Invoke(state, _stateDetail); } catch { /* a UI subscriber must not kill the poll loop */ }
    }

    public void Dispose()
    {
        try { DisconnectAsync().ConfigureAwait(false).GetAwaiter().GetResult(); } catch { /* ignore */ }
    }
}
