using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SpiffoCON.Services;
using SpiffoCON.ViewModels;

namespace SpiffoCON;

public partial class MainWindow : Window
{
    readonly ServerBook _book = ProfileStore.Load();
    MainViewModel _vm = null!;
    bool _closing;
    bool _switching;
    bool _closeAfterSwitch;
    bool _readyToClose;
    TrayNotifier? _tray;

    public MainWindow()
    {
        InitializeComponent();
        SetUpLogScrolling();
        Attach(new MainViewModel(_book));
        Loaded += (_, _) =>
        {
            (string.IsNullOrEmpty(_vm.Host) ? (UIElement)HostBox : ConsoleInputBox).Focus();
            if (ProfileStore.LoadProblem is { } problem)
                MessageBox.Show(this, problem, "SpiffoCON", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        // the installer of the last update has done its job; a new version is looked for a little after start-up
        _ = Task.Run(() => SpiffoCON.Core.Updates.UpdateCheck.CleanUpDownloads(AppInstall.Version));
        Loaded += async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await CheckForUpdatesAsync(interactive: false);
        };
    }

    /// <summary>
    /// Every server gets its own view model, so nothing loaded for one server (catalog, logs,
    /// accounts, bridge...) carries over to the next.
    /// </summary>
    async void OnSwitchRequested(object? sender, ServerProfile target)
    {
        if (_switching || _closing)
            return;
        _switching = true;
        try
        {
            // let the server list finish its own selection change first
            await Dispatcher.Yield(DispatcherPriority.Background);
            // the character windows show the server being left
            CloseCharacters();
            await _vm.ShutdownAsync();
            _book.Selected = target.Id;
            var before = _vm;
            Attach(new MainViewModel(_book));
            // SpiffoCON's own update is not the server's: what the last check found stays
            _vm.AvailableVersion = before.AvailableVersion;
            _vm.UpdateStatus = before.UpdateStatus;
            _vm.IsCheckingForUpdates = before.IsCheckingForUpdates;
            _vm.SaveProfile();
        }
        finally
        {
            _switching = false;
            if (_closeAfterSwitch)
                _ = Dispatcher.BeginInvoke(Close, DispatcherPriority.Background);
        }
    }

    /// <summary>The tray icon appears with the first notification and goes with the window.</summary>
    void ShowNotification(AppNotification n)
    {
        if (_closing || (n.OnlyWhenInactive && IsActive && WindowState != WindowState.Minimized))
            return;
        _tray ??= new TrayNotifier(() =>
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
        });
        try
        {
            _tray.Show(n.Title, n.Text);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // a notification that can't be shown is not worth an error box
        }
    }

    // ---- the character windows: one per player, beside the main window ----

    readonly Dictionary<string, CharacterWindow> _characters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A question or a dialog belongs to the window the user is working in.</summary>
    Window DialogOwner() => _characters.Values.Cast<Window>().Concat(_vehicles.Values).Concat(_objects.Values).FirstOrDefault(w => w.IsActive) ?? this;

    // one window of objects per player
    readonly Dictionary<string, ObjectsWindow> _objects = new(StringComparer.OrdinalIgnoreCase);

    void ShowObjects(string username)
    {
        if (_closing || _switching)
            return;
        if (_objects.TryGetValue(username, out var open))
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new ObjectsWindow(new ObjectsViewModel(_vm, username));
        PlaceBeside(window, _characters.Count + _vehicles.Count + _objects.Count);
        _objects[username] = window;
        window.Closed += (_, _) => _objects.Remove(username);
        window.Show();
    }

    // one window per vehicle, by its runtime id
    readonly Dictionary<int, VehicleWindow> _vehicles = [];

    void ShowVehicle(int id, string? script)
    {
        if (_closing || _switching)
            return;
        if (_vehicles.TryGetValue(id, out var open))
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new VehicleWindow(new VehicleViewModel(_vm, id, script));
        PlaceBeside(window, _characters.Count + _vehicles.Count);
        _vehicles[id] = window;
        window.Closed += (_, _) => _vehicles.Remove(id);
        window.Show();
    }

    // beside the main window, each a little further so they don't hide each other
    void PlaceBeside(Window window, int count)
    {
        var area = SystemParameters.WorkArea;
        double offset = 40 + 28 * (count % 6);
        double left = WindowState == WindowState.Normal ? Left + offset : area.Left + offset;
        double top = WindowState == WindowState.Normal ? Top + offset : area.Top + offset;
        window.Left = Math.Max(area.Left, Math.Min(left, area.Right - window.Width));
        window.Top = Math.Max(area.Top, Math.Min(top, area.Bottom - window.Height));
    }

    void ShowCharacter(string username)
    {
        if (_closing || _switching)
            return;
        if (_characters.TryGetValue(username, out var open))
        {
            if (open.WindowState == WindowState.Minimized)
                open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new CharacterWindow(new CharacterViewModel(_vm, username));
        PlaceBeside(window, _characters.Count + _vehicles.Count);
        _characters[username] = window;
        window.Closed += (_, _) => _characters.Remove(username);
        window.Show();
    }

    void CloseCharacters()
    {
        foreach (var window in _characters.Values.Cast<Window>().Concat(_vehicles.Values).Concat(_objects.Values).ToList())
            window.Close();
    }

    void Attach(MainViewModel vm)
    {
        _vm = vm;
        DataContext = _vm;
        _vm.ShowCharacter = ShowCharacter;
        _vm.ShowVehicle = ShowVehicle;
        _vm.ShowObjects = ShowObjects;
        _vm.SwitchRequested += OnSwitchRequested;
        _vm.NotificationRaised += (_, n) => ShowNotification(n);
        _vm.Confirm = question =>
            MessageBox.Show(DialogOwner(), question, "SpiffoCON", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        _vm.ChooseHairStyle = (player, styles) =>
        {
            var dialog = new HairWindow(player, styles) { Owner = DialogOwner() };
            return dialog.ShowDialog() == true ? dialog.Chosen : null;
        };

        _vm.Sandbox.PickFile = () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Open SandboxVars.lua",
                Filter = "Sandbox settings (*_SandboxVars.lua)|*_SandboxVars.lua|Lua files (*.lua)|*.lua|All files|*.*",
            };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        };

        _vm.Logs.PickFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the server's Logs folder" };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _vm.Catalog.PickGameFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose your Project Zomboid folder (with media\\texturepacks)" };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _vm.Accounts.PickFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the server's Zomboid folder (the one with db and Saves)" };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _vm.Bridge.PickFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the server's Zomboid\\Lua folder (or Zomboid\\mod_storage\\spiffoconbridge)" };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _vm.Map.PickFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose your Project Zomboid (or dedicated server) folder" };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _vm.Map.CenterRequested += (x, y, zoomIn) => MapView.CenterOn(x, y, minScale: zoomIn ? 0.5 : 0);
        _vm.Map.FitRequested += () => MapView.Fit();
        _vm.Map.PropertyChanged += OnMapChanged;
        _vm.UpdateCheckRequested += interactive => _ = CheckForUpdatesAsync(interactive);
        _vm.TabRequested += header =>
        {
            if (Tabs.Items.OfType<TabItem>().FirstOrDefault(t => t.Header as string == header) is { } tab)
                Tabs.SelectedItem = tab;
        };
        if (Tabs.SelectedItem == MapTab)
            _vm.Map.Activate();

        RconPasswordBox.Password = _vm.RconPassword;
        SftpPasswordBox.Password = _vm.SftpPassword;

        // keep the newest console line in view; deferred because this handler can run before the
        // ListBox has processed the same change, and scrolling then would measure a stale item list
        _vm.ConsoleLines.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is { Count: > 0 })
                Dispatcher.BeginInvoke(ScrollConsoleToEnd, DispatcherPriority.Background);
        };
    }

    /// <summary>Whether the log list shows its last line: new lines keep it there, unless the user scrolled up to read.</summary>
    bool _logAtEnd = true;

    /// <summary>
    /// The Logs tab list stays on its last line: when new lines come in while it is there, and every time
    /// the tab is shown again (a hidden list can't scroll, so it would come back where it was left).
    /// </summary>
    void SetUpLogScrolling()
    {
        LogList.Loaded += (_, _) =>
        {
            _logAtEnd = true;
            Dispatcher.BeginInvoke(ScrollLogToEnd, DispatcherPriority.Loaded);
        };
        LogList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not ScrollViewer viewer)
                return;
            if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
                // the user scrolled: follow the end only from the end
                _logAtEnd = viewer.VerticalOffset >= viewer.ScrollableHeight - 1;
            else if (_logAtEnd)
                viewer.ScrollToEnd();
        }));
    }

    void ScrollLogToEnd()
    {
        if (LogList.Items.Count > 0)
            LogList.ScrollIntoView(LogList.Items[^1]);
        if (FindScrollViewer(LogList) is { } viewer)
            viewer.ScrollToEnd();
    }

    static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if ((child as ScrollViewer ?? FindScrollViewer(child)) is { } found)
                return found;
        }
        return null;
    }

    void ScrollConsoleToEnd()
    {
        if (_vm.ConsoleLines.Count > 0)
            ConsoleList.ScrollIntoView(_vm.ConsoleLines[^1]);
    }

    /// <summary>Enter in the connection fields connects (the button is not the window's default).</summary>
    void ConnectionFields_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _vm.CanEditConnection && e.OriginalSource is TextBox or PasswordBox)
        {
            _vm.ConnectCommand.Execute(null);
            e.Handled = true;
        }
    }

    void RconPasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => _vm.RconPassword = RconPasswordBox.Password;

    void SftpPasswordBox_PasswordChanged(object sender, RoutedEventArgs e) => _vm.SftpPassword = SftpPasswordBox.Password;

    void TestSftp_Click(object sender, RoutedEventArgs e) => Tabs.SelectedItem = FilesTab;

    // double-click on a player (the online sidebar, the Bridge tab): their Character details window
    void OnlineSidebar_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OnRow(OnlineSidebar, e) && OnlineSidebar.SelectedItem is SidebarPlayer player)
            _vm.PlayerActions.ShowDetails(player.Username);
    }

    void BridgePlayers_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListView list && OnRow(list, e) && list.SelectedItem is SpiffoCON.Core.Bridge.BridgePlayer player)
            _vm.PlayerActions.ShowDetails(player.Username);
    }

    // on a row: not on the scroll bar, a column header or the empty space under the rows
    // the animals are read when their list is opened (and by its own button), not at every refresh
    void Animals_Expanded(object sender, RoutedEventArgs e) => _vm.Bridge.ReadAnimalsCommand.Execute(null);

    void Generators_Expanded(object sender, RoutedEventArgs e) => _vm.Bridge.ReadGeneratorsCommand.Execute(null);

    // how the server is doing is read again every few seconds, while its section is open
    void Perf_Expanded(object sender, RoutedEventArgs e) => _vm.Bridge.WatchPerf(true);

    void Perf_Collapsed(object sender, RoutedEventArgs e) => _vm.Bridge.WatchPerf(false);

    void BridgeVehicles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // not on the buttons of the row: a quick second click on Repair is not "open the window"
        if (sender is ListView list && OnRow(list, e) && !InButton(e.OriginalSource as DependencyObject, list)
            && list.SelectedItem is SpiffoCON.Core.Bridge.BridgeVehicle vehicle)
            _vm.Bridge.ShowVehicleCommand.Execute(vehicle);
    }

    static bool InButton(DependencyObject? source, DependencyObject within)
    {
        for (var at = source; at is not null && at != within; at = at is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
        {
            if (at is System.Windows.Controls.Primitives.ButtonBase)
                return true;
        }
        return false;
    }

    static bool OnRow(ItemsControl list, MouseButtonEventArgs e) =>
        e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is not null;

    // with the Map tab open, a click on a player (also the one already selected) shows and follows them there
    void OnlineSidebar_Click(object sender, MouseButtonEventArgs e)
    {
        if (Tabs.SelectedItem != MapTab || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(OnlineSidebar, source) is not ListBoxItem { DataContext: SidebarPlayer player })
            return;
        _vm.Map.Show(player.Username);
        _vm.Map.Follow = true;
    }

    // a player picked on the map is the one selected in the sidebar too
    void OnMapChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MapViewModel.SelectedPlayer) && sender is MapViewModel map)
            OnlineSidebar.SelectedItem = _vm.SidebarPlayers.FirstOrDefault(p => p.Username.Equals(map.SelectedPlayer, StringComparison.OrdinalIgnoreCase));
    }

    // right-click on a player's marker: the player menu instead of the map's own
    void MapView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (MapView.PlayerNameAt(Mouse.GetPosition(MapView)) is { } player)
        {
            e.Handled = true;
            Controls.PlayerMenu.Open(_vm, player, MapView);
        }
    }

    // the map is read the first time its tab is shown (lists and combo boxes inside raise this event too)
    /// <summary>The least and the most space on each side of a tab's title (on top of the theme's own 6 px).</summary>
    const double TightTabPadding = -3, WideTabPadding = 10;

    void Tabs_SizeChanged(object sender, SizeChangedEventArgs e) => SpaceTabs();

    /// <summary>
    /// Spreads the tab titles over the room there is: well apart when the tabs have the window, closer
    /// when the connection panel is open or the window is narrow, always on one row.
    /// </summary>
    void SpaceTabs()
    {
        var items = Tabs.Items.OfType<TabItem>().ToList();
        if (items.Count == 0 || Tabs.ActualWidth <= 0)
            return;
        double current = items[0].Padding.Left;
        // what the titles take by themselves, without the space this method gives them
        double bare = items.Sum(i => i.DesiredSize.Width) - 2 * current * items.Count;
        // a little room to spare: the selected title is bold, a few pixels wider
        double each = Math.Floor((Tabs.ActualWidth - bare - 12) / (2 * items.Count));
        each = Math.Clamp(each, TightTabPadding, WideTabPadding);
        if (each == current)
            return;
        foreach (var item in items)
            item.Padding = new Thickness(each, 0, each, 0);
    }

    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs && Tabs.SelectedItem == MapTab)
            _vm.Map.Activate();
    }

    void ConsoleInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                _vm.SendConsoleCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Down:
                _vm.BrowseHistory(e.Key == Key.Up ? -1 : 1);
                ConsoleInputBox.CaretIndex = ConsoleInputBox.Text.Length;
                e.Handled = true;
                break;
        }
    }

    void LogMessage_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.Logs.SendMessageCommand.Execute(null);
            e.Handled = true;
        }
    }

    void ConsoleList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CopyConsole_Click(sender, e);
            e.Handled = true;
        }
    }

    void CopyConsole_Click(object sender, RoutedEventArgs e)
    {
        var lines = ConsoleList.SelectedItems.Count > 0
            ? ConsoleList.SelectedItems.Cast<ConsoleLine>().OrderBy(l => _vm.ConsoleLines.IndexOf(l))
            : _vm.ConsoleLines.AsEnumerable();
        var text = string.Join(Environment.NewLine, lines.Select(l => $"{l.TimeText} {l.Text}"));
        if (text.Length > 0)
            SafeClipboard.SetText(text);
    }

    /// <summary>Inserts the color tag at the cursor; the color applies from there on.</summary>
    void ColorPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ColorPreset preset })
            return;
        var tag = preset.Color.ToTag();
        int caret = MessageEditor.CaretIndex;
        MessageEditor.SelectedText = tag;
        MessageEditor.CaretIndex = caret + tag.Length;
        MessageEditor.Focus();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_readyToClose)
            return;
        // from here on the window closes only once the shutdown below is done
        e.Cancel = true;
        if (_closing)
            return;
        if (_switching)
        {
            // a server switch is building the next view model: close when it is done
            _closeAfterSwitch = true;
            return;
        }
        // closed by the update's installer: the user already said the work in progress could go
        if (!_updating && !_vm.ConfirmLeaving("Close SpiffoCON"))
            return;
        // let the RCON connection close cleanly, then close for real
        _closing = true;
        CloseCharacters();
        // checked again: the countdown may have ended while the question was open
        if (_vm.Maintenance.IsCountingDown)
            await _vm.Maintenance.CancelRestartCommand.ExecuteAsync(null);
        await _vm.ShutdownAsync();
        _tray?.Dispose();
        _tray = null;
        // ShutdownAsync may finish synchronously, i.e. still inside this Closing event, where
        // WPF refuses Close(); run it after the event instead
        _readyToClose = true;
        await Dispatcher.BeginInvoke(Close, DispatcherPriority.Background);
    }
}
