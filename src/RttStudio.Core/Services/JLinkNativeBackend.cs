using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using RttStudio.Core.Parsing;

namespace RttStudio.Core.Services;

public sealed record JLinkDllProbe(bool IsValid, bool HasRtt, string Version, string Error);

/// <summary>
/// Loads JLink_x64.dll at runtime instead of linking against one SDK version.
/// Only long-standing DLL exports are bound, so the same build can work with
/// different 64-bit J-Link installations. RTT layout follows SEGGER's
/// JLINK_RTTERMINAL_* ABI (stable across J-Link versions).
/// </summary>
public sealed class JLinkNativeBackend : IRttBackend
{
    private const int RttStart = 0;
    private const int RttStop = 1;
    private const int RttGetDesc = 2;
    private const int RttGetNumBuf = 3;
    private const uint DirectionUp = 0;
    private const uint DirectionDown = 1;
    private const int DescSize = 48;
    private const int MaxBuffers = 64;
    private const int ExecBufferSize = 1024;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr OpenFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ConnectFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate int ExecCommandFn([MarshalAs(UnmanagedType.LPStr)] string command,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] errorBuffer, int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int TifSelectFn(int interfaceType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetSpeedFn(uint speedKhz);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetDllVersionFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IsHaltedFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GoFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RttControlFn(int command, IntPtr config);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RttReadFn(uint bufferIndex, [Out] byte[] buffer, uint size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RttWriteFn(uint bufferIndex, byte[] buffer, uint size);

    private IntPtr _module;
    private bool _isOpen;
    private bool _isRttStarted;
    private OpenFn _open = null!;
    private CloseFn _close = null!;
    private ConnectFn _connect = null!;
    private ExecCommandFn _execCommand = null!;
    private TifSelectFn _tifSelect = null!;
    private SetSpeedFn _setSpeed = null!;
    private GetDllVersionFn _getDllVersion = null!;
    private GoFn _go = null!;
    private IsHaltedFn? _isHalted;
    private RttControlFn _rttControl = null!;
    private RttReadFn _rttRead = null!;
    private RttWriteFn _rttWrite = null!;
    private readonly List<RttChannelInfo> _upChannels = new();
    private readonly List<RttChannelInfo> _downChannels = new();
    private string _versionText = "";

    public string Id => "jlink";
    public string DisplayName => "J-Link RTT";
    public string VersionText => _versionText;
    public IReadOnlyList<RttChannelInfo> UpChannels => _upChannels;
    public IReadOnlyList<RttChannelInfo> DownChannels => _downChannels;

    public void Connect(RttConnectOptions options, CancellationToken cancellationToken)
    {
        if (_isOpen) Disconnect();
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(options.DllPath))
            throw new RttBackendException("未找到 JLink_x64.dll。请点击“浏览”选择 J-Link 安装目录中的 64 位 DLL。");
        if (!File.Exists(options.DllPath))
            throw new RttBackendException($"找不到 J-Link DLL：{options.DllPath}");
        if (string.IsNullOrWhiteSpace(options.Device))
            throw new RttBackendException("请填写目标器件型号（例如 STM32F407VG）。");
        if (options.SpeedKhz <= 0)
            throw new RttBackendException("接口速度必须大于 0 kHz。");

        try
        {
            LoadLibrary(options.DllPath);
            cancellationToken.ThrowIfCancellationRequested();

            var openError = _open();
            if (openError != IntPtr.Zero)
            {
                var message = PtrToString(openError);
                _close();
                throw new RttBackendException(
                    $"打开 J-Link 失败：{Fallback(message, "未检测到 J-Link 调试器")}。请检查 USB 连接和驱动。");
            }
            _isOpen = true;
            _versionText = FormatDllVersion(_getDllVersion());

            // Suppress firmware/device dialogs so an unattended connection never hides behind a modal window.
            foreach (var cmd in new[]
                     {
                         "SetBatchMode = 1", "HideDeviceSelection = 1", "SuppressControlPanel",
                         "SilentUpdateFW", "SuppressInfoUpdateFW"
                     })
                TryExec(cmd);

            cancellationToken.ThrowIfCancellationRequested();
            var deviceName = JLinkDeviceName.Normalize(options.Device);
            try
            {
                ExecRequired($"device = {deviceName}");
            }
            catch (RttBackendException ex)
            {
                throw new RttBackendException(
                    $"J-Link 无法识别器件名“{deviceName}”。请使用 J-Link 支持的型号（例如 STM32F103VE，而不是带封装/温度后缀的完整订货型号）。{ex.Message}");
            }

            var tifResult = _tifSelect(options.Interface == RttInterfaceKind.Swd ? 1 : 0);
            if (tifResult != 0)
                throw new RttBackendException(
                    $"无法选择 {options.Interface.ToString().ToUpperInvariant()} 接口（J-Link 返回 {tifResult}）。");

            _setSpeed((uint)options.SpeedKhz);
            cancellationToken.ThrowIfCancellationRequested();

            var connectResult = _connect();
            if (connectResult < 0)
                throw new RttBackendException(
                    $"无法连接目标器件 {options.Device}（J-Link 返回 {connectResult}）。请检查供电、SWD/JTAG 接线、器件型号与速度。");

            if (options.ResumeTarget)
            {
                // JLINKARM_Connect normally halts the core. RTT data can only be produced while
                // the firmware runs, so resume it when the user keeps the default option enabled.
                var halted = _isHalted == null || _isHalted() != 0;
                if (halted)
                {
                    _go();
                    Thread.Sleep(100);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            StartRttAndDiscover(options, cancellationToken);
        }
        catch (RttBackendException)
        {
            CleanupAfterFailure();
            throw;
        }
        catch (OperationCanceledException)
        {
            CleanupAfterFailure();
            throw;
        }
        catch (Exception ex) when (ex is not RttBackendException)
        {
            CleanupAfterFailure();
            throw new RttBackendException($"J-Link 连接失败：{ex.Message}", ex);
        }
    }

    private void CleanupAfterFailure()
    {
        try { if (_isRttStarted) _rttControl(RttStop, IntPtr.Zero); } catch { /* ignore */ }
        try { if (_isOpen) _close(); } catch { /* ignore */ }
        _isRttStarted = false;
        _isOpen = false;
        _upChannels.Clear();
        _downChannels.Clear();
        FreeLibrary();
    }

    private void LoadLibrary(string dllPath)
    {
        try
        {
            _module = NativeLibrary.Load(dllPath);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            throw new RttBackendException(
                $"无法加载 J-Link DLL：{ex.Message}。请确认选择的是 64 位的 JLink_x64.dll（不是 32 位的 JLinkARM.dll）。", ex);
        }

        try
        {
            _open = Bind<OpenFn>("JLINKARM_Open");
            _close = Bind<CloseFn>("JLINKARM_Close", required: false) ?? Bind<CloseFn>("JLINK_Close");
            _connect = Bind<ConnectFn>("JLINKARM_Connect");
            _execCommand = Bind<ExecCommandFn>("JLINKARM_ExecCommand");
            _tifSelect = Bind<TifSelectFn>("JLINKARM_TIF_Select");
            _setSpeed = Bind<SetSpeedFn>("JLINKARM_SetSpeed");
            _getDllVersion = Bind<GetDllVersionFn>("JLINKARM_GetDLLVersion");
            _go = Bind<GoFn>("JLINKARM_Go");
            _isHalted = BindOptional<IsHaltedFn>("JLINKARM_IsHalted");
            _rttControl = Bind<RttControlFn>("JLINK_RTTERMINAL_Control");
            _rttRead = Bind<RttReadFn>("JLINK_RTTERMINAL_Read");
            _rttWrite = Bind<RttWriteFn>("JLINK_RTTERMINAL_Write");
        }
        catch
        {
            FreeLibrary();
            throw;
        }
    }

    private T Bind<T>(string exportName, bool required = true) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(_module, exportName, out var address))
            return Marshal.GetDelegateForFunctionPointer<T>(address);
        if (required)
            throw new RttBackendException($"此 J-Link DLL 不包含所需接口 {exportName}，请更新 J-Link 软件包。");
        return null!;
    }

    private T? BindOptional<T>(string exportName) where T : Delegate
    {
        return NativeLibrary.TryGetExport(_module, exportName, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;
    }

    private void TryExec(string command)
    {
        try { ExecRaw(command); } catch { /* optional compatibility command */ }
    }

    private void ExecRequired(string command)
    {
        var text = ExecRaw(command);
        if (!string.IsNullOrWhiteSpace(text))
            throw new RttBackendException($"J-Link 命令“{command}”失败：{text.Trim()}");
    }

    private string ExecRaw(string command)
    {
        var buffer = new byte[ExecBufferSize];
        _execCommand(command, buffer, buffer.Length);
        return DecodeNullTerminated(buffer);
    }

    private void StartRttAndDiscover(RttConnectOptions options, CancellationToken cancellationToken)
    {
        var startConfig = Marshal.AllocHGlobal(16);
        try
        {
            for (var i = 0; i < 16; i++) Marshal.WriteByte(startConfig, i, 0);
            var useSearchRanges = false;
            if (!options.AutoFindControlBlock)
            {
                if (options.UseControlBlockSearchRanges)
                {
                    if (!RttSearchRangeParser.TryNormalize(options.ControlBlockSearchRanges, out var ranges, out var error))
                        throw new RttBackendException("无法设置 RTT 控制块搜索范围：" + error);
                    ExecRequired("SetRTTSearchRanges " + ranges);
                    useSearchRanges = true;
                }
                else
                {
                    if (options.ControlBlockAddress == 0)
                        throw new RttBackendException("固定控制块模式需要填写有效的 32 位十六进制地址。");
                    Marshal.WriteInt32(startConfig, unchecked((int)options.ControlBlockAddress));
                }
            }

            var timeout = Math.Clamp(options.RttSearchTimeoutMs, 800, 30000);
            var sw = Stopwatch.StartNew();
            var lastStartMs = -10000L;
            var lastStartResult = 0;
            var upCount = 0;
            var downCount = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds - lastStartMs >= 350)
                {
                    lastStartMs = sw.ElapsedMilliseconds;
                    try { lastStartResult = _rttControl(RttStart, startConfig); }
                    catch { lastStartResult = -1; }
                }

                upCount = ReadBufferCount(DirectionUp);
                downCount = ReadBufferCount(DirectionDown);
                if (upCount > 0) break;
                if (sw.ElapsedMilliseconds >= timeout)
                    break;
                Thread.Sleep(45);
            }

            if (upCount <= 0)
            {
                var mode = options.AutoFindControlBlock
                    ? "自动查找"
                    : useSearchRanges
                        ? $"搜索范围 {options.ControlBlockSearchRanges}"
                        : $"固定地址 0x{options.ControlBlockAddress:X8}";
                var runHint = options.ResumeTarget ? "" : " 当前勾选为“不恢复目标运行”，请确认固件确实在输出。";
                throw new RttBackendException(
                    $"未找到可用的 RTT 上行缓冲区（{mode}，等待约 {timeout / 1000.0:0.#} 秒，J-Link 返回 {lastStartResult}）。" +
                    $"请确认固件已初始化 SEGGER_RTT 并已运行；如仍失败，请扩大 RAM 搜索范围或填写 _SEGGER_RTT 控制块的固定地址。{runHint}");
            }
            _isRttStarted = true;

            _upChannels.Clear();
            _downChannels.Clear();
            for (var i = 0; i < Math.Min(upCount, MaxBuffers); i++)
            {
                var desc = ReadDescriptor(i, DirectionUp);
                if (desc.Size <= 0) continue;
                _upChannels.Add(new RttChannelInfo(desc.Index, desc.Name, (int)Math.Min(desc.Size, int.MaxValue), true));
            }
            for (var i = 0; i < Math.Min(Math.Max(downCount, 0), MaxBuffers); i++)
            {
                var desc = ReadDescriptor(i, DirectionDown);
                if (desc.Size <= 0) continue;
                _downChannels.Add(new RttChannelInfo(desc.Index, desc.Name, (int)Math.Min(desc.Size, int.MaxValue), false));
            }

            if (_upChannels.Count == 0)
                throw new RttBackendException("RTT 已启动，但目标的全部上行缓冲区大小均为 0。请检查 SEGGER_RTT_ConfigUpBuffer 的配置。");
        }
        finally
        {
            Marshal.FreeHGlobal(startConfig);
        }
    }

    private int ReadBufferCount(uint direction)
    {
        var ptr = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(ptr, unchecked((int)direction));
            var result = _rttControl(RttGetNumBuf, ptr);
            return result < 0 ? 0 : result;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private (int Index, string Name, uint Size) ReadDescriptor(int index, uint direction)
    {
        var ptr = Marshal.AllocHGlobal(DescSize);
        try
        {
            for (var i = 0; i < DescSize; i++) Marshal.WriteByte(ptr, i, 0);
            Marshal.WriteInt32(ptr, 0, index);
            Marshal.WriteInt32(ptr, 4, unchecked((int)direction));
            var result = _rttControl(RttGetDesc, ptr);
            if (result < 0) return (index, "", 0);
            var nameBytes = new byte[32];
            Marshal.Copy(ptr + 8, nameBytes, 0, 32);
            // GETDESC fills all 32 bytes from the target's name pointer, not just the
            // C string. GCC often places the channel-name literals next to each other,
            // so without stopping at the first NUL the next channel names would leak
            // into this buffer's display name (observed with a real STM32F103 + J-Link).
            var rawName = Encoding.ASCII.GetString(nameBytes);
            var terminator = rawName.IndexOf('\0');
            var name = (terminator >= 0 ? rawName[..terminator] : rawName).Trim();
            var size = unchecked((uint)Marshal.ReadInt32(ptr, 40));
            return (index, name, size);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void Disconnect()
    {
        if (_isRttStarted)
        {
            try { _rttControl(RttStop, IntPtr.Zero); } catch { /* ignore */ }
            _isRttStarted = false;
        }
        if (_isOpen)
        {
            try { _close(); } catch { /* ignore */ }
            _isOpen = false;
        }
        _upChannels.Clear();
        _downChannels.Clear();
        FreeLibrary();
    }

    private void FreeLibrary()
    {
        if (_module != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_module); } catch { /* ignore */ }
            _module = IntPtr.Zero;
        }
    }

    public int ReadUp(int bufferIndex, byte[] buffer)
    {
        if (!_isRttStarted) return 0;
        var result = _rttRead(unchecked((uint)bufferIndex), buffer, (uint)buffer.Length);
        if (result < 0)
            throw new RttBackendException($"读取 RTT 上行通道 {bufferIndex} 失败（J-Link 返回 {result}）。");
        return result;
    }

    public int WriteDown(int bufferIndex, byte[] data)
    {
        if (!_isRttStarted) return 0;
        var result = _rttWrite(unchecked((uint)bufferIndex), data, (uint)data.Length);
        if (result < 0)
            throw new RttBackendException($"写入 RTT 下行通道 {bufferIndex} 失败（J-Link 返回 {result}）。");
        return result;
    }

    public static string FormatDllVersion(uint version)
    {
        var major = version / 10000;
        var minor = (version / 100) % 100;
        var rev = version % 100;
        var suffix = rev == 0 ? "" : ((char)('a' + (int)rev - 1)).ToString();
        return $"{major}.{minor:00}{suffix}";
    }

    public static JLinkDllProbe ProbeDll(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new JLinkDllProbe(false, false, "", "文件不存在");
        var module = IntPtr.Zero;
        try
        {
            module = NativeLibrary.Load(path);
            if (!NativeLibrary.TryGetExport(module, "JLINKARM_GetDLLVersion", out var getVersionPtr))
                return new JLinkDllProbe(false, false, "", "不是有效的 J-Link ARM DLL（缺少版本接口）");
            var getVersion = Marshal.GetDelegateForFunctionPointer<GetDllVersionFn>(getVersionPtr);
            var hasRtt = NativeLibrary.TryGetExport(module, "JLINK_RTTERMINAL_Control", out _) &&
                         NativeLibrary.TryGetExport(module, "JLINK_RTTERMINAL_Read", out _) &&
                         NativeLibrary.TryGetExport(module, "JLINK_RTTERMINAL_Write", out _);
            return new JLinkDllProbe(true, hasRtt, FormatDllVersion(getVersion()), "");
        }
        catch (Exception ex)
        {
            return new JLinkDllProbe(false, false, "", $"无法加载：{ex.Message}");
        }
        finally
        {
            if (module != IntPtr.Zero)
            {
                try { NativeLibrary.Free(module); } catch { /* ignore */ }
            }
        }
    }

    private static string PtrToString(IntPtr ptr) => ptr == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(ptr) ?? "";
    private static string Fallback(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string DecodeNullTerminated(byte[] buffer)
    {
        var length = Array.IndexOf(buffer, (byte)0);
        if (length < 0) length = buffer.Length;
        return Encoding.ASCII.GetString(buffer, 0, length).Trim();
    }
}
