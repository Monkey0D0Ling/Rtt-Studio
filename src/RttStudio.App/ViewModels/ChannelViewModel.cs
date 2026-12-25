using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using RttStudio.App.Services;
using RttStudio.Core;
using RttStudio.Core.Parsing;

namespace RttStudio.App.ViewModels;

public sealed class ChannelViewModel : ObservableObject
{
    private const int MaxMessagesPerChannel = 5000;
    private const long MaxFileBytes = 128L * 1024 * 1024;
    private const int MaxTextCharacters = 65536;

    private static readonly string[] LineEndingChoices =
    {
        "不追加", "CRLF  (\\r\\n)", "LF  (\\n)", "CR  (\\r)"
    };

    private readonly MainViewModel _main;
    private readonly DispatcherTimer _autoSendTimer;
    private readonly TerminalTextBuffer _terminalBuffer = new();
    private readonly RelayCommand _clearSearchCommand;
    private CancellationTokenSource? _fileSendCts;
    private bool _isAutoSendEnabled;
    private bool _isSessionConnected;
    private bool _isActivePage;
    private bool _isSendingFile;
    private bool _sendInProgress;
    private bool _terminalDirty;
    private long _lastTerminalFlushTick;
    private int _autoSendIntervalMs = 1000;
    private string _draftText = "";
    private string _lineEnding = LineEndingChoices[1];
    private string _selectedView = "Data";
    private string _noticeText = "";
    private bool _noticeIsError;
    private string _searchText = "";
    private string _terminalText = "";
    private int _visibleMessageCount;
    private bool _receiveHex;
    private bool _sendHex;
    private bool _useGbk;
    private bool _dataAutoScroll;
    private bool _autoAppendLineEnding;
    private bool _terminalAutoScroll;
    private bool _echoTxInTerminal;
    private bool _isSelected;
    private RttChannelInfo? _selectedDownChannel;

    public ChannelViewModel(MainViewModel main, RttChannelInfo channel, IReadOnlyList<RttChannelInfo> downChannels, AppSettings settings)
    {
        _main = main;
        UpChannelIndex = channel.Index;
        UpChannelName = string.IsNullOrWhiteSpace(channel.Name) ? $"Buffer {channel.Index}" : channel.Name.Trim();
        UpBufferSize = channel.BufferSize;
        ChannelTitle = $"UP{channel.Index} · {UpChannelName}";
        ChannelSubtitle = $"Up Channel {channel.Index} · 目标缓冲区 {channel.BufferSize:N0} B";

        DownChannels = new ObservableCollection<RttChannelInfo>(downChannels);
        _selectedDownChannel = DownChannels.FirstOrDefault(d => d.Index == 0) ?? DownChannels.FirstOrDefault();

        Messages = new ObservableCollection<MessageViewModel>();
        _messagesView = CollectionViewSource.GetDefaultView(Messages);
        _messagesView.Filter = FilterMessage;
        Messages.CollectionChanged += OnMessagesCollectionChanged;
        Chart = new ChartViewModel(ChannelTitle, settings.ChartWindowSeconds);

        _dataAutoScroll = settings.DataAutoScroll;
        _autoAppendLineEnding = settings.AutoAppendLineEnding;
        _lineEnding = MapLineEndingSetting(settings.LineEnding);
        _autoSendIntervalMs = Math.Clamp(settings.AutoSendIntervalMs, 20, 3_600_000);
        _terminalAutoScroll = settings.TerminalAutoScroll;
        _echoTxInTerminal = settings.EchoTxInTerminal;
        _receiveHex = main.ReceiveHex;
        _sendHex = main.SendHex;
        _useGbk = main.UseGbk;

        SendDraftCommand = new AsyncRelayCommand(() => SendDraftAsync(false));
        SendFileCommand = new AsyncRelayCommand(SendFileAsync);
        CancelFileSendCommand = new RelayCommand(CancelFileSend, () => IsSendingFile);
        ExportTxtCommand = new RelayCommand(ExportDataTxt);
        ExportCsvCommand = new RelayCommand(ExportDataCsv);
        ExportTerminalTxtCommand = new RelayCommand(ExportTerminalTxt);
        ClearMessagesCommand = new RelayCommand(ClearMessages);
        ClearTerminalCommand = new RelayCommand(ClearTerminal);
        _clearSearchCommand = new RelayCommand(() => SearchText = "");
        SelectThisCommand = new RelayCommand(() => _main.SelectedPage = this);

        _autoSendTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(_autoSendIntervalMs)
        };
        _autoSendTimer.Tick += async (_, _) =>
        {
            if (!_sendInProgress) await SendDraftAsync(true);
        };
    }

    public MainViewModel Main => _main;
    public int UpChannelIndex { get; }
    public string UpChannelName { get; }
    public int UpBufferSize { get; }
    public string ChannelTitle { get; }
    public string ChannelSubtitle { get; }
    public string ChannelBadge => $"UP {UpChannelIndex}";

    public ObservableCollection<RttChannelInfo> DownChannels { get; }
    public ObservableCollection<MessageViewModel> Messages { get; }
    private readonly ICollectionView _messagesView;
    public ICollectionView MessagesView => _messagesView;
    public bool HasMessages => Messages.Count > 0;
    public ChartViewModel Chart { get; }
    public IReadOnlyList<string> LineEndingChoicesList => LineEndingChoices;
    public string[] SendModeHint => SendHex ? new[] { "输入十六进制字节", "0x 前缀可省略，每字节两位" } : new[] { "输入文本", "按所选编码转为原始字节" };

    public RelayCommand ClearSearchCommand => _clearSearchCommand;
    public RelayCommand SelectThisCommand { get; }
    public AsyncRelayCommand SendDraftCommand { get; }
    public AsyncRelayCommand SendFileCommand { get; }
    public RelayCommand CancelFileSendCommand { get; }
    public RelayCommand ExportTxtCommand { get; }
    public RelayCommand ExportCsvCommand { get; }
    public RelayCommand ExportTerminalTxtCommand { get; }
    public RelayCommand ClearMessagesCommand { get; }
    public RelayCommand ClearTerminalCommand { get; }
    public bool IsFileSendActive => IsSendingFile;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsSessionConnected
    {
        get => _isSessionConnected;
        private set
        {
            if (!SetProperty(ref _isSessionConnected, value)) return;
            if (!value) StopAutoSend();
            UpdateAutoTimer();
        }
    }

    public bool IsActivePage
    {
        get => _isActivePage;
        private set
        {
            if (!SetProperty(ref _isActivePage, value)) return;
            UpdateAutoTimer();
        }
    }

    public RttChannelInfo? SelectedDownChannel
    {
        get => _selectedDownChannel;
        set
        {
            if (!SetProperty(ref _selectedDownChannel, value)) return;
            OnPropertyChanged(nameof(DownChannelDescription));
        }
    }

    public string DownChannelDescription => SelectedDownChannel == null
        ? "没有可用的下行通道"
        : $"Down {SelectedDownChannel.Index} · {SelectedDownChannel.DisplayName}";

    public bool IsDataView { get => _selectedView == "Data"; set { if (value) SelectView("Data"); } }
    public bool IsChartView { get => _selectedView == "Chart"; set { if (value) SelectView("Chart"); } }
    public bool IsTerminalView { get => _selectedView == "Terminal"; set { if (value) SelectView("Terminal"); } }

    public bool ReceiveHex
    {
        get => _receiveHex;
        private set
        {
            if (!SetProperty(ref _receiveHex, value)) return;
            OnPropertyChanged(nameof(ReceiveModeText));
        }
    }
    public bool SendHex
    {
        get => _sendHex;
        private set
        {
            if (!SetProperty(ref _sendHex, value)) return;
            OnPropertyChanged(nameof(SendModeHint));
            OnPropertyChanged(nameof(DraftPlaceholder));
            OnPropertyChanged(nameof(SendModeText));
        }
    }
    public bool UseGbk
    {
        get => _useGbk;
        private set
        {
            if (!SetProperty(ref _useGbk, value)) return;
            OnPropertyChanged(nameof(ReceiveModeText));
            OnPropertyChanged(nameof(SendModeText));
        }
    }
    public string ReceiveModeText => $"RX · {(ReceiveHex ? "HEX" : "ASCII")} · {(UseGbk ? "GBK" : "UTF-8")}";
    public string SendModeText => $"TX · {(SendHex ? "HEX" : "ASCII")} · {(UseGbk ? "GBK" : "UTF-8")}";
    public string DraftPlaceholder => SendHex ? "输入十六进制字节，例如 01 02 0A FF…" : "输入要发送的文本，Enter 发送，Shift+Enter 换行…";

    public bool DataAutoScroll
    {
        get => _dataAutoScroll;
        set
        {
            if (!SetProperty(ref _dataAutoScroll, value)) return;
            OnPropertyChanged(nameof(DataAutoScrollLabel));
        }
    }
    public string DataAutoScrollLabel => DataAutoScroll ? "自动滚动：已开启" : "自动滚动：已关闭";

    public bool TerminalAutoScroll
    {
        get => _terminalAutoScroll;
        set
        {
            if (!SetProperty(ref _terminalAutoScroll, value)) return;
            OnPropertyChanged(nameof(TerminalAutoScrollLabel));
        }
    }
    public string TerminalAutoScrollLabel => TerminalAutoScroll ? "自动滚动：已开启" : "自动滚动：已关闭";
    public bool EchoTxInTerminal { get => _echoTxInTerminal; set => SetProperty(ref _echoTxInTerminal, value); }
    public bool AutoAppendLineEnding { get => _autoAppendLineEnding; set => SetProperty(ref _autoAppendLineEnding, value); }

    public string LineEnding
    {
        get => _lineEnding;
        set { if (!string.IsNullOrEmpty(value)) SetProperty(ref _lineEnding, value); }
    }

    public string DraftText
    {
        get => _draftText;
        set => SetProperty(ref _draftText, value ?? "");
    }

    public int AutoSendIntervalMs
    {
        get => _autoSendIntervalMs;
        set
        {
            var clamped = Math.Clamp(value, 20, 3_600_000);
            if (!SetProperty(ref _autoSendIntervalMs, clamped)) return;
            _autoSendTimer.Interval = TimeSpan.FromMilliseconds(clamped);
            if (IsAutoSendEnabled) NoticeInfo($"自动发送中 · 每 {clamped} ms 发送一次");
        }
    }

    public bool IsAutoSendEnabled
    {
        get => _isAutoSendEnabled;
        set
        {
            if (value == _isAutoSendEnabled) return;
            if (value)
            {
                if (!IsSessionConnected)
                {
                    NoticeError("请先连接 J-Link，再开启自动发送。");
                    OnPropertyChanged();
                    return;
                }
                if (!TryBuildPayload(out _, out var error))
                {
                    NoticeError("无法开启自动发送：" + error);
                    OnPropertyChanged();
                    return;
                }
            }
            _isAutoSendEnabled = value;
            OnPropertyChanged();
            UpdateAutoTimer();
            if (value)
                NoticeInfo($"自动发送已开启 · 每 {AutoSendIntervalMs} ms 发送一次，仅作用于当前页面");
            else
                NoticeText = "";
        }
    }

    public bool NoticeIsError
    {
        get => _noticeIsError;
        private set
        {
            if (!SetProperty(ref _noticeIsError, value)) return;
            OnPropertyChanged(nameof(NoticeBrushKey));
        }
    }

    public string NoticeBrushKey => NoticeIsError ? "DangerBrush" : "MutedTextBrush";

    public string NoticeText
    {
        get => _noticeText;
        private set
        {
            if (!SetProperty(ref _noticeText, value ?? "")) return;
            OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => !string.IsNullOrEmpty(NoticeText);

    public bool IsSendingFile
    {
        get => _isSendingFile;
        private set
        {
            if (!SetProperty(ref _isSendingFile, value)) return;
            OnPropertyChanged(nameof(IsFileSendActive));
            OnPropertyChanged(nameof(SendFileButtonText));
            CancelFileSendCommand.RaiseCanExecuteChanged();
        }
    }

    public string SendFileButtonText => IsSendingFile ? "发送中…" : "发送文件";

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            _visibleMessageCount = _searchText.Length == 0 ? Messages.Count : Messages.Count(MatchesSearch);
            _messagesView.Refresh();
            RaiseMessageCount();
            OnPropertyChanged(nameof(IsSearchActive));
        }
    }

    public bool IsSearchActive => !string.IsNullOrEmpty(SearchText);
    public string MessageCountLabel => string.IsNullOrEmpty(SearchText)
        ? $"{Messages.Count:N0} 条消息"
        : $"匹配 {_visibleMessageCount:N0} / {Messages.Count:N0} 条";

    public string TerminalText
    {
        get => _terminalText;
        private set => SetProperty(ref _terminalText, value ?? "");
    }

    public void ApplyReceiveMode(bool hex)
    {
        ReceiveHex = hex;
        foreach (var message in Messages)
            if (!message.IsOutgoing) message.IsHexView = hex;
        RefreshFilterAfterDisplayChange();
    }

    public void ApplySendMode(bool hex)
    {
        SendHex = hex;
        foreach (var message in Messages)
            if (message.IsOutgoing) message.IsHexView = hex;
        RefreshFilterAfterDisplayChange();
    }

    public void ApplyEncoding(bool useGbk)
    {
        UseGbk = useGbk;
        foreach (var message in Messages)
            message.UseGbk = useGbk;
        RefreshFilterAfterDisplayChange();
    }

    public void SetSessionConnected(bool connected) => IsSessionConnected = connected;
    public void SetActivePage(bool active) => IsActivePage = active;

    private void ClearMessages()
    {
        Messages.Clear();
        NoticeInfo("已清空当前通道的消息列表；波形与终端内容保持不变。");
    }

    private void ClearTerminal()
    {
        _terminalBuffer.Clear();
        _terminalDirty = false;
        TerminalText = "";
        NoticeInfo("已清空当前通道的终端文本。");
    }

    public void AddIncoming(RttFrame frame)
    {
        AddMessage(new MessageViewModel(
            frame.Bytes, isOutgoing: false, frame.Timestamp, UpChannelIndex, -1,
            ReceiveHex, UseGbk, displayLimit: 12000));

        var decoded = HexCodec.GetTextEncoding(UseGbk).GetString(frame.Bytes);
        if (DataParser.TryParse(decoded, out var parsed, out _) && parsed != null)
            Chart.AddFrame(parsed, frame.ElapsedSeconds, frame.Timestamp);

        AppendTerminal(frame.Bytes);
    }

    public void FlushPendingUi()
    {
        if (!_terminalDirty) return;
        var now = Environment.TickCount64;
        if (now - _lastTerminalFlushTick < 65) return;
        _lastTerminalFlushTick = now;
        _terminalDirty = false;
        TerminalText = _terminalBuffer.Text;
    }

    public void SelectView(string view)
    {
        if (view is not ("Data" or "Chart" or "Terminal") || _selectedView == view) return;
        _selectedView = view;
        OnPropertyChanged(nameof(IsDataView));
        OnPropertyChanged(nameof(IsChartView));
        OnPropertyChanged(nameof(IsTerminalView));
    }

    private void AddMessage(MessageViewModel message)
    {
        Messages.Add(message);
        while (Messages.Count > MaxMessagesPerChannel) Messages.RemoveAt(0);
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (MessageViewModel message in e.OldItems)
            {
                message.PropertyChanged -= OnMessagePropertyChanged;
                if (IsSearchActive && MatchesSearch(message) && _visibleMessageCount > 0) _visibleMessageCount--;
            }
        }
        if (e.NewItems != null)
        {
            foreach (MessageViewModel message in e.NewItems)
            {
                message.PropertyChanged += OnMessagePropertyChanged;
                if (IsSearchActive && MatchesSearch(message)) _visibleMessageCount++;
            }
        }
        if (e.Action == NotifyCollectionChangedAction.Reset)
            _visibleMessageCount = IsSearchActive ? Messages.Count(MatchesSearch) : 0;
        RaiseMessageCount();
        OnPropertyChanged(nameof(HasMessages));
    }

    private void OnMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessageViewModel.DisplayText)) RefreshFilterAfterDisplayChange();
    }

    private void RefreshFilterAfterDisplayChange()
    {
        if (!IsSearchActive) return;
        _messagesView.Refresh();
        _visibleMessageCount = Messages.Count(MatchesSearch);
        RaiseMessageCount();
    }

    private void RaiseMessageCount()
    {
        OnPropertyChanged(nameof(MessageCountLabel));
        OnPropertyChanged(nameof(IsSearchActive));
    }

    private bool MatchesSearch(MessageViewModel message)
    {
        var query = _searchText.Trim();
        if (query.Length == 0) return true;
        return message.DisplayText.Contains(query, StringComparison.OrdinalIgnoreCase)
               || message.DirectionLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
               || message.TimeText.Contains(query, StringComparison.OrdinalIgnoreCase)
               || message.ViewModeLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
               || message.EncodingLabel.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterMessage(object obj) => obj is MessageViewModel m && MatchesSearch(m);

    private void AppendTerminal(byte[] bytes, string? literal = null)
    {
        var text = literal ?? HexCodec.GetTextEncoding(UseGbk).GetString(bytes);
        _terminalBuffer.Feed(text);
        _terminalDirty = true;
    }

    private bool TryBuildPayload(out byte[] payload, out string error)
    {
        payload = Array.Empty<byte>();
        error = "";
        if (SendHex)
        {
            if (!HexCodec.TryParseHex(DraftText, out payload, out error)) return false;
            if (payload.Length == 0) { error = "请输入要发送的十六进制字节。"; return false; }
            return true;
        }

        if (string.IsNullOrEmpty(DraftText))
        {
            error = "请输入要发送的内容。";
            return false;
        }
        var ending = AutoAppendLineEnding ? ResolveLineEnding(_lineEnding) : "";
        var text = DraftText + ending;
        if (text.Length > MaxTextCharacters)
        {
            error = $"单条文本消息过长（最多 {MaxTextCharacters:N0} 个字符；大文件请使用“发送文件”）。";
            return false;
        }
        payload = HexCodec.GetTextEncoding(UseGbk).GetBytes(text);
        if (payload.Length == 0)
        {
            error = "按当前编码转换后没有可发送的字节。";
            return false;
        }
        return true;
    }

    private async Task SendDraftAsync(bool automatic)
    {
        if (_sendInProgress)
        {
            if (!automatic) NoticeInfo("正在发送上一条消息，请稍候…");
            return;
        }
        if (!IsSessionConnected || _main.Session.State != RttSessionState.Connected)
        {
            NoticeError("未连接：请先在左侧连接 J-Link。");
            StopAutoSend();
            return;
        }
        if (IsSendingFile)
        {
            NoticeError("正在发送文件，请等待完成或取消后再发送文本。");
            StopAutoSend();
            return;
        }
        if (SelectedDownChannel == null)
        {
            NoticeError("没有可用的 RTT 下行通道，无法发送。");
            StopAutoSend();
            return;
        }
        if (!TryBuildPayload(out var payload, out var error))
        {
            NoticeError((automatic ? "自动发送已停止：" : "无法发送：") + error);
            StopAutoSend();
            return;
        }

        _sendInProgress = true;
        var down = SelectedDownChannel;
        var sentAt = DateTime.Now;
        try
        {
            await _main.Session.SendAsync(down.Index, payload);
            var message = new MessageViewModel(
                payload, isOutgoing: true, sentAt, UpChannelIndex, down.Index,
                SendHex, UseGbk, displayLimit: 12000);
            AddMessage(message);
            if (EchoTxInTerminal) AppendTerminal(payload);

            // Keep the draft for both manual and automatic sends so the user can inspect,
            // edit, or send the same message again without retyping it.
            if (automatic)
                NoticeInfo($"自动发送中 · 每 {AutoSendIntervalMs} ms · 上次 {payload.Length:N0} B → Down{down.Index}");
            else
                NoticeInfo($"已发送 {payload.Length:N0} 字节 → Down{down.Index}");
        }
        catch (Exception ex)
        {
            NoticeError((automatic ? "自动发送失败：" : "发送失败：") + ex.Message);
            StopAutoSend();
        }
        finally
        {
            _sendInProgress = false;
        }
    }

    private async Task SendFileAsync()
    {
        if (!IsSessionConnected || _main.Session.State != RttSessionState.Connected)
        {
            NoticeError("未连接：请先在左侧连接 J-Link。");
            return;
        }
        if (IsSendingFile)
        {
            NoticeError("已有一个文件正在发送。");
            return;
        }
        if (SelectedDownChannel == null)
        {
            NoticeError("没有可用的 RTT 下行通道，无法发送文件。");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "选择要按原始字节发送的文件",
            Filter = "所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;

        FileInfo info;
        try { info = new FileInfo(dialog.FileName); }
        catch (Exception ex) { NoticeError("无法读取文件：" + ex.Message); return; }
        if (!info.Exists) { NoticeError("文件不存在。"); return; }
        if (info.Length == 0) { NoticeError("文件为空，没有可发送的字节。"); return; }
        if (info.Length > MaxFileBytes)
        {
            NoticeError($"文件过大（{FormatSize(info.Length)}）；单次最多发送 {FormatSize(MaxFileBytes)}。");
            return;
        }

        var down = SelectedDownChannel;
        var startedAt = DateTime.Now;
        _fileSendCts = new CancellationTokenSource();
        IsSendingFile = true;
        try
        {
            var data = await File.ReadAllBytesAsync(info.FullName, _fileSendCts.Token);
            NoticeInfo($"正在发送 {info.Name} · {FormatSize(data.LongLength)} → Down{down.Index} · 按原始字节发送…");
            await _main.Session.SendAsync(down.Index, data, _fileSendCts.Token);
            var summary = $"已发送文件：{info.Name}\n原始字节 {data.LongLength:N0} B → Down Channel {down.Index}\n文件按原始字节发送，不受 ASCII / HEX 发送模式影响；正文不在气泡中展开。";
            AddMessage(new MessageViewModel(
                Array.Empty<byte>(), true, startedAt, UpChannelIndex, down.Index,
                SendHex, UseGbk, displayOverride: summary, byteCountOverride: data.LongLength));
            NoticeInfo($"文件发送完成：{info.Name}（{FormatSize(data.LongLength)} → Down{down.Index}）");
        }
        catch (OperationCanceledException)
        {
            NoticeInfo("文件发送已取消；取消前已写入下行缓冲区的部分不会回滚。");
        }
        catch (Exception ex)
        {
            NoticeError("文件发送失败：" + ex.Message);
        }
        finally
        {
            _fileSendCts.Dispose();
            _fileSendCts = null;
            IsSendingFile = false;
        }
    }

    private void CancelFileSend()
    {
        if (!IsSendingFile) return;
        _fileSendCts?.Cancel();
        NoticeInfo("正在取消文件发送…");
    }

    private void UpdateAutoTimer()
    {
        var shouldRun = IsAutoSendEnabled && IsSessionConnected && IsActivePage;
        if (shouldRun)
        {
            if (!_autoSendTimer.IsEnabled) _autoSendTimer.Start();
        }
        else
        {
            _autoSendTimer.Stop();
        }
    }

    private void StopAutoSend()
    {
        _autoSendTimer.Stop();
        if (!_isAutoSendEnabled) return;
        _isAutoSendEnabled = false;
        OnPropertyChanged(nameof(IsAutoSendEnabled));
    }

    private void NoticeInfo(string text)
    {
        NoticeIsError = false;
        NoticeText = text;
    }

    private void NoticeError(string text)
    {
        NoticeIsError = true;
        NoticeText = text;
    }

    private static string MapLineEndingSetting(string setting) => setting switch
    {
        "None" => LineEndingChoices[0],
        "LF" => LineEndingChoices[2],
        "CR" => LineEndingChoices[3],
        _ => LineEndingChoices[1]
    };

    private static string ResolveLineEnding(string choice) => choice switch
    {
        var s when s.StartsWith("CRLF", StringComparison.Ordinal) => "\r\n",
        var s when s.StartsWith("LF", StringComparison.Ordinal) => "\n",
        var s when s.StartsWith("CR", StringComparison.Ordinal) => "\r",
        _ => ""
    };

    private void ExportDataTxt()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出当前通道收发记录（TXT）",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true,
            FileName = $"rtt_log_up{UpChannelIndex}_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("RTT Studio 收发记录（当前通道）");
            sb.AppendLine($"通道: {ChannelTitle}（Up Channel {UpChannelIndex}，目标缓冲区 {UpBufferSize:N0} B）");
            sb.AppendLine($"导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"当前编码: {(UseGbk ? "GBK" : "UTF-8")}");
            sb.AppendLine("说明: 时间戳为主机收发时刻；Bytes 按实际原始字节数统计，包含结尾换行；消息文本为导出时的显示内容。");
            sb.AppendLine(new string('=', 72));
            foreach (var message in Messages)
            {
                sb.Append('[').Append(message.FullTimeText).Append("] ")
                    .Append(message.DirectionLabel).Append("  ")
                    .Append(message.ViewModeLabel).Append("  ")
                    .Append(message.ByteCountLabel).Append("  ")
                    .Append(message.DirectionLabel == "TX" ? $"→ Down{message.DownChannelIndex}" : $"← Up{message.UpChannelIndex}")
                    .AppendLine();
                sb.AppendLine(message.DisplayText);
                sb.AppendLine();
            }
            File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
            NoticeInfo($"已导出当前通道 TXT：{Path.GetFileName(dialog.FileName)}（{Messages.Count:N0} 条）");
        }
        catch (Exception ex) { NoticeError("导出 TXT 失败：" + ex.Message); }
    }

    private void ExportDataCsv()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出当前通道收发记录（CSV）",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"rtt_log_up{UpChannelIndex}_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Time,Direction,Channel,ByteCount,ViewMode,Encoding,Text,Hex");
            foreach (var message in Messages)
            {
                var text = message.DisplayText;
                var hex = message.Bytes.Length == 0 ? "" : HexCodec.FormatHex(message.Bytes);
                sb.Append(Csv(message.FullTimeText)).Append(',')
                    .Append(Csv(message.DirectionLabel)).Append(',')
                    .Append(Csv(ChannelTitle)).Append(',')
                    .Append(message.ByteCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(Csv(message.ViewModeLabel)).Append(',')
                    .Append(Csv(message.EncodingLabel)).Append(',')
                    .Append(Csv(text)).Append(',')
                    .Append(Csv(hex)).AppendLine();
            }
            File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
            NoticeInfo($"已导出当前通道 CSV：{Path.GetFileName(dialog.FileName)}（{Messages.Count:N0} 条）");
        }
        catch (Exception ex) { NoticeError("导出 CSV 失败：" + ex.Message); }
    }

    private void ExportTerminalTxt()
    {
        FlushPendingTerminalNow();
        var dialog = new SaveFileDialog
        {
            Title = "导出当前通道终端文本",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true,
            FileName = $"rtt_terminal_up{UpChannelIndex}_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        try
        {
            var header = $"RTT Studio 终端文本 · {ChannelTitle}\r\n" +
                         $"导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} · 编码: {(UseGbk ? "GBK" : "UTF-8")} · ANSI 控制序列已清洗\r\n" +
                         new string('=', 72) + "\r\n";
            File.WriteAllText(dialog.FileName, header + TerminalText, new UTF8Encoding(true));
            NoticeInfo($"已导出终端文本：{Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex) { NoticeError("导出终端文本失败：" + ex.Message); }
    }

    private void FlushPendingTerminalNow()
    {
        if (!_terminalDirty) return;
        _terminalDirty = false;
        _lastTerminalFlushTick = Environment.TickCount64;
        TerminalText = _terminalBuffer.Text;
    }

    private static string Csv(string text) => "\"" + (text ?? "").Replace("\"", "\"\"") + "\"";

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes / (1024.0 * 1024.0):0.0} MB";
    }
}
