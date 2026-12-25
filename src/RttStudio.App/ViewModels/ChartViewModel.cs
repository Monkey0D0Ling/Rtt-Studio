using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using RttStudio.App.Controls;
using RttStudio.Core.Parsing;

namespace RttStudio.App.ViewModels;

public readonly record struct ChartPoint(double Elapsed, double Value);

public sealed class ChartSeriesViewModel : ObservableObject
{
    private bool _isVisible = true;
    private string _lastValueText = "—";
    private readonly Action _changed;

    internal ChartSeriesViewModel(string name, Color color, Action changed)
    {
        Name = name;
        Color = color;
        Brush = new SolidColorBrush(color);
        Brush.Freeze();
        _changed = changed;
    }

    public string Name { get; }
    public Color Color { get; }
    public Brush Brush { get; }
    internal List<ChartPoint> Samples { get; } = new();

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public string LastValueText
    {
        get => _lastValueText;
        internal set
        {
            if (_lastValueText == value) return;
            _lastValueText = value;
            OnPropertyChanged();
        }
    }
}

internal sealed class ChartGroup
{
    public required double Elapsed { get; init; }
    public required DateTime Timestamp { get; init; }
    public required Dictionary<string, double> Values { get; init; }
}

public sealed class ChartViewModel : ObservableObject
{
    public const double HistorySeconds = 65.0;
    public const double MinWindowSeconds = 0.25;
    public const double MaxWindowSeconds = 60.0;

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0x25, 0x63, 0xEB), Color.FromRgb(0xF9, 0x73, 0x16),
        Color.FromRgb(0x10, 0xB9, 0x81), Color.FromRgb(0x8B, 0x5C, 0xF6),
        Color.FromRgb(0xEF, 0x44, 0x44), Color.FromRgb(0x06, 0xB6, 0xD4),
        Color.FromRgb(0xCA, 0x8A, 0x04), Color.FromRgb(0xDB, 0x27, 0x77),
        Color.FromRgb(0x0D, 0x94, 0x88), Color.FromRgb(0x4F, 0x46, 0xE5),
        Color.FromRgb(0xEA, 0x58, 0x0C), Color.FromRgb(0x65, 0xA3, 0x0D)
    };

    private readonly Dictionary<string, ChartSeriesViewModel> _seriesByName = new(StringComparer.Ordinal);
    private readonly List<ChartGroup> _groups = new();
    private double _windowSeconds;
    private double _latestTime;
    private double _viewEndTime;
    private bool _isPaused;
    private long _version;
    private int _parsedCount;

    public ChartViewModel(string ownerTitle, double initialWindowSeconds)
    {
        OwnerTitle = ownerTitle;
        _windowSeconds = Math.Clamp(initialWindowSeconds, MinWindowSeconds, MaxWindowSeconds);
        Series = new ObservableCollection<ChartSeriesViewModel>();
        WindowOptions = new[] { "0.5", "1", "2", "5", "10", "30", "60" };
        TogglePauseCommand = new RelayCommand(TogglePause);
        ReturnToLiveCommand = new RelayCommand(ReturnToLive, () => CanReturnLive);
        ClearCommand = new RelayCommand(Clear);
        ExportCsvCommand = new RelayCommand(ExportCsvWithDialog);
        ExportPngCommand = new RelayCommand(ExportPngWithDialog);
    }

    public string OwnerTitle { get; }
    public ObservableCollection<ChartSeriesViewModel> Series { get; }
    public IReadOnlyList<string> WindowOptions { get; }
    public RelayCommand TogglePauseCommand { get; }
    public RelayCommand ReturnToLiveCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand ExportCsvCommand { get; }
    public RelayCommand ExportPngCommand { get; }

    public bool HasSeries => Series.Count > 0;
    public long Version => _version;
    public double LatestTime => _latestTime;
    public double WindowSeconds => _windowSeconds;
    public bool IsPaused => _isPaused;
    public bool IsLive => !_isPaused;
    public bool CanReturnLive => _isPaused && _latestTime > 0;
    public int ParsedCount => _parsedCount;
    public int SeriesCount => Series.Count(s => s.IsVisible);
    public double ViewEndTime => _isPaused ? _viewEndTime : _latestTime;
    public double ViewStartTime => ViewEndTime - _windowSeconds;
    public string ReviewStatusText
    {
        get
        {
            if (!_isPaused) return "实时";
            var behind = Math.Max(0, _latestTime - _viewEndTime);
            return behind < 0.05 ? "已暂停" : $"回看  −{behind:0.0} s";
        }
    }

    public string ParsedSummary => $"{_parsedCount:N0} 组已解析 · {Series.Count(s => s.IsVisible)} 条曲线";

    public string WindowSecondsText
    {
        get => _windowSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        set
        {
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                SetWindowSeconds(seconds);
            else
                OnPropertyChanged();
        }
    }

    public event EventHandler? Changed;

    public void AddFrame(ParsedFrame frame, double elapsedSeconds, DateTime timestamp)
    {
        if (elapsedSeconds > _latestTime) _latestTime = elapsedSeconds;
        _parsedCount++;
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var value in frame.Values)
        {
            if (!_seriesByName.TryGetValue(value.Key, out var series))
            {
                series = new ChartSeriesViewModel(value.Key, Palette[_seriesByName.Count % Palette.Length], MarkChanged);
                _seriesByName[value.Key] = series;
                Series.Add(series);
                OnPropertyChanged(nameof(HasSeries));
            }
            series.Samples.Add(new ChartPoint(elapsedSeconds, value.Value));
            series.LastValueText = FormatValue(value.Value);
            values[value.Key] = value.Value;
        }
        _groups.Add(new ChartGroup { Elapsed = elapsedSeconds, Timestamp = timestamp, Values = values });

        if (!_isPaused)
        {
            TrimHistory();
        }
        else if (_groups.Count > 300_000)
        {
            // Pausing normally keeps every point so a long review is never cut short.
            // Only an extreme paused session is bounded to protect memory.
            TrimHistory();
        }
        MarkChanged();
    }

    public void PanBy(double deltaSeconds)
    {
        if (_latestTime <= 0 || !double.IsFinite(deltaSeconds)) return;
        if (!_isPaused)
        {
            _isPaused = true;
            _viewEndTime = _latestTime;
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsLive));
        }
        var minimumEnd = _latestTime > _windowSeconds ? _windowSeconds : _latestTime;
        _viewEndTime = Math.Clamp(_viewEndTime + deltaSeconds, minimumEnd, _latestTime);
        RaiseViewState();
        MarkChanged();
    }

    public void ZoomBy(double factor)
    {
        if (factor <= 0) return;
        SetWindowSeconds(_windowSeconds * factor);
    }

    public void SetWindowSeconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return;
        var clamped = Math.Clamp(seconds, MinWindowSeconds, MaxWindowSeconds);
        if (Math.Abs(clamped - _windowSeconds) < 0.0001) return;
        _windowSeconds = clamped;
        OnPropertyChanged(nameof(WindowSeconds));
        OnPropertyChanged(nameof(WindowSecondsText));
        if (_isPaused)
        {
            var minEnd = _latestTime > _windowSeconds ? _windowSeconds : _latestTime;
            _viewEndTime = Math.Clamp(_viewEndTime, minEnd, _latestTime);
            RaiseViewState();
        }
        MarkChanged();
    }

    public void TogglePause()
    {
        if (_isPaused)
        {
            ReturnToLive();
        }
        else
        {
            _isPaused = true;
            _viewEndTime = _latestTime;
            RaiseViewState();
        }
    }

    public void ReturnToLive()
    {
        if (!_isPaused) return;
        _isPaused = false;
        _viewEndTime = _latestTime;
        TrimHistory();
        RaiseViewState();
        MarkChanged();
    }

    public void Clear()
    {
        Series.Clear();
        _seriesByName.Clear();
        _groups.Clear();
        _latestTime = 0;
        _viewEndTime = 0;
        _isPaused = false;
        _parsedCount = 0;
        OnPropertyChanged(nameof(HasSeries));
        OnPropertyChanged(nameof(ParsedSummary));
        RaiseViewState();
        MarkChanged();
    }

    public void SaveCsv(string path)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("ElapsedSeconds,ElapsedMS,Timestamp");
        foreach (var series in Series) sb.Append(',').Append(Csv(series.Name));
        sb.AppendLine();
        foreach (var group in _groups)
        {
            sb.Append(group.Elapsed.ToString("0.000000", inv)).Append(',')
                .Append((group.Elapsed * 1000.0).ToString("0.###", inv)).Append(',')
                .Append(Csv(group.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff")));
            foreach (var series in Series)
            {
                sb.Append(',');
                if (group.Values.TryGetValue(series.Name, out var v))
                    sb.Append(v.ToString("R", inv));
            }
            sb.AppendLine();
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    public void SavePng(string path) => ScopeChartRenderer.ExportPng(this, path, OwnerTitle);

    private void MarkChanged()
    {
        _version++;
        OnPropertyChanged(nameof(ParsedSummary));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseViewState()
    {
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(CanReturnLive));
        OnPropertyChanged(nameof(ReviewStatusText));
        OnPropertyChanged(nameof(ViewEndTime));
        OnPropertyChanged(nameof(ViewStartTime));
        OnPropertyChanged(nameof(ParsedSummary));
        ReturnToLiveCommand.RaiseCanExecuteChanged();
    }

    private void TrimHistory()
    {
        var cutoff = _latestTime - HistorySeconds;
        if (cutoff <= 0) return;
        var removeGroups = 0;
        while (removeGroups < _groups.Count && _groups[removeGroups].Elapsed < cutoff) removeGroups++;
        if (removeGroups > 0) _groups.RemoveRange(0, removeGroups);
        foreach (var series in Series)
        {
            var points = series.Samples;
            var lo = 0;
            var hi = points.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (points[mid].Elapsed < cutoff) lo = mid + 1; else hi = mid;
            }
            if (lo > 0) points.RemoveRange(0, lo);
        }
    }

    internal static int LowerBound(List<ChartPoint> points, double elapsed)
    {
        var lo = 0;
        var hi = points.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].Elapsed < elapsed) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    internal static string FormatValue(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1_000_000 || (abs > 0 && abs < 0.001))
            return value.ToString("0.###E+0", CultureInfo.InvariantCulture);
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string Csv(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    private void ExportCsvWithDialog()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出波形 CSV",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            DefaultExt = ".csv",
            FileName = $"rtt_wave_{OwnerTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            AddExtension = true
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) == true)
        {
            try { SaveCsv(dialog.FileName); }
            catch (Exception ex) { MessageBox.Show(Application.Current.MainWindow, "导出波形 CSV 失败：" + ex.Message, "RTT Studio", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    private void ExportPngWithDialog()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出波形 PNG",
            Filter = "PNG 图片 (*.png)|*.png|所有文件 (*.*)|*.*",
            DefaultExt = ".png",
            FileName = $"rtt_wave_{OwnerTitle}_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            AddExtension = true
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) == true)
        {
            try { SavePng(dialog.FileName); }
            catch (Exception ex) { MessageBox.Show(Application.Current.MainWindow, "导出波形 PNG 失败：" + ex.Message, "RTT Studio", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }
}
