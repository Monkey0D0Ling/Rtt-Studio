using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using RttStudio.App.Services;
using RttStudio.Core;
using RttStudio.Core.Parsing;
using RttStudio.Core.Services;

namespace RttStudio.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const int DeviceSuggestionLimit = 60;

    private static readonly string[] DeviceChoices =
    {
        "STM32F407VG", "STM32F103C8", "STM32F103VE", "STM32F429ZI", "STM32H743VI", "STM32G431CB",
        "STM32L476RG", "GD32F303RC", "GD32F407VE", "NRF52832_xxAA", "NRF52840_xxAA",
        "LPC1768", "MK64FN1M0xxx12", "R7FA4M1AB", "R5F565NEDDFB"
    };

    private static readonly string[] SpeedChoices = { "1000", "2000", "4000", "8000", "12000", "20000" };
    private readonly RttSessionService _session = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _drainTimer;
    private readonly AppSettings _settings;
    private readonly Dictionary<int, ChannelViewModel> _pagesByIndex = new();

    private string _device;
    private string _deviceSuggestionHint = "";
    private string _selectedInterface;
    private string _speedKhz;
    private bool _autoFindControlBlock;
    private bool _useControlBlockSearchRanges;
    private string _controlBlockSearchRanges;
    private string _fixedAddress;
    private bool _resumeTarget;
    private string _dllPath = "";
    private string _dllVersionText = "未检测";
    private string _dllStatusText = "正在检测 J-Link DLL…";
    private bool _dllStatusOk;
    private bool _hasDll;
    private RttSessionState _sessionState = RttSessionState.Disconnected;
    private string _statusDetail = "请选择连接方式并启动会话";
    private string _connectionTone = "Gray";
    private string _connectionError = "";
    private ChannelViewModel? _selectedPage;
    private bool _receiveHex;
    private bool _sendHex;
    private bool _useGbk;
    private long _rxBytes;
    private long _txBytes;
    private long _droppedFrames;
    private bool _disposed;

    public MainViewModel()
    {
        _settings = SettingsStore.Load();
        _dispatcher = Application.Current.Dispatcher;
        _device = string.IsNullOrWhiteSpace(_settings.Device)
            ? "STM32F407VG"
            : JLinkDeviceName.Normalize(_settings.Device);
        _selectedInterface = string.Equals(_settings.Interface, "JTAG", StringComparison.OrdinalIgnoreCase) ? "JTAG" : "SWD";
        _speedKhz = string.IsNullOrWhiteSpace(_settings.SpeedKhz) ? "4000" : _settings.SpeedKhz;
        _autoFindControlBlock = _settings.AutoFindControlBlock;
        _useControlBlockSearchRanges = _settings.UseControlBlockSearchRanges;
        _controlBlockSearchRanges = string.IsNullOrWhiteSpace(_settings.ControlBlockSearchRanges)
            ? "0x20000000 0x10000"
            : _settings.ControlBlockSearchRanges;
        _fixedAddress = string.IsNullOrWhiteSpace(_settings.FixedAddress) ? "0x20000000" : _settings.FixedAddress;
        _resumeTarget = _settings.ResumeTarget;
        _receiveHex = _settings.ReceiveHex;
        _sendHex = _settings.SendHex;
        _useGbk = _settings.UseGbk;

        Pages = new ObservableCollection<ChannelViewModel>();
        DeviceOptions = new ObservableCollection<string>();
        SpeedOptions = SpeedChoices;
        InterfaceOptions = new[] { "SWD", "JTAG" };
        ShowDefaultDeviceSuggestions();
        ConnectCommand = new AsyncRelayCommand(ToggleConnectionAsync);
        RefreshDllCommand = new RelayCommand(RefreshDll);
        BrowseDllCommand = new RelayCommand(BrowseDll, () => CanEditConnection);
        ClearConnectionErrorCommand = new RelayCommand(() => ConnectionError = "");

        _session.StateChanged += OnSessionStateChanged;
        DetectDll(preferSetting: true);
        _ = AutoFindJLinkDllAsync();

        _drainTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _drainTimer.Tick += OnDrainTick;
        _drainTimer.Start();
    }

    public RttSessionService Session => _session;
    public ObservableCollection<ChannelViewModel> Pages { get; }
    public ObservableCollection<string> DeviceOptions { get; }
    public string DeviceSuggestionHint
    {
        get => _deviceSuggestionHint;
        private set => SetProperty(ref _deviceSuggestionHint, value);
    }
    public IReadOnlyList<string> SpeedOptions { get; }
    public IReadOnlyList<string> InterfaceOptions { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public RelayCommand RefreshDllCommand { get; }
    public RelayCommand BrowseDllCommand { get; }
    public RelayCommand ClearConnectionErrorCommand { get; }

    public bool IsConnected => _sessionState == RttSessionState.Connected;
    public bool IsBusy => _sessionState is RttSessionState.Connecting or RttSessionState.Disconnecting;
    public bool CanEditConnection => !IsConnected && !IsBusy;
    public bool CanClickConnect => !IsBusy;
    public bool IsDisconnected => _sessionState == RttSessionState.Disconnected;
    public RttSessionState SessionState => _sessionState;

    public bool HasPages => Pages.Count > 0;
    public bool ShowWelcome => SelectedPage == null;
    public string EmptyTitle => "还没有活动的 RTT 会话";
    public string EmptySubtitle => "在左侧确认 J-Link DLL 和目标器件后点击“连接 J-Link”。连接后会自动发现目标中所有已启用的上行通道。";
    public string ModeDescription => "使用本机 64 位 J-Link DLL，不绑定固定软件版本。";

    public ChannelViewModel? SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (ReferenceEquals(_selectedPage, value)) return;
            if (_selectedPage != null)
            {
                _selectedPage.SetActivePage(false);
                _selectedPage.IsSelected = false;
            }
            _selectedPage = value;
            if (_selectedPage != null)
            {
                _selectedPage.IsSelected = true;
                _selectedPage.SetActivePage(true);
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowWelcome));
            OnPropertyChanged(nameof(HasPages));
        }
    }

    public string Device
    {
        get => _device;
        set
        {
            var normalized = JLinkDeviceName.Normalize(value);
            if (SetProperty(ref _device, normalized))
            {
                ApplyDeviceFilter(normalized);
            }
            else if (!string.Equals(value ?? "", normalized, StringComparison.Ordinal))
            {
                // The user kept typing a full ordering code after the J-Link name was
                // already recognized. Re-notify so the edit box shows the normalized name.
                OnPropertyChanged();
            }
        }
    }

    public void ShowDefaultDeviceSuggestions()
    {
        ReplaceDeviceOptions(DeviceChoices);
        DeviceSuggestionHint = JLinkDeviceCatalog.All.Count > 0
            ? $"输入型号筛选 · 共 {JLinkDeviceCatalog.All.Count:N0} 个器件"
            : "输入型号筛选或从常用列表选择";
    }

    private void ApplyDeviceFilter(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            ShowDefaultDeviceSuggestions();
            return;
        }

        var result = JLinkDeviceCatalog.Find(query, DeviceSuggestionLimit);
        ReplaceDeviceOptions(result.Matches);
        DeviceSuggestionHint = result.TotalMatches == 0
            ? "没有匹配项 · Enter 使用当前输入"
            : result.TotalMatches > result.Matches.Count
                ? $"匹配 {result.TotalMatches:N0} 个 · 显示前 {result.Matches.Count} 个"
                : $"匹配 {result.TotalMatches:N0} 个 · Enter 选择首项";
    }

    private void ReplaceDeviceOptions(IEnumerable<string> devices)
    {
        DeviceOptions.Clear();
        foreach (var device in devices) DeviceOptions.Add(device);
    }

    public string SelectedInterface
    {
        get => _selectedInterface;
        set { if (value is "SWD" or "JTAG") SetProperty(ref _selectedInterface, value); }
    }

    public string SpeedKhz
    {
        get => _speedKhz;
        set => SetProperty(ref _speedKhz, value ?? "");
    }

    public bool AutoFindControlBlock
    {
        get => _autoFindControlBlock;
        set
        {
            if (!SetProperty(ref _autoFindControlBlock, value)) return;
            OnPropertyChanged(nameof(ManualControlBlock));
            OnPropertyChanged(nameof(UseFixedControlBlock));
        }
    }
    public bool ManualControlBlock => !AutoFindControlBlock;

    public bool UseControlBlockSearchRanges
    {
        get => _useControlBlockSearchRanges;
        set
        {
            if (!SetProperty(ref _useControlBlockSearchRanges, value)) return;
            OnPropertyChanged(nameof(UseFixedControlBlock));
        }
    }

    public bool UseFixedControlBlock
    {
        get => !AutoFindControlBlock && !UseControlBlockSearchRanges;
        set { if (value) UseControlBlockSearchRanges = false; }
    }

    public string ControlBlockSearchRanges
    {
        get => _controlBlockSearchRanges;
        set => SetProperty(ref _controlBlockSearchRanges, value ?? "");
    }

    public string FixedAddress
    {
        get => _fixedAddress;
        set => SetProperty(ref _fixedAddress, value ?? "");
    }

    public bool ResumeTarget
    {
        get => _resumeTarget;
        set => SetProperty(ref _resumeTarget, value);
    }

    public string DllPath
    {
        get => _dllPath;
        set => SetProperty(ref _dllPath, value ?? "");
    }
    public string DllVersionText { get => _dllVersionText; private set => SetProperty(ref _dllVersionText, value); }
    public string DllStatusText { get => _dllStatusText; private set => SetProperty(ref _dllStatusText, value); }
    public bool DllStatusOk { get => _dllStatusOk; private set => SetProperty(ref _dllStatusOk, value); }
    public bool HasDll { get => _hasDll; private set => SetProperty(ref _hasDll, value); }

    public string StatusPillText => _sessionState switch
    {
        RttSessionState.Connecting => "连接中",
        RttSessionState.Connected => "已连接",
        RttSessionState.Disconnecting => "断开中",
        RttSessionState.Faulted => "连接失败",
        _ => "等待连接"
    };

    public string StatusDetail => _statusDetail;
    public string ConnectionTone => _connectionTone;
    public string ConnectionError
    {
        get => _connectionError;
        private set
        {
            if (!SetProperty(ref _connectionError, value ?? "")) return;
            OnPropertyChanged(nameof(HasConnectionError));
        }
    }
    public bool HasConnectionError => !string.IsNullOrWhiteSpace(ConnectionError);

    public string ConnectButtonText
    {
        get
        {
            if (_sessionState == RttSessionState.Connecting) return "正在连接…";
            if (_sessionState == RttSessionState.Disconnecting) return "正在断开…";
            if (IsConnected) return "断开连接";
            return "连接 J-Link";
        }
    }

    public bool ReceiveHex { get => _receiveHex; }
    public bool SendHex { get => _sendHex; }
    public bool UseGbk { get => _useGbk; }

    public bool RxAsciiSelected
    {
        get => !_receiveHex;
        set { if (value) SetReceiveHex(false); }
    }
    public bool RxHexSelected
    {
        get => _receiveHex;
        set { if (value) SetReceiveHex(true); }
    }
    public bool TxAsciiSelected
    {
        get => !_sendHex;
        set { if (value) SetSendHex(false); }
    }
    public bool TxHexSelected
    {
        get => _sendHex;
        set { if (value) SetSendHex(true); }
    }
    public bool Utf8Selected
    {
        get => !_useGbk;
        set { if (value) SetUseGbk(false); }
    }
    public bool GbkSelected
    {
        get => _useGbk;
        set { if (value) SetUseGbk(true); }
    }

    public long RxBytes { get => _rxBytes; private set { if (SetProperty(ref _rxBytes, value)) OnPropertyChanged(nameof(StatsSummary)); } }
    public long TxBytes { get => _txBytes; private set { if (SetProperty(ref _txBytes, value)) OnPropertyChanged(nameof(StatsSummary)); } }
    public long DroppedFrames
    {
        get => _droppedFrames;
        private set { if (SetProperty(ref _droppedFrames, value)) OnPropertyChanged(nameof(DropSummary)); }
    }
    public string StatsSummary => $"Tx {TxBytes:N0} Bytes   ·   Rx {RxBytes:N0} Bytes";
    public string DropSummary => DroppedFrames > 0 ? $"警告：接收队列丢弃 {DroppedFrames:N0} 帧" : "";

    public void PersistSettings()
    {
        _settings.Device = Device;
        _settings.Interface = SelectedInterface;
        _settings.SpeedKhz = SpeedKhz;
        _settings.AutoFindControlBlock = AutoFindControlBlock;
        _settings.UseControlBlockSearchRanges = UseControlBlockSearchRanges;
        _settings.ControlBlockSearchRanges = ControlBlockSearchRanges;
        _settings.FixedAddress = FixedAddress;
        _settings.ResumeTarget = ResumeTarget;
        _settings.DllPath = DllPath;
        _settings.ReceiveHex = _receiveHex;
        _settings.SendHex = _sendHex;
        _settings.UseGbk = _useGbk;
        var page = Pages.FirstOrDefault();
        if (page != null)
        {
            _settings.DataAutoScroll = page.DataAutoScroll;
            _settings.TerminalAutoScroll = page.TerminalAutoScroll;
            _settings.EchoTxInTerminal = page.EchoTxInTerminal;
            _settings.AutoAppendLineEnding = page.AutoAppendLineEnding;
            _settings.AutoSendIntervalMs = page.AutoSendIntervalMs;
            _settings.ChartWindowSeconds = page.Chart.WindowSeconds;
            _settings.LineEnding = page.LineEnding.StartsWith("CRLF", StringComparison.Ordinal) ? "CRLF"
                : page.LineEnding.StartsWith("LF", StringComparison.Ordinal) ? "LF"
                : page.LineEnding.StartsWith("CR", StringComparison.Ordinal) ? "CR" : "None";
        }
        SettingsStore.Save(_settings);
    }

    private void SetReceiveHex(bool hex)
    {
        if (_receiveHex == hex) return;
        _receiveHex = hex;
        OnPropertyChanged(nameof(ReceiveHex));
        OnPropertyChanged(nameof(RxAsciiSelected));
        OnPropertyChanged(nameof(RxHexSelected));
        foreach (var page in Pages) page.ApplyReceiveMode(hex);
    }
    private void SetSendHex(bool hex)
    {
        if (_sendHex == hex) return;
        _sendHex = hex;
        OnPropertyChanged(nameof(SendHex));
        OnPropertyChanged(nameof(TxAsciiSelected));
        OnPropertyChanged(nameof(TxHexSelected));
        foreach (var page in Pages) page.ApplySendMode(hex);
    }
    private void SetUseGbk(bool gbk)
    {
        if (_useGbk == gbk) return;
        _useGbk = gbk;
        OnPropertyChanged(nameof(UseGbk));
        OnPropertyChanged(nameof(Utf8Selected));
        OnPropertyChanged(nameof(GbkSelected));
        foreach (var page in Pages) page.ApplyEncoding(gbk);
    }

    private async Task ToggleConnectionAsync()
    {
        if (IsConnected)
        {
            await DisconnectAsync();
            return;
        }
        if (IsBusy) return;
        ConnectionError = "";

        if (!HasDll || string.IsNullOrWhiteSpace(DllPath) || !File.Exists(DllPath))
        {
            ConnectionError = "找不到可用的 64 位 J-Link DLL。请先安装 SEGGER J-Link Software Pack，或点“选择 DLL…”指向已安装的 JLink_x64.dll。";
            return;
        }
        if (string.IsNullOrWhiteSpace(Device))
        {
            ConnectionError = "请先填写目标器件名称（例如 STM32F407VG）。";
            return;
        }
        if (!int.TryParse(SpeedKhz, NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed) || speed < 1 || speed > 100_000)
        {
            ConnectionError = "接口速度应为 1–100000 kHz 的整数，例如 4000。";
            return;
        }
        var address = 0u;
        var normalizedRanges = "";
        if (!AutoFindControlBlock)
        {
            if (UseControlBlockSearchRanges)
            {
                if (!RttSearchRangeParser.TryNormalize(ControlBlockSearchRanges, out normalizedRanges, out var rangeError))
                {
                    ConnectionError = rangeError;
                    return;
                }
            }
            else if (!TryParseAddress(FixedAddress, out address))
            {
                ConnectionError = "固定控制块地址格式不正确，请输入 0x 开头的十六进制地址，例如 0x20000000。";
                return;
            }
        }
        var options = new RttConnectOptions
        {
            DllPath = DllPath,
            Device = JLinkDeviceName.Normalize(Device),
            Interface = string.Equals(SelectedInterface, "JTAG", StringComparison.OrdinalIgnoreCase) ? RttInterfaceKind.Jtag : RttInterfaceKind.Swd,
            SpeedKhz = speed,
            AutoFindControlBlock = AutoFindControlBlock,
            UseControlBlockSearchRanges = !AutoFindControlBlock && UseControlBlockSearchRanges,
            ControlBlockSearchRanges = normalizedRanges,
            ControlBlockAddress = address,
            ResumeTarget = ResumeTarget,
            RttSearchTimeoutMs = 4500
        };

        try
        {
            await _session.ConnectAsync(new JLinkNativeBackend(), options);
            ApplySessionState(RttSessionState.Connected, _session.StateDetail);
            RebuildPages();
            PersistSettings();
        }
        catch (Exception ex)
        {
            ConnectionError = ex.Message;
            ApplySessionState(_session.State, _session.StateDetail);
        }
    }

    private async Task DisconnectAsync()
    {
        try
        {
            await _session.DisconnectAsync();
            ApplySessionState(RttSessionState.Disconnected, _session.StateDetail);
        }
        catch (Exception ex)
        {
            ConnectionError = "断开时出错：" + ex.Message;
        }
        PersistSettings();
    }

    private void RebuildPages()
    {
        SelectedPage = null;
        Pages.Clear();
        _pagesByIndex.Clear();
        var down = _session.DownChannels;
        foreach (var channel in _session.UpChannels)
        {
            var page = new ChannelViewModel(this, channel, down, _settings);
            page.SetSessionConnected(true);
            Pages.Add(page);
            _pagesByIndex[channel.Index] = page;
        }
        OnPropertyChanged(nameof(HasPages));
        SelectedPage = Pages.FirstOrDefault();
        OnPropertyChanged(nameof(ShowWelcome));
    }

    private void OnSessionStateChanged(RttSessionState state, string detail)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed) ApplySessionState(state, detail);
        }));
    }

    private void ApplySessionState(RttSessionState state, string detail)
    {
        var old = _sessionState;
        _sessionState = state;
        _statusDetail = string.IsNullOrWhiteSpace(detail) ? "请选择连接方式并启动会话" : detail;
        _connectionTone = state switch
        {
            RttSessionState.Connected => "Green",
            RttSessionState.Connecting or RttSessionState.Disconnecting => "Blue",
            RttSessionState.Faulted => "Red",
            _ => "Gray"
        };
        if (state == RttSessionState.Faulted && !string.IsNullOrWhiteSpace(detail)) ConnectionError = detail;
        if (state == RttSessionState.Connected) ConnectionError = "";
        if (old != state || state != RttSessionState.Connected)
        {
            foreach (var page in Pages) page.SetSessionConnected(state == RttSessionState.Connected);
        }
        OnPropertyChanged(nameof(SessionState));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEditConnection));
        OnPropertyChanged(nameof(CanClickConnect));
        OnPropertyChanged(nameof(IsDisconnected));
        OnPropertyChanged(nameof(StatusPillText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(ConnectionTone));
        OnPropertyChanged(nameof(ConnectButtonText));
        BrowseDllCommand.RaiseCanExecuteChanged();
    }

    private void OnDrainTick(object? sender, EventArgs e)
    {
        try
        {
            if (_session.State == RttSessionState.Connected)
            {
                var frames = _session.ReadAvailableFrames(1600);
                foreach (var frame in frames)
                {
                    if (_pagesByIndex.TryGetValue(frame.ChannelIndex, out var page))
                        page.AddIncoming(frame);
                }
            }
            foreach (var page in Pages) page.FlushPendingUi();
            UpdateStats();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("RTT UI drain error: " + ex);
        }
    }

    private void UpdateStats()
    {
        RxBytes = _session.RxBytes;
        TxBytes = _session.TxBytes;
        DroppedFrames = _session.DroppedFrames;
    }

    private void DetectDll(bool preferSetting)
    {
        JLinkDllProbe probe = null!;
        string? path = null;
        if (preferSetting && !string.IsNullOrWhiteSpace(DllPath) && File.Exists(DllPath))
        {
            probe = JLinkNativeBackend.ProbeDll(DllPath);
            if (probe.IsValid && probe.HasRtt) path = DllPath;
        }
        if (path == null)
        {
            path = JLinkLocator.FindBest(out probe, out _);
        }
        if (path != null && probe.IsValid && probe.HasRtt)
            ApplyProbe(path, probe);
        else
            ApplyProbeFailure(string.IsNullOrWhiteSpace(DllPath) ? "未找到可用的 64 位 J-Link DLL。请安装 SEGGER J-Link Software Pack，或手动选择 JLink_x64.dll。" : $"未找到可用的 J-Link DLL（{probe.Error}）。可点“重新检测”，或手动选择已安装的 JLink_x64.dll。");
    }

    private async Task AutoFindJLinkDllAsync()
    {
        // Installation scanning touches the registry and disk; keep it off the startup UI path.
        if (HasDll) return;
        try
        {
            var found = await Task.Run(() =>
            {
                var path = JLinkLocator.FindBest(out var probe, out _);
                return (path, probe);
            });
            if (!_disposed && found.path != null && found.probe.IsValid && found.probe.HasRtt)
                ApplyProbe(found.path, found.probe);
        }
        catch { /* detection already reports its own status */ }
    }

    private void RefreshDll()
    {
        if (!CanEditConnection) return;
        if (!string.IsNullOrWhiteSpace(DllPath) && File.Exists(DllPath))
        {
            var probe = JLinkNativeBackend.ProbeDll(DllPath);
            if (probe.IsValid && probe.HasRtt)
            {
                ApplyProbe(DllPath, probe);
                PersistSettings();
                return;
            }
        }
        DetectDll(preferSetting: false);
        if (HasDll) DllPath = DllPath;
    }

    private void BrowseDll()
    {
        if (!CanEditConnection) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择 J-Link 64 位动态库",
            Filter = "J-Link 64 位 DLL (JLink_x64.dll)|JLink_x64.dll|DLL 文件 (*.dll)|*.dll|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            FileName = "JLink_x64.dll"
        };
        try
        {
            var dir = Path.GetDirectoryName(DllPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) dialog.InitialDirectory = dir;
        }
        catch { /* optional initial directory */ }
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        DllPath = dialog.FileName;
        var probe = JLinkNativeBackend.ProbeDll(DllPath);
        if (probe.IsValid && probe.HasRtt)
        {
            ApplyProbe(DllPath, probe);
            ConnectionError = "";
            PersistSettings();
        }
        else
        {
            ApplyProbeFailure($"所选 DLL 不可用：{probe.Error}。请选择 64 位的 JLink_x64.dll（不是 JLinkARM.dll 或 32 位库）。");
        }
    }

    private void ApplyProbe(string path, JLinkDllProbe probe)
    {
        DllPath = path;
        HasDll = true;
        DllStatusOk = true;
        DllVersionText = string.IsNullOrWhiteSpace(probe.Version) ? "已识别" : probe.Version;
        DllStatusText = $"已识别 J-Link {DllVersionText} · RTT 接口可用";
    }

    private void ApplyProbeFailure(string message)
    {
        HasDll = false;
        DllStatusOk = false;
        DllVersionText = "未找到";
        DllStatusText = message;
    }

    private static bool TryParseAddress(string? text, out uint address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
        return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out address);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _drainTimer.Stop();
        PersistSettings();
        _session.StateChanged -= OnSessionStateChanged;
        _session.Dispose();
    }
}
