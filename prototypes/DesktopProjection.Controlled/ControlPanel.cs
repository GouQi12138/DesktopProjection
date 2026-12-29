using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopProjection.Controlled;

internal sealed class ControlPanel : Form
{
    private readonly ComboBox _backend = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
    private readonly ComboBox _interaction = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
    private readonly ComboBox _windowPolicy = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly ComboBox _layout = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
    private readonly ComboBox _iconLayer = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly CheckedListBox _foregroundDisplays = new() { CheckOnClick = true, Width = 420, Height = 76, IntegralHeight = false };
    private readonly ComboBox _display = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
    private readonly TextBox _region = new() { Width = 420 };
    private readonly TextBox _hotkey = new() { Width = 240 };
    private readonly CheckBox _consent = new() { AutoSize = true, Text = "I acknowledge this is an unqualified interaction experiment." };
    private readonly Label _environmentLabel = new() { AutoSize = true, MaximumSize = new Size(720, 0) };
    private readonly Label _safetyLabel = new() { AutoSize = true, MaximumSize = new Size(720, 0) };
    private readonly Label _noticeLabel = new() { AutoSize = true, MaximumSize = new Size(720, 0) };
    private readonly TextBox _status = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private readonly Button _start = new() { Text = "Start selected surface", AutoSize = true };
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
    private Failure? _hotkeyFailure;
    private SessionSnapshot _environment;

    public ControlPanel(HostOptions options, ContentSource content)
    {
        Text = "DesktopProjection Controlled - E01";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(780, 880);
        MinimumSize = new Size(650, 780);
        StartPosition = FormStartPosition.CenterScreen;
        _backend.Items.AddRange(Enum.GetValues<Backend>().Cast<object>().ToArray());
        _backend.SelectedItem = options.Backend;
        _interaction.Items.AddRange(Enum.GetValues<Interaction>().Cast<object>().ToArray());
        _interaction.SelectedItem = options.Interaction;
        _windowPolicy.Items.AddRange(Enum.GetValues<WindowPolicy>().Cast<object>().ToArray());
        _windowPolicy.SelectedItem = options.WindowPolicy;
        _layout.Items.AddRange(Enum.GetValues<DisplayLayout>().Cast<object>().ToArray());
        _layout.SelectedItem = options.Layout;
        _iconLayer.Items.AddRange(Enum.GetValues<IconLayer>().Cast<object>().ToArray());
        _iconLayer.SelectedItem = options.IconLayer;
        _region.Text = options.Region is { } region
            ? FormattableString.Invariant($"{region.X},{region.Y},{region.Width},{region.Height}") : "auto";
        _hotkey.Text = options.Hotkey.Label;
        _preferredDisplay = options.DisplayId;
        _foregroundSelection = new(options.ForegroundDisplays ?? [], StringComparer.Ordinal);
        _environment = SessionProbe.Read();

        _observer = new SessionObserver();
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopProjection", "Controlled", "WebView2");
        _session = new ProjectionSession(plan => plan.IconLayer == IconLayer.PerDisplay
            ? CreatePerDisplaySurface(plan, content, profile)
            : new ProjectionSurface(plan, content, profile));
        _session.Changed += RenderStatus;
        _session.SelectModes(options.Backend, options.Interaction, options.WindowPolicy, options.Layout, options.IconLayer);
        _backend.SelectedIndexChanged += (_, _) => SelectModes();
        _interaction.SelectedIndexChanged += (_, _) => SelectModes();
        _windowPolicy.SelectedIndexChanged += (_, _) => SelectModes();
        _layout.SelectedIndexChanged += (_, _) => SelectModes();
        _iconLayer.SelectedIndexChanged += (_, _) => SelectModes();
        _observer.PauseRequested += () => _session.Suspend("EmergencyHotkey");
        _observer.EnvironmentChanged += reason => RefreshEnvironment(reason);
        _display.SelectedIndexChanged += (_, _) =>
        {
            if (!_refreshingDisplays && _display.SelectedItem is DisplayChoice choice)
                _preferredDisplay = choice.Area.Id;
        };
        _foregroundDisplays.ItemCheck += (_, args) =>
        {
            if (_refreshingDisplays || _foregroundDisplays.Items[args.Index] is not DisplayChoice choice) return;
            if (args.NewValue == CheckState.Checked) _foregroundSelection.Add(choice.Area.Id);
            else _foregroundSelection.Remove(choice.Area.Id);
            _consent.Checked = false;
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 14,
        };
        for (var i = 0; i < 13; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(720, 0),
            Text = "Default modes use independent owned windows. WorkerWExperimental attaches our window to existing Progman " +
                "and shares input queues with Explorer. BehindIcons prepares a wallpaper layer that Explorer may retain after exit. " +
                "No raw input forwarding or forced focus. " +
                "Initial Start is explicit. Lock retains the page; unlock resumes only after validation. Manual pause never auto-resumes. " +
                "Native input/IME/RDP qualification is pending. " +
                "DesktopAnchoredExperimental stays in the desktop band and stops on invalid ordering. " +
                "PerDisplay shows one scene: checked displays above icons with native input, the others behind usable icons. " +
                "It attaches two owned windows to Explorer; browser pop-ups and tooltips are not visible.",
        });
        layout.Controls.Add(_environmentLabel);
        layout.Controls.Add(Row("Backend", _backend, "Interaction", _interaction));
        layout.Controls.Add(Row("Window policy (separate from input)", _windowPolicy));
        layout.Controls.Add(Row("Layout", _layout, "Icon layer", _iconLayer));
        layout.Controls.Add(Row("Current display", _display));
        layout.Controls.Add(Row("Region: auto or x,y,width,height (working-area pixels)", _region));
        layout.Controls.Add(Row("PerDisplay: checked = above icons (interactive); unchecked = behind icons", _foregroundDisplays));
        var register = new Button { Text = "Register pause hotkey", AutoSize = true };
        register.Click += (_, _) => RegisterHotkey();
        layout.Controls.Add(Row("Native pause", _hotkey, register));
        layout.Controls.Add(_safetyLabel);
        layout.Controls.Add(_noticeLabel);
        layout.Controls.Add(_consent);
        var pause = new Button { Text = "Pause / hide", AutoSize = true };
        pause.Click += (_, _) => _session.Suspend("UserPause");
        var exit = new Button { Text = "Exit host", AutoSize = true };
        exit.Click += (_, _) => Close();
        _start.Click += async (_, _) => await StartSurfaceAsync();
        layout.Controls.Add(Row(_start, pause, exit));
        layout.Controls.Add(_status);
        Controls.Add(layout);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open controls", null, (_, _) =>
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        });
        menu.Items.Add("Pause / hide surface", null, (_, _) => _session.Suspend("TrayPause"));
        menu.Items.Add("Exit", null, (_, _) => Close());
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application, Text = "DesktopProjection Controlled",
            ContextMenuStrip = menu, Visible = false,
        };
        _tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        RefreshEnvironment();
    }

    protected override void OnShown(EventArgs args)
    {
        base.OnShown(args);
        _tray.Visible = true;
        RegisterHotkey();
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
                        Caption = "DesktopProjection.Controlled.DisplayDpiProbe",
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

    private static FlowLayoutPanel Row(params object[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 6, 0, 6) };
        foreach (var item in items)
        {
            if (item is Control control) row.Controls.Add(control);
            else if (item is string text) row.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
            else throw new ArgumentException("Rows accept only controls and labels.");
        }
        return row;
    }

    private void RefreshDisplays(IReadOnlyList<DisplayArea> displays)
    {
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
        _environmentLabel.Text = $"Session {_environment.SessionId}: {_environment.Kind}; " +
            $"connected={_environment.Connected}; unlocked={_environment.Unlocked}. " +
            $"Content source is configured by --source; default is offline InputLab.";
        var safetyReady = _observer.Ready && _hotkeyFailure is null;
        if (change is null)
            _session.UpdateEnvironment(_environment, safetyReady);
        else
            _session.ChangeEnvironment(change, _environment, displays, safetyReady);
        if (_environment.Failure is { } failure) _session.Fail(failure);
    }

    private void RegisterHotkey()
    {
        _session.Suspend("SafetyConfigurationChanged");
        try
        {
            var hotkey = Hotkey.Parse(_hotkey.Text);
            var failure = _observer.RegisterPause(hotkey);
            _hotkeyFailure = failure;
            _safetyLabel.Text = failure is null
                ? $"Native pause: {_observer.HotkeyLabel}. It never resumes the surface automatically."
                : $"{failure.Code}: {failure.Message} ({failure.NativeCode})";
            if (failure is not null) _session.Fail(failure);
            _session.UpdateEnvironment(_environment, _observer.Ready && _hotkeyFailure is null);
        }
        catch (ConfigurationException exception)
        {
            _hotkeyFailure = exception.Failure;
            _safetyLabel.Text = exception.Failure.Message;
            _session.Fail(exception.Failure);
            _session.UpdateEnvironment(_environment, false);
        }
    }

    private void SelectModes()
    {
        if (_closing || _starting) return;
        if (_backend.SelectedItem is Backend backend && _interaction.SelectedItem is Interaction interaction &&
            _windowPolicy.SelectedItem is WindowPolicy windowPolicy && _layout.SelectedItem is DisplayLayout layout &&
            _iconLayer.SelectedItem is IconLayer iconLayer)
        {
            if (_session.Status.RequestedBackend != backend || _session.Status.IconLayer != iconLayer) _consent.Checked = false;
            _session.SelectModes(backend, interaction, windowPolicy, layout, iconLayer);
        }
    }

    private async Task StartSurfaceAsync()
    {
        if (_starting || _closing) return;
        _starting = true;
        _start.Enabled = false;
        try
        {
            if (_backend.SelectedItem is not Backend backend || _interaction.SelectedItem is not Interaction interaction ||
                _windowPolicy.SelectedItem is not WindowPolicy windowPolicy || _layout.SelectedItem is not DisplayLayout layout ||
                _iconLayer.SelectedItem is not IconLayer iconLayer)
                throw new ConfigurationException(new("SelectionRequired", "Select a backend, interaction mode, window policy, layout and icon layer."));
            var span = layout == DisplayLayout.SpanDisplays;
            string? displayId = null;
            if (!span)
            {
                if (_display.SelectedItem is not DisplayChoice display)
                    throw new ConfigurationException(new("SelectionRequired", "Select a current display."));
                displayId = display.Area.Id;
            }
            var region = span || _region.Text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? null : HostOptions.ParseRegion(_region.Text);
            var foreground = iconLayer == IconLayer.PerDisplay
                ? _foregroundDisplays.CheckedItems.Cast<DisplayChoice>().Select(choice => choice.Area.Id).ToArray() : null;
            _noticeLabel.Text = "";
            _environment = SessionProbe.Read();
            await _session.StartAsync(new(backend, interaction, displayId, region, _consent.Checked, windowPolicy, layout, iconLayer, foreground),
                _environment, ReadDisplays(), _observer.Ready && _hotkeyFailure is null);
        }
        catch (ConfigurationException exception)
        {
            _session.Fail(exception.Failure);
        }
        finally
        {
            _starting = false;
            if (!_closing) _start.Enabled = !_session.Status.ResumeOnUnlock;
        }
    }

    private void RenderStatus(ProjectionStatus status)
    {
        Console.WriteLine(HostJson.Serialize(status));
        if (_closing) return;
        _status.Text = JsonSerializer.Serialize(status, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true });
        var configurable = !status.ResumeOnUnlock && status.State is not (ProjectionState.Active or ProjectionState.Attaching);
        _start.Enabled = !_starting && !status.ResumeOnUnlock;
        _backend.Enabled = configurable;
        _interaction.Enabled = configurable;
        _windowPolicy.Enabled = configurable;
        _layout.Enabled = configurable;
        _iconLayer.Enabled = configurable;
        _display.Enabled = configurable && status.Layout == DisplayLayout.SelectedDisplay;
        _region.Enabled = configurable && status.Layout == DisplayLayout.SelectedDisplay;
        _foregroundDisplays.Enabled = configurable && status.IconLayer == IconLayer.PerDisplay;
        _consent.Enabled = configurable;
        _consent.Text = status.RequestedBackend == Backend.WorkerWExperimental
            ? status.IconLayer switch
            {
                IconLayer.BehindIcons => "I approve Explorer wallpaper-layer preparation/attachment and its shared input-queue risk.",
                IconLayer.PerDisplay => "I approve attaching foreground and background windows to Explorer, wallpaper-layer preparation and the shared input-queue risk.",
                _ => "I approve this unqualified Explorer parent attachment and its shared input-queue risk.",
            }
            : "I acknowledge this is an unqualified interaction experiment.";
    }

    private IProjectionSurface CreatePerDisplaySurface(ProjectionPlan plan, ContentSource content, string profile)
    {
        try
        {
            _compositionQueue ??= CompositionInterop.CreateQueue();
            _perDisplaySurfaces.RemoveAll(surface => surface.IsDisposed && surface.Disposal.IsCompleted);
            var surface = new PerDisplaySurface(plan, content, profile);
            _perDisplaySurfaces.Add(surface);
            surface.ContentNotice += ShowNotice;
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
        if (!_closing) _noticeLabel.Text = $"Content notice: {notice.Code}. {notice.Message}";
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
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
        _session.Dispose();
        _observer.Dispose();
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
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
