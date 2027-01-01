using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopProjection;

internal sealed class ControlPanel : Form
{
    private static readonly string Profile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProjectionNames.App, "WebView2");
    private readonly TextBox _page = new(), _region = new(), _hotkey = new();
    private readonly ComboBox _placement = Selector(), _layout = Selector(), _display = Selector();
    private readonly CheckedListBox _foregroundDisplays = new() { CheckOnClick = true, Height = 72, IntegralHeight = false };
    private readonly TableLayoutPanel _foregroundRow;
    private readonly CheckBox _consent = new() { Height = 44 };
    private readonly Label _environmentLabel = Caption(), _safetyLabel = Caption(), _noticeLabel = Caption(),
        _placementNote = Caption(), _summary = Caption(), _readiness = Caption();
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 96, Visible = false };
    private readonly Button _browse = new() { Text = "Choose file…", AutoSize = true };
    private readonly Button _start = new() { Text = "Start", AutoSize = true };
    private readonly Button _stop = new() { Text = "Stop (closes page)", AutoSize = true };
    private readonly Button _register = new() { Text = "Register hotkey", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Button _auto = new() { Text = "Auto", AutoSize = true };
    private readonly SessionObserver _observer;
    private readonly ProjectionSession _session;
    private readonly NotifyIcon _tray;
    private readonly HashSet<string> _foregroundSelection;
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

    public ControlPanel(HostOptions options)
    {
        SuspendLayout();
        Text = $"{ProjectionNames.App} · Controls";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(680, 640);
        MinimumSize = new Size(580, 540);
        StartPosition = FormStartPosition.CenterScreen;
        _page.Text = options.Source ?? "";
        AddChoices(_placement, options.Placement, ProjectionNames.Label);
        AddChoices(_layout, options.Layout, ProjectionNames.Label);
        _region.Text = options.Region is { } region
            ? FormattableString.Invariant($"{region.X},{region.Y},{region.Width},{region.Height}") : "auto";
        _hotkey.Text = options.Hotkey.Label;
        _preferredDisplay = options.DisplayId;
        _foregroundSelection = new(options.ForegroundDisplays ?? [], StringComparer.Ordinal);
        _environment = SessionProbe.Read();

        _observer = new SessionObserver();
        _session = new ProjectionSession(CreateSurface);
        _session.Changed += RenderStatus;
        _page.TextChanged += (_, _) => RefreshActions();
        _browse.Click += (_, _) => ChooseFile();
        _placement.SelectedIndexChanged += (_, _) => SelectPlacement();
        _layout.SelectedIndexChanged += (_, _) => SelectPlacement();
        _observer.StopRequested += () => _session.Suspend("EmergencyHotkey");
        _observer.EnvironmentChanged += reason => RefreshEnvironment(reason);
        _display.SelectedIndexChanged += (_, _) =>
        {
            if (_refreshingDisplays) return;
            if (_display.SelectedItem is DisplayChoice choice) _preferredDisplay = choice.Area.Id;
            SelectionChanged();
        };
        _foregroundDisplays.ItemCheck += (_, args) =>
        {
            if (_refreshingDisplays || _foregroundDisplays.Items[args.Index] is not DisplayChoice choice) return;
            _foregroundSelection.IntersectWith(_displays.Select(display => display.Id));
            if (args.NewValue == CheckState.Checked) _foregroundSelection.Add(choice.Area.Id);
            else _foregroundSelection.Remove(choice.Area.Id);
            SelectionChanged();
        };
        _region.TextChanged += (_, _) => SelectionChanged();
        _hotkey.TextChanged += (_, _) => SelectionChanged();
        _consent.CheckedChanged += (_, _) => RefreshActions();

        _register.Click += (_, _) => RegisterHotkey();
        _refresh.Click += (_, _) => RefreshEnvironment();
        _auto.Click += (_, _) => _region.Text = "auto";
        _start.Click += async (_, _) => await StartSurfaceAsync();
        _stop.Click += (_, _) => _session.Suspend("UserPause");
        var exit = new Button { Text = "Exit", AutoSize = true };
        exit.Click += (_, _) => Close();
        var details = new Button { Text = "Diagnostics", AutoSize = true };
        details.Click += (_, _) => _status.Visible = !_status.Visible;
        _summary.ForeColor = SystemColors.HotTrack;
        _noticeLabel.Visible = false;
        _foregroundRow = Field("Above icons on", _foregroundDisplays);
        var settings = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        settings.Controls.Add(Stack(
            Group("Page", Field("Address or file", _page, _browse)),
            Group("Placement", Field("Show in", _placement), _placementNote, Field("Displays", _layout),
                Field("Display", _display, _refresh), Field("Region (px)", _region, _auto), _foregroundRow),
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
        menu.Items.Add("Stop (closes page)", null, (_, _) => _session.Suspend("TrayPause"));
        menu.Items.Add("Exit", null, (_, _) => Close());
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application, Text = ProjectionNames.App,
            ContextMenuStrip = menu, Visible = false,
        };
        _tray.DoubleClick += (_, _) => ShowControls();
        _session.Select(options.Placement, options.Layout);
        RefreshEnvironment();
        ResumeLayout(true);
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
        _tray.Visible = true;
        RegisterHotkey();
    }

    private void ShowControls()
    {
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
            return Screen.AllScreens.Select(screen =>
            {
                var bounds = screen.Bounds;
                var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
                if (NativeMethods.MonitorFromPoint(center, 0) == IntPtr.Zero)
                    throw new ConfigurationException(new("DisplayUnavailable", "A display disappeared during the DPI query."));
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
            control.Dock = DockStyle.Top;
            stack.Controls.Add(control);
            if (control is Label)
                stack.ClientSizeChanged += (_, _) => control.MaximumSize = new(Math.Max(1, stack.ClientSize.Width - control.Margin.Horizontal), 0);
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
        if (!_displays.SequenceEqual(displays)) _consent.Checked = false;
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
            _foregroundDisplays.Items.Clear();
            foreach (var choice in choices)
                _foregroundDisplays.Items.Add(choice, _foregroundSelection.Contains(choice.Area.Id));
        }
        finally { _refreshingDisplays = false; }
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

    private void SelectPlacement()
    {
        if (_closing || _starting || _placement.SelectedItem is not Placement placement ||
            _layout.SelectedItem is not DisplayLayout layout) return;
        if (ProjectionPolicy.RequiredLayout(placement) is { } required && layout != required)
        {
            _layout.SelectedItem = required; // Selecting it runs this handler again.
            return;
        }
        _consent.Checked = false;
        _session.Select(placement, layout);
    }

    private bool CanStart(out ProjectionRequest? request, out ContentSource? content, out string reason)
    {
        request = null;
        content = null;
        reason = "Stop closes the page. Start loads it again.";
        if (_starting || _closing || Running) return false;
        var status = _session.Status;
        var span = status.Layout == DisplayLayout.SpanDisplays;
        var displayId = span ? null : (_display.SelectedItem as DisplayChoice)?.Area.Id;
        if (!span && displayId is null)
        {
            reason = "Select a current display or refresh the display list.";
            return false;
        }
        if (status.Placement == Placement.Mixed && !_foregroundSelection.IsSubsetOf(_displays.Select(display => display.Id)))
        {
            reason = "A display chosen for above the icons is not connected. Choose the displays again.";
            return false;
        }
        try
        {
            content = ContentSource.Create(_page.Text);
            var region = span || _region.Text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? null : HostOptions.ParseRegion(_region.Text);
            request = new(status.Placement, status.Layout, displayId, region, _consent.Checked,
                status.Placement == Placement.Mixed ? _foregroundSelection.ToArray() : null);
            var failure = ProjectionPolicy.Evaluate(request, _environment, _displays, SafetyReady).Failure;
            // Explain an invalid placement before asking for approval, without changing the real veto.
            var message = failure?.Code is "AttachmentApprovalRequired" or "SafetyControlUnavailable"
                ? ProjectionPolicy.Evaluate(request with { AttachmentApproved = true }, _environment, _displays, true).Failure?.Message ?? failure.Message
                : failure?.Message;
            reason = HotkeyEdited ? "Register the edited stop hotkey before starting."
                : message ?? "Ready. Start opens the page.";
            return !HotkeyEdited && failure is null;
        }
        catch (ConfigurationException exception)
        {
            reason = exception.Failure.Message;
            return false;
        }
    }

    private async Task StartSurfaceAsync()
    {
        if (!CanStart(out var request, out var content, out _) || request is null) return;
        _starting = true;
        try
        {
            _noticeLabel.Visible = false;
            _environment = SessionProbe.Read();
            var displays = ReadDisplays();
            if (!_displays.SequenceEqual(displays))
            {
                RefreshDisplays(displays);
                _session.Fail(new("DisplayChanged", "Displays changed. Review the placement and confirm again."));
                return;
            }
            _content = content;
            await _session.StartAsync(request, _environment, displays, SafetyReady);
        }
        catch (ConfigurationException exception)
        {
            _session.Fail(exception.Failure);
        }
        finally
        {
            _starting = false;
            if (!_closing) RefreshActions();
        }
    }

    private void RenderStatus(ProjectionStatus status)
    {
        Console.WriteLine(HostJson.Serialize(status));
        if (_closing) return;
        _status.Text = JsonSerializer.Serialize(status, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true });
        _summary.Text = status.Failure is { } failure ? $"{failure.Code}: {failure.Message}"
            : status.ResumeOnUnlock ? "Locked · The page returns after unlock"
            : status.State == ProjectionState.Active ? $"Active · {ProjectionNames.Label(status.Placement)}"
            : status.State == ProjectionState.Suspended ? $"Stopped · {status.Reason}" : status.State.ToString();
        _environmentLabel.Text = $"Session {_environment.SessionId} · {_environment.Kind} · " +
            $"{(!_environment.Connected ? "Disconnected" : _environment.Unlocked ? "Unlocked" : "Locked")} · Displays: {_displays.Count}";
        _placementNote.Text = status.Placement switch
        {
            Placement.AboveIcons => "Covers the desktop icons and receives input. Application windows can cover it.",
            Placement.BehindIcons => "Shows behind the desktop icons, without input. Windows may keep its wallpaper layer after exit.",
            Placement.Mixed => "One page across all displays: above the icons on the displays checked below, behind them on the others. Browser menus are unavailable.",
            _ => "A regular window. It does not change the desktop.",
        };
        _consent.Text = (status.Placement == Placement.AboveIcons
            ? "I approve attaching the page to Explorer's desktop. "
            : "I approve attaching the page to Explorer's desktop and preparing its wallpaper layer. ") +
            "If the page's window stops responding, the desktop may too.";
        RefreshActions();
    }

    private void RefreshActions()
    {
        if (_closing) return;
        var configurable = !_starting && !Running;
        var placement = _session.Status.Placement;
        _start.Enabled = CanStart(out _, out _, out var reason);
        _readiness.Text = reason;
        _stop.Enabled = Running;
        _page.Enabled = _browse.Enabled = _placement.Enabled = configurable;
        _layout.Enabled = configurable && ProjectionPolicy.RequiredLayout(placement) is null;
        _consent.Enabled = _hotkey.Enabled = _register.Enabled = _refresh.Enabled = configurable;
        _display.Enabled = _region.Enabled = _auto.Enabled = configurable && _session.Status.Layout == DisplayLayout.SelectedDisplay;
        _foregroundRow.Visible = placement == Placement.Mixed;
        _foregroundDisplays.Enabled = configurable && placement == Placement.Mixed;
        _consent.Visible = placement != Placement.Preview;
        _safetyLabel.Text = _hotkeyFailure is { } failure ? $"{failure.Code}: {failure.Message}"
            : HotkeyEdited ? $"Not applied. Registered stop hotkey: {_observer.HotkeyLabel}."
            : SafetyReady ? $"Registered: {_observer.HotkeyLabel}. Stops the page even if it is busy."
            : "The stop hotkey registers when controls open.";
    }

    private WebViewSurface CreateSurface(ProjectionPlan plan)
    {
        var content = _content ?? throw new InvalidOperationException("No page was selected.");
        WebViewSurface surface = plan.Placement == Placement.Mixed
            ? CreatePerDisplaySurface(plan, content) : new ProjectionSurface(plan, content, Profile);
        surface.ContentNotice += ShowNotice;
        return surface;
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
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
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
