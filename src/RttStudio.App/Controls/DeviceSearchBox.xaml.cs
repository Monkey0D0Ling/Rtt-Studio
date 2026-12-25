using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using RttStudio.App.ViewModels;

namespace RttStudio.App.Controls;

/// <summary>
/// An editable device picker. Typing filters the embedded J-Link catalog and opens the
/// result list; the arrow opens the short common-device list for browsing or mouse picking.
/// </summary>
public partial class DeviceSearchBox : UserControl
{
    private Window? _ownerWindow;
    private bool _suppressAutoOpen;

    // The in-process smoke run has no foreground window, so WPF cannot give the text box
    // keyboard focus there. This hook lets it exercise the same text-changed path.
    internal bool SmokeForceTypingFocus { get; set; }

    public DeviceSearchBox()
    {
        InitializeComponent();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void DeviceSearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        _ownerWindow = Window.GetWindow(this);
        if (_ownerWindow != null) _ownerWindow.Deactivated += OwnerWindow_Deactivated;
    }

    private void DeviceSearchBox_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_ownerWindow != null) _ownerWindow.Deactivated -= OwnerWindow_Deactivated;
        _ownerWindow = null;
    }

    private void OwnerWindow_Deactivated(object? sender, EventArgs e) => CloseSuggestions();

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressAutoOpen || ViewModel is not { } vm) return;

        // Binding updates and text composition finish after this event. Open on the next
        // background turn so the list always matches the text that the user can see.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_suppressAutoOpen || (!QueryBox.IsKeyboardFocusWithin && !SmokeForceTypingFocus) ||
                DataContext is not MainViewModel current) return;
            if (current.DeviceOptions.Count == 0)
            {
                CloseSuggestions();
                return;
            }
            OpenSuggestions(0);
        }));
    }

    private void QueryBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                if (SuggestionPopup.IsOpen) MoveSelection(1);
                else OpenCommonSuggestions(0);
                e.Handled = true;
                break;
            case Key.Up:
                if (SuggestionPopup.IsOpen) MoveSelection(-1);
                else OpenCommonSuggestions(Math.Max(0, SuggestionsList.Items.Count - 1));
                e.Handled = true;
                break;
            case Key.Enter:
                if (SuggestionPopup.IsOpen && SuggestionsList.SelectedItem is string selected)
                {
                    Commit(selected);
                    e.Handled = true;
                }
                else
                {
                    CloseSuggestions();
                }
                break;
            case Key.Escape:
                if (SuggestionPopup.IsOpen)
                {
                    CloseSuggestions();
                    e.Handled = true;
                }
                break;
        }
    }

    private void DropDownButton_Click(object sender, RoutedEventArgs e)
    {
        if (SuggestionPopup.IsOpen)
        {
            CloseSuggestions();
            return;
        }
        OpenCommonSuggestions(0);
        QueryBox.Focus();
    }

    private void OpenCommonSuggestions(int selectedIndex)
    {
        if (ViewModel is not { } vm || !IsEnabled) return;
        vm.ShowDefaultDeviceSuggestions();
        OpenSuggestions(selectedIndex);
    }

    private void OpenSuggestions(int selectedIndex)
    {
        if (SuggestionsList.Items.Count == 0) return;
        SuggestionsPanel.Width = Root.ActualWidth;
        SuggestionsList.SelectedIndex = Math.Clamp(selectedIndex, 0, SuggestionsList.Items.Count - 1);
        SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
        SuggestionPopup.IsOpen = true;
    }

    private void CloseSuggestions()
    {
        if (!SuggestionPopup.IsOpen) return;
        SuggestionPopup.IsOpen = false;
    }

    private void MoveSelection(int delta)
    {
        if (SuggestionsList.Items.Count == 0) return;
        var next = Math.Clamp(SuggestionsList.SelectedIndex + delta, 0, SuggestionsList.Items.Count - 1);
        SuggestionsList.SelectedIndex = next;
        if (SuggestionsList.SelectedItem != null) SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
    }

    private void Commit(string device)
    {
        if (ViewModel is not { } vm) return;
        _suppressAutoOpen = true;
        try
        {
            vm.Device = device;
            CloseSuggestions();
            QueryBox.CaretIndex = QueryBox.Text.Length;
        }
        finally
        {
            _suppressAutoOpen = false;
        }
    }

    private void SuggestionsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(SuggestionsList, source) is ListBoxItem { DataContext: string device })
        {
            Commit(device);
            e.Handled = true;
        }
    }

    private void QueryBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!SuggestionPopup.IsOpen) return;
        CloseSuggestions();
    }

    private void SuggestionPopup_Opened(object? sender, EventArgs e)
    {
        // Fit the popup to the input border, including after a window resize.
        if (Root.ActualWidth > 0) SuggestionsPanel.Width = Root.ActualWidth;
    }

    private void SuggestionPopup_Closed(object? sender, EventArgs e)
    {
        // The next typing gesture filters again; a fresh arrow click always shows common devices.
    }
}
