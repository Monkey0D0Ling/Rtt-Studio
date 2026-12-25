using System.Windows;
using System.Windows.Input;
using RttStudio.Core.Parsing;

namespace RttStudio.App.ViewModels;

public sealed class MessageViewModel : ObservableObject
{
    private readonly string? _displayOverride;
    private readonly int _displayLimit;
    private bool _isHexView;
    private bool _useGbk;
    private string? _cachedDisplay;

    public MessageViewModel(
        byte[] bytes,
        bool isOutgoing,
        DateTime timestamp,
        int upChannelIndex,
        int downChannelIndex,
        bool isHexView,
        bool useGbk,
        int displayLimit = 12000,
        string? displayOverride = null,
        long? byteCountOverride = null)
    {
        Bytes = bytes;
        IsOutgoing = isOutgoing;
        Timestamp = timestamp;
        UpChannelIndex = upChannelIndex;
        DownChannelIndex = downChannelIndex;
        _isHexView = isHexView;
        _useGbk = useGbk;
        _displayLimit = displayLimit;
        _displayOverride = displayOverride;
        ByteCount = byteCountOverride ?? bytes.LongLength;
        CanToggle = displayOverride == null;
        ToggleViewCommand = new RelayCommand(ToggleView, () => CanToggle);
        CopyCommand = new RelayCommand(CopyToClipboard);
    }

    public byte[] Bytes { get; }
    public bool IsOutgoing { get; }
    public DateTime Timestamp { get; }
    public int UpChannelIndex { get; }
    public int DownChannelIndex { get; }
    public long ByteCount { get; }
    public bool CanToggle { get; }
    public RelayCommand ToggleViewCommand { get; }
    public ICommand CopyCommand { get; }

    public string DirectionLabel => IsOutgoing ? "TX" : "RX";
    public string TimeText => Timestamp.ToString("HH:mm:ss.fff");
    public string FullTimeText => Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff");
    public string ByteCountLabel => ByteCount == 1 ? "1 Byte" : $"{ByteCount:N0} Bytes";
    public string ViewModeLabel => CanToggle ? (IsHexView ? "HEX" : "ASCII") : "FILE";
    public string RouteText => IsOutgoing
        ? $"→ Down Channel {DownChannelIndex}"
        : $"Up Channel {UpChannelIndex}";
    public string EncodingLabel => _useGbk ? "GBK" : "UTF-8";

    public bool IsHexView
    {
        get => _isHexView;
        set
        {
            if (!CanToggle || _isHexView == value) return;
            _isHexView = value;
            InvalidateDisplay();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ViewModeLabel));
        }
    }

    public bool UseGbk
    {
        get => _useGbk;
        set
        {
            if (_useGbk == value) return;
            _useGbk = value;
            InvalidateDisplay();
            OnPropertyChanged();
            OnPropertyChanged(nameof(EncodingLabel));
        }
    }

    public string DisplayText
    {
        get
        {
            if (_cachedDisplay != null) return _cachedDisplay;
            if (_displayOverride != null)
            {
                _cachedDisplay = _displayOverride;
                return _cachedDisplay;
            }

            var text = HexCodec.RenderBinary(Bytes, _isHexView ? MessageViewModes.Hex : MessageViewModes.Ascii, _useGbk);
            if (text.Length == 0) text = "（空内容）";
            if (text.Length > _displayLimit)
                text = text[.._displayLimit] + $"\n… 显示已截断，完整 {Bytes.LongLength:N0} 字节可通过导出查看；单条切换仍对原始字节生效。";
            _cachedDisplay = text;
            return text;
        }
    }

    private void InvalidateDisplay()
    {
        _cachedDisplay = null;
        OnPropertyChanged(nameof(DisplayText));
    }

    private void ToggleView()
    {
        if (!CanToggle) return;
        IsHexView = !IsHexView;
    }

    private void CopyToClipboard()
    {
        try { Clipboard.SetText(DisplayText); }
        catch { /* clipboard can be temporarily locked by another process */ }
    }
}
