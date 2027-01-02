using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopProjection;

internal sealed class ControlPanel : Form
{
    private enum Destination { Preview, Desktop }

    private static readonly string DataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProjectionNames.App);
    private static readonly string Profile = Path.Combine(DataFolder, "WebView2");
    internal static string SettingsPath => Path.Combine(DataFolder, Environment.IsPrivilegedProcess ? "last-task-manager.dat" : "last-projection.dat");
    private readonly string? _settingsPath;
    private LastProjection? _last;
    private bool _trayHintShown, _wasRunning;
    private readonly TextBox _page = new(), _folder = new(), _region = new(), _hotkey = new();
    private readonly ComboBox _preset = Selector(), _destination = Selector(), _display = Selector();
    private readonly TableLayoutPanel _pageRow, _folderRow, _displayRow, _regionRow, _displayRows = Stack();
    private readonly Dictionary<string, ComboBox> _modes = new(StringComparer.Ordinal);
    private ProjectionRequest _desktop;
    private readonly CheckBox _consent = new() { Height = 44 };
    private readonly Label _environmentLabel = Caption(), _safetyLabel = Caption(), _noticeLabel = Caption(),
        _placementNote = Caption(), _summary = Caption(), _readiness = Caption();
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 96, Visible = false };
    private readonly Button _start = new() { Text = "Start", AutoSize = true };
    private readonly Button _stop = new() { Text = "Stop", AutoSize = true };
    private readonly Button _register = new() { Text = "Register hotkey", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Button _auto = new() { Text = "Auto", AutoSize = true };
    private readonly SessionObserver _observer;
    private readonly ProjectionSession _session;
    internal NotifyIcon Tray { get; }
    private readonly ToolStripItem _trayStart, _trayStop;
    private readonly List<PerDisplaySurface> _perDisplaySurfaces = [];
    private global::Windows.System.DispatcherQueueController? _compositionQueue;
    private bool _compositionShutdownStarted, _compositionShutdownComplete;
    private bool _closing;
    private bool _starting;
    private bool _refreshingDisplays;
    private string? _preferredDisplay;
    private ContentSource? _content;
    private Failure? _hotkeyFailure;
    private SessionSnapshot _environment;
    private IReadOnlyList<DisplayArea> _displays = [];

    public ControlPanel(HostOptions options, string? settingsPath, bool restoreLast = false)
    {
        _settingsPath = settingsPath;
        Failure? warning = null;
        if (settingsPath is not null) (_last, warning) = LastProjection.Load(settingsPath);
        if (restoreLast && _last is not null) options = _last.Options();
        SuspendLayout();
        Text = $"{ProjectionNames.App} · Controls";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(680, 640);
        MinimumSize = new Size(580, 540);
        StartPosition = FormStartPosition.CenterScreen;
        AddChoices(_preset, options.Preset, ProjectionNames.Label);
        AddChoices(_destination, options.Placement == Placement.Preview ? Destination.Preview : Destination.Desktop,
            value => value == Destination.Preview ? "Preview window" : "Desktop");
        _desktop = options.Request(approved: false) with
        {
            Placement = options.Placement == Placement.Preview ? Placement.AboveIcons : options.Placement,
        };
        if (options.Preset == ContentPreset.FileExplorer) _folder.Text = options.Source ?? "";
        else _page.Text = options.Source ?? "";
        _region.Text = options.Region is { } region
            ? FormattableString.Invariant($"{region.X},{region.Y},{region.Width},{region.Height}") : "auto";
        _hotkey.Text = options.Hotkey.Label;
        _preferredDisplay = options.DisplayId;
        _environment = SessionProbe.Read();

        _observer = new SessionObserver();
        _session = new ProjectionSession(CreateSurface);
        _session.Changed += RenderStatus;
        _session.ContentNotice += ShowNotice;
        var filePicker = new Button { Text = "Choose file…", AutoSize = true };
        var folderPicker = new Button { Text = "Choose folder…", AutoSize = true };
        filePicker.Click += (_, _) => ChooseFile();
        folderPicker.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
        };
        _page.TextChanged += (_, _) => SelectionChanged();
        _folder.TextChanged += (_, _) => SelectionChanged();
        _preset.SelectedIndexChanged += (_, _) =>
        {
            if (Preset != ContentPreset.WebPage && !OnDesktop) _destination.SelectedItem = Destination.Desktop;
            else SelectPlacement();
        };
        _destination.SelectedIndexChanged += (_, _) => SelectPlacement();
        _observer.StopRequested += () => _session.Suspend("EmergencyHotkey");
        _observer.EnvironmentChanged += reason => RefreshEnvironment(reason);
        _display.SelectedIndexChanged += (_, _) =>
        {
            if (_refreshingDisplays) return;
            if (_display.SelectedItem is DisplayChoice choice) _preferredDisplay = choice.Area.Id;
            SelectionChanged();
        };
        _region.TextChanged += (_, _) => SelectionChanged();
        _hotkey.TextChanged += (_, _) => SelectionChanged();
        _consent.CheckedChanged += (_, _) => RefreshActions();

        _register.Click += (_, _) => RegisterHotkey();
        _refresh.Click += (_, _) =>
        {
            RefreshEnvironment();
            if (OnDesktop && _modes.Count > 0) ChooseDisplays();
        };
        _auto.Click += (_, _) => _region.Text = "auto";
        _start.Click += async (_, _) => await StartSurfaceAsync();
        _stop.Click += (_, _) => _session.Suspend("UserPause");
        var exit = new Button { Text = "Exit", AutoSize = true };
        exit.Click += (_, _) => Close();
        var details = new Button { Text = "Diagnostics", AutoSize = true };
        details.Click += (_, _) => _status.Visible = !_status.Visible;
        _summary.ForeColor = SystemColors.HotTrack;
        _noticeLabel.Visible = false;
        _pageRow = Field("Address or file", _page, filePicker);
        _folderRow = Field("Folder", _folder, folderPicker);
        _displayRow = Field("Display", _display);
        _regionRow = Field("Region (px)", _region, _auto);
        var settings = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        settings.Controls.Add(Stack(
            Group("Content", Field("Preset", _preset), _pageRow, _folderRow),
            Group("Placement", Field("Show in", _destination, _refresh), _displayRow, _displayRows, _regionRow, _placementNote),
            Group("Stop hotkey", Field("Hotkey", _hotkey, _register), _safetyLabel)));
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 3,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Stack(_summary, _environmentLabel, _noticeLabel));
        layout.Controls.Add(settings);
        var actions = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.AddRange([_start, _stop, exit, details]);
        layout.Controls.Add(Stack(_consent, _readiness, actions, _status));
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open controls", null, (_, _) => ShowControls());
        _trayStart = menu.Items.Add(_last?.MenuLabel() ?? "Start last projection", null, async (_, _) => await StartSurfaceAsync(fromTray: true));
        _trayStop = menu.Items.Add("Stop", null, (_, _) => _session.Suspend("TrayPause"));
        menu.Items.Add("Exit", null, (_, _) => Close());
        Tray = new NotifyIcon
        {
            Icon = Icon.ExtractIcon(typeof(ControlPanel).Assembly.Location, 0, smallIcon: true)
                ?? throw new ConfigurationException(new("TrayIconUnavailable", "Could not load the DesktopProjection icon.")),
            Text = ProjectionNames.App,
            ContextMenuStrip = menu,
        };
        Tray.DoubleClick += (_, _) => ShowControls();
        Tray.BalloonTipClicked += (_, _) => ShowControls();
        Resize += (_, _) =>
        {
            if (WindowState != FormWindowState.Minimized || !Tray.Visible) return;
            Hide();
            if (_trayHintShown) return;
            _trayHintShown = true;
            Notify("Controls minimized", "Look for DesktopProjection in the system tray or under the hidden icons arrow. Double-click to reopen.");
        };
        _session.Select(options.Placement, options.Layout);
        RefreshEnvironment();
        if (warning is not null) ShowNotice(warning);
        ResumeLayout(true);
    }

    private void Notify(string title, string text)
    {
        Tray.BalloonTipTitle = title;
        Tray.BalloonTipText = text;
        Tray.ShowBalloonTip(5000);
    }

    protected override void OnLoad(EventArgs args)
    {
        base.OnLoad(args);
        var area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        CenterToScreen();
    }

    protected override void OnShown(EventArgs args)
    {
        base.OnShown(args);
        Tray.Visible = true;
        RegisterHotkey();
    }

    internal void ShowControls(bool reopen = false)
    {
        if (_closing || IsDisposed) return;
        // A relaunch can recover the icon even if Explorer's restart broadcast never reached us.
        if (reopen && Tray.Visible)
        {
            Tray.Visible = false;
            Tray.Visible = true;
        }
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    internal static IReadOnlyList<DisplayArea> ReadDisplays()
    {
        var previous = NativeMethods.SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero)
            throw new ConfigurationException(new("DisplayDpiContextFailed", "Physical display coordinates are unavailable.", Marshal.GetLastWin32Error()));
        try
        {
            return Screen.AllScreens.Select(listed =>
            {
                var bounds = listed.Bounds;
                var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
                // AllScreens caches Screen instances, including previously read working areas.
                var screen = Screen.FromPoint(center);
                if (screen.DeviceName != listed.DeviceName || screen.Bounds != bounds)
                    throw new ConfigurationException(new("DisplayUnavailable", "A display changed during the display query."));
                var probe = new NativeWindow();
                try
                {
                    probe.CreateHandle(new CreateParams
                    {
                        Caption = "DesktopProjection.DisplayDpiProbe",
                        Style = unchecked((int)0x80000000),
                        ExStyle = NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
                        X = center.X, Y = center.Y,
                        Width = 1, Height = 1,
                    });
                    var dpi = NativeMethods.GetDpiForWindow(probe.Handle);
                    if (dpi == 0)
                        throw new ConfigurationException(new("DisplayDpiUnavailable", "Effective display DPI is unavailable; no default was substituted."));
                    return new DisplayArea(screen.DeviceName, screen.Primary, bounds, screen.WorkingArea, dpi);
                }
                finally
                {
                    var handle = probe.Handle;
                    probe.DestroyHandle();
                    if (handle != IntPtr.Zero && NativeMethods.IsWindow(handle))
                        throw new ConfigurationException(new("DisplayDpiCleanupFailed", "The hidden display query window was not released."));
                }
            }).ToArray();
        }
        catch (Win32Exception exception)
        {
            throw new ConfigurationException(new("DisplayDpiUnavailable", "The hidden display DPI query failed.", exception.NativeErrorCode));
        }
        finally
        {
            if (NativeMethods.SetThreadDpiAwarenessContext(previous) == IntPtr.Zero)
                throw new ConfigurationException(new("DisplayDpiContextRestoreFailed", "The display query's DPI context could not be restored.", Marshal.GetLastWin32Error()));
        }
    }

    private static ComboBox Selector() => new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private static Label Caption() => new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(3) };

    private static void AddChoices<T>(ComboBox selector, T selected, Func<T, string> label) where T : struct, Enum
    {
        selector.FormattingEnabled = true;
        selector.Format += (_, args) => { if (args.ListItem is T value) args.Value = label(value); };
        selector.Items.AddRange(Enum.GetValues<T>().Cast<object>().ToArray());
        selector.SelectedItem = selected;
    }

    private static TableLayoutPanel Stack(params Control[] controls)
    {
        var stack = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, ColumnCount = 1, Margin = Padding.Empty };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in controls)
        {
            control.Dock = control is Label ? DockStyle.Fill : DockStyle.Top;
            stack.Controls.Add(control);
        }
        return stack;
    }

    private static GroupBox Group(string title, params Control[] rows)
    {
        var group = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8) };
        group.Controls.Add(Stack(rows));
        return group;
    }

    private static TableLayoutPanel Field(string title, Control value, params Button[] buttons)
    {
        var row = new TableLayoutPanel { AutoSize = true, RowCount = 1, ColumnCount = 2 + buttons.Length, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(new Label { Text = title, AutoSize = true, Anchor = AnchorStyles.Left });
        value.AccessibleName = title;
        value.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        row.Controls.Add(value);
        foreach (var button in buttons)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.Controls.Add(button);
        }
        return row;
    }

    private void RefreshDisplays(IReadOnlyList<DisplayArea> displays)
    {
        if (_displays.SequenceEqual(displays)) return;
        _consent.Checked = false;
        _displays = displays;
        var choices = displays.Select(area => new DisplayChoice(area)).ToArray();
        _refreshingDisplays = true;
        try
        {
            _display.DataSource = choices;
            _display.SelectedItem = _preferredDisplay is null
                ? choices.FirstOrDefault(choice => choice.Area.Primary)
                : choices.FirstOrDefault(choice => choice.Area.Id == _preferredDisplay);
            if (_preferredDisplay is null && _display.SelectedItem is DisplayChoice selected)
                _preferredDisplay = selected.Area.Id;
            _displayRows.SuspendLayout();
            while (_displayRows.Controls.Count > 0) _displayRows.Controls[0].Dispose();
            _modes.Clear();
            foreach (var area in displays)
            {
                var mode = Selector();
                AddChoices(mode, _desktop.ModeFor(area), ProjectionNames.Label);
                _modes.Add(area.Id, mode);
                var name = area.Id[(area.Id.LastIndexOf('\\') + 1)..];
                var row = Field(name + (area.Primary ? " (main)" : ""), mode);
                row.Dock = DockStyle.Top;
                mode.AccessibleName = area.Id;
                mode.AccessibleDescription = $"{area.Bounds.Width} × {area.Bounds.Height}";
                _displayRows.Controls.Add(row);
                mode.SelectedIndexChanged += (_, _) => { if (!_refreshingDisplays) ChooseDisplays(); };
            }
        }
        finally
        {
            _displayRows.ResumeLayout(true);
            _refreshingDisplays = false;
        }
    }

    private void RefreshEnvironment(string? change = null)
    {
        if (_closing) return;
        _environment = SessionProbe.Read();
        IReadOnlyList<DisplayArea> displays;
        try { displays = ReadDisplays(); }
        catch (ConfigurationException exception)
        {
            RefreshDisplays([]);
            _session.Fail(exception.Failure);
            return;
        }
        RefreshDisplays(displays);
        if (change is null)
        {
            if (displays.Count > 0 && _session.Status.Failure?.Code.StartsWith("Display", StringComparison.Ordinal) == true)
                _session.Suspend("DisplaysRefreshed");
            _session.UpdateEnvironment(_environment, SafetyReady);
        }
        else
            _session.ChangeEnvironment(change, _environment, displays, SafetyReady);
        if (_environment.Failure is { } failure) _session.Fail(failure);
    }

    private bool SafetyReady => _observer.Ready && _hotkeyFailure is null;
    private bool HotkeyEdited => _observer.HotkeyLabel is { } registered && registered != _hotkey.Text;
    private bool Running => _session.Status.ResumeOnUnlock || _session.Status.State is ProjectionState.Active or ProjectionState.Attaching;
    private bool OnDesktop => _destination.SelectedItem is Destination.Desktop;
    private ContentPreset Preset => (ContentPreset)_preset.SelectedItem!;
    private bool CustomRegion => Preset == ContentPreset.WebPage && (!OnDesktop || _desktop.Layout == DisplayLayout.SelectedDisplay);

    private void RegisterHotkey()
    {
        if (_closing || Running) return;
        var previousFailure = _hotkeyFailure;
        try
        {
            var hotkey = Hotkey.Parse(_hotkey.Text);
            _hotkeyFailure = _observer.RegisterStop(hotkey);
            if (_hotkeyFailure is null) _hotkey.Text = hotkey.Label;
        }
        catch (ConfigurationException exception) { _hotkeyFailure = exception.Failure; }
        if (_hotkeyFailure is not null) _session.Fail(_hotkeyFailure);
        else if (previousFailure is not null && _session.Status.Failure == previousFailure)
            _session.Suspend("HotkeyRegistered");
        _session.UpdateEnvironment(_environment, SafetyReady);
    }

    private void ChooseFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose a page",
            Filter = "Web pages (*.html;*.htm)|*.html;*.htm|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _page.Text = dialog.FileName;
    }

    private void SelectionChanged()
    {
        _consent.Checked = false;
        RefreshActions();
    }

    private void ChooseDisplays()
    {
        _desktop = ProjectionRequest.Desktop(_modes.Select(pair => (pair.Key, (DisplayMode)pair.Value.SelectedItem!)));
        SelectPlacement();
    }

    private void SelectPlacement()
    {
        if (_closing || _starting || Running) return;
        _consent.Checked = false;
        if (OnDesktop) _session.Select(_desktop.Placement, _desktop.Layout);
        else _session.Select(Placement.Preview, DisplayLayout.SelectedDisplay);
    }

    private bool CanStart(out ProjectionRequest? request, out ContentSource? content, out string reason, bool fromTray = false)
    {
        request = null;
        content = null;
        reason = "Stop closes the projection. Start opens it again.";
        if (_starting || _closing || Running) return false;
        if (!OnDesktop && _display.SelectedItem is not DisplayChoice)
        {
            reason = "Select a current display or refresh the display list.";
            return false;
        }
        try
        {
            if (!_environment.Elevated && Preset != ContentPreset.TaskManager)
                content = ContentSource.Create(Preset == ContentPreset.FileExplorer ? _folder.Text : _page.Text, Preset);
            var region = !CustomRegion || _region.Text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? null : HostOptions.ParseRegion(_region.Text);
            request = OnDesktop
                ? _desktop with { Region = region, AttachmentApproved = _consent.Checked || fromTray, Preset = Preset }
                : new(Placement.Preview, DisplayLayout.SelectedDisplay, _preferredDisplay, region, false, Preset: Preset);
            var failure = ProjectionPolicy.Evaluate(request, _environment, _displays, SafetyReady).Failure;
            // Explain an invalid placement before asking for approval, without changing the real veto.
            var message = failure?.Code is "AttachmentApprovalRequired" or "SafetyControlUnavailable"
                ? ProjectionPolicy.Evaluate(request with { AttachmentApproved = true }, _environment, _displays, true).Failure?.Message ?? failure.Message
                : failure?.Message;
            reason = HotkeyEdited ? "Register the edited stop hotkey before starting."
                : message ?? "Ready. Press Start to open the projection.";
            return !HotkeyEdited && failure is null;
        }
        catch (ConfigurationException exception)
        {
            reason = exception.Failure.Message;
            return false;
        }
    }

    private async Task StartSurfaceAsync(bool fromTray = false)
    {
        if (_starting || _closing || Running) return;
        if (!CanStart(out var request, out var content, out var reason, fromTray) || request is null)
        {
            if (fromTray)
            {
                _consent.Checked = false;
                _readiness.Text = reason;
                ShowControls();
            }
            return;
        }
        _starting = true;
        try
        {
            _noticeLabel.Visible = false;
            _environment = SessionProbe.Read();
            var displays = ReadDisplays();
            var selection = LastProjection.Capture(request, content, _hotkey.Text, displays);
            var changed = !_displays.SequenceEqual(displays);
            if (changed) RefreshDisplays(displays);
            // A tray click approves only the exact successful selection. Work areas are recalculated at Start.
            if (fromTray ? _last?.Matches(selection) != true : changed)
            {
                _consent.Checked = false;
                _session.Fail(new("DisplayChanged", "Displays or settings changed. Review the projection and confirm again."));
                return;
            }
            _content = content;
            await _session.StartAsync(request, _environment, displays, SafetyReady);
            if (_session.Status.State == ProjectionState.Active)
            {
                _last = selection;
                _trayStart.Text = selection.MenuLabel();
                if (_settingsPath is not null && selection.Save(_settingsPath) is { } warning)
                    ShowNotice(warning);
            }
        }
        catch (ConfigurationException exception)
        {
            _session.Fail(exception.Failure);
        }
        finally
        {
            _starting = false;
            if (!_closing) RefreshActions();
            if (fromTray && _session.Status.Failure is not null) ShowControls();
        }
    }

    private void RenderStatus(ProjectionStatus status)
    {
        Console.WriteLine(HostJson.Serialize(status));
        if (_closing) return;
        var state = status.ResumeOnUnlock ? "Locked" : status.State switch
        {
            ProjectionState.Active => $"Active · {ProjectionNames.Label(Preset)}",
            ProjectionState.Probing or ProjectionState.Attaching => "Starting",
            _ => "Stopped",
        };
        Tray.Text = $"{ProjectionNames.App} · {state}";
        if (_wasRunning && !Running && !Visible && Tray.Visible)
        {
            var reason = status.Failure?.Message ?? status.Reason switch
            {
                "DisplayOrSettingsChanged" => "Your displays or their working areas changed.",
                "SystemSuspending" or "SystemResumed" => "Windows entered or resumed from sleep.",
                "ShellLifecycleChanged" => "Windows Explorer restarted.",
                "SessionChanged" or "SessionLocked" or "EnvironmentUnavailable" => "The Windows session or stop hotkey is no longer available.",
                _ => null,
            };
            if (reason is not null) Notify("Projection stopped", reason);
        }
        _wasRunning = Running;
        _status.Text = JsonSerializer.Serialize(status, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true });
        _summary.Text = status.Failure is { } failure ? $"{failure.Code}: {failure.Message}"
            : status.ResumeOnUnlock ? "Locked · The projection returns after unlock"
            : status.State == ProjectionState.Active ? $"Active · {ProjectionNames.Label(Preset)} · {ProjectionNames.Label(status.Placement)}"
            : status.State == ProjectionState.Suspended ? $"Stopped · {status.Reason}" : status.State.ToString();
        _environmentLabel.Text = $"Session {_environment.SessionId} · {_environment.Kind} · " +
            $"{(!_environment.Connected ? "Disconnected" : _environment.Unlocked ? "Unlocked" : "Locked")} · Displays: {_displays.Count}";
        _placementNote.Text = (status.Placement, Preset) switch
        {
            (_, ContentPreset.TaskManager) => "Windows Task Manager opens on each selected display. Stop closes these instances.",
            (Placement.Preview, _) => "A regular window. It does not change the desktop.",
            (_, ContentPreset.FileExplorer) => "Each display has its own folder view in its working area. File operations affect the real files.",
            (Placement.BehindIcons, ContentPreset.GoogleEarth) => "Earth fills the working areas. If an announcement covers the globe, dismiss it in a preview first.",
            (_, ContentPreset.GoogleEarth) => "One globe spans the selected working areas. Taskbars stay clear.",
            _ => "One page spans the selected working areas. Application windows can cover it.",
        };
        if (status.Placement == Placement.Mixed && Preset is ContentPreset.WebPage or ContentPreset.GoogleEarth)
            _placementNote.Text += " Browser menus are unavailable.";
        _consent.Text = (status.Placement == Placement.AboveIcons
            ? "I approve attaching to Explorer's desktop. "
            : "I approve attaching to Explorer's desktop and preparing its wallpaper layer. ") +
            "If the projection stops responding, the desktop may too.";
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (_closing) return;
        var configurable = !_starting && !Running;
        _start.Enabled = CanStart(out _, out _, out var reason);
        _readiness.Text = reason;
        _stop.Enabled = _trayStop.Enabled = Running;
        _trayStart.Enabled = configurable && _last is not null;
        _preset.Enabled = _destination.Enabled = configurable;
        _pageRow.Enabled = _folderRow.Enabled = configurable && !_environment.Elevated;
        _pageRow.Visible = Preset == ContentPreset.WebPage;
        _folderRow.Visible = Preset == ContentPreset.FileExplorer;
        _consent.Enabled = _hotkey.Enabled = _register.Enabled = _refresh.Enabled = configurable;
        _displayRow.Enabled = _regionRow.Enabled = _displayRows.Enabled = configurable;
        _displayRow.Visible = !OnDesktop;
        _displayRows.Visible = OnDesktop;
        _regionRow.Visible = CustomRegion;
        _consent.Visible = OnDesktop;
        _safetyLabel.Text = _hotkeyFailure is { } failure ? $"{failure.Code}: {failure.Message}"
            : HotkeyEdited ? $"Not applied. Registered stop hotkey: {_observer.HotkeyLabel}."
            : SafetyReady ? $"Registered: {_observer.HotkeyLabel}. Stops the projection."
            : "The stop hotkey registers when controls open.";
    }

    private IProjectionSurface CreateSurface(ProjectionPlan plan)
    {
        if (plan.Preset == ContentPreset.TaskManager) return new TaskManagerSurface(plan);
        var content = _content ?? throw new InvalidOperationException("No content was selected.");
        if (plan.Preset == ContentPreset.FileExplorer) return new ExplorerSurface(plan, content.Uri.LocalPath);
        return plan.Placement == Placement.Mixed
            ? CreatePerDisplaySurface(plan, content) : new ProjectionSurface(plan, content, Profile);
    }

    private PerDisplaySurface CreatePerDisplaySurface(ProjectionPlan plan, ContentSource content)
    {
        try
        {
            _compositionQueue ??= CompositionInterop.CreateQueue();
            _perDisplaySurfaces.RemoveAll(surface => surface.IsDisposed && surface.Disposal.IsCompleted);
            var surface = new PerDisplaySurface(plan, content, Profile);
            _perDisplaySurfaces.Add(surface);
            return surface;
        }
        catch (Exception exception) when (exception is COMException or Win32Exception or InvalidOperationException)
        {
            throw new SurfaceException(new("PerDisplaySurfaceCreationFailed", "The per-display renderer could not be created.", exception.HResult));
        }
    }

    private void ShowNotice(Failure notice)
    {
        Console.WriteLine(HostJson.Serialize(new { schemaVersion = 1, notice }));
        if (_closing) return;
        _noticeLabel.Text = $"Content notice: {notice.Code}. {notice.Message}";
        _noticeLabel.Visible = true;
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (args.CloseReason == CloseReason.WindowsShutDown)
        {
            // Sign-out is still a query: stop the scene, but keep controls usable if another app cancels.
            _session.Suspend("SessionEnding");
            base.OnFormClosing(args);
            return;
        }
        ReleaseHost();
        if (_compositionQueue is not null && !_compositionShutdownComplete)
        {
            // Release composition surfaces and their dispatcher deterministically before the window closes.
            args.Cancel = true;
            if (!_compositionShutdownStarted)
            {
                _compositionShutdownStarted = true;
                _ = ShutdownCompositionAsync();
            }
            return;
        }
        base.OnFormClosing(args);
    }

    private async Task ShutdownCompositionAsync()
    {
        try
        {
            foreach (var surface in _perDisplaySurfaces)
            {
                try { await surface.Disposal.WaitAsync(TimeSpan.FromSeconds(25)); }
                catch (TimeoutException)
                {
                    HostJson.WriteFailure(new("PerDisplayCleanupTimeout", "A per-display renderer did not finish closing within 25 seconds."));
                }
            }
            await _compositionQueue!.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or TimeoutException)
        {
            HostJson.WriteFailure(new("CompositionShutdownFailed", "The composition dispatcher did not shut down cleanly.", exception.HResult));
        }
        finally
        {
            _compositionShutdownComplete = true;
            Close();
        }
    }

    private void ReleaseHost()
    {
        if (_closing) return;
        _closing = true;
        _summary.Text = "Closing…";
        _start.Enabled = _stop.Enabled = false;
        try { _session.Dispose(); }
        finally
        {
            _observer.Dispose();
            Tray.Visible = false;
            Tray.ContextMenuStrip?.Dispose();
            Tray.Icon?.Dispose();
            Tray.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReleaseHost();
        base.Dispose(disposing);
    }

    private sealed record DisplayChoice(DisplayArea Area)
    {
        public override string ToString() =>
            $"{Area.Id}{(Area.Primary ? " (primary)" : "")}: {Area.WorkingArea.Width}x{Area.WorkingArea.Height}, {Area.Dpi * 100.0 / 96:0.#}%";
    }
}
