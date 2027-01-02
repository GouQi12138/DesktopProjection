using System.Text.Json;

namespace DesktopProjection.Checks;

// Checks the choices and explanations in the control panel without starting a page.
internal static class PanelChecks
{
    private const string PrivateAddress = "https://example.invalid/PRIVATE_PATH?token=PRIVATE_VALUE";

    public static int Run()
    {
        var output = Console.Out;
        Console.SetOut(TextWriter.Null);
        foreach (var placement in Enum.GetValues<Placement>())
        foreach (var layout in Enum.GetValues<DisplayLayout>())
        {
            string[] args = ["--placement", placement.ToString(), "--layout", layout.ToString()];
            if (ProjectionPolicy.RequiredLayout(placement) is { } required && required != layout)
                Check.ConfigurationFailure(() => HostOptions.Parse(args), "LayoutUnavailable");
            else
                CheckSelection(HostOptions.Parse(args));
        }
        CheckSwitching();
        CheckPresets();
        CheckAddress();
        CheckReadiness();
        CheckRestore();
        CheckMissingDisplay();
        output.WriteLine("PASS: panel");
        return 0;
    }

    private static void CheckSelection(HostOptions options)
    {
        using var controls = new Controls(options);
        controls.Verify(options.Placement, options.Layout);
    }

    private static void CheckSwitching()
    {
        using var controls = new Controls(HostOptions.Parse([]));
        controls.Destination.SelectedIndex = 1;
        controls.Verify(Placement.AboveIcons, DisplayLayout.SelectedDisplay);
        var aboveIcons = controls.Consent.Text;
        var primary = controls.Mode(Screen.PrimaryScreen!);
        controls.Consent.Checked = true;
        primary.SelectedItem = DisplayMode.Background;
        controls.Verify(Placement.BehindIcons, DisplayLayout.SelectedDisplay);
        Check.True(controls.Consent.Text != aboveIcons && controls.Consent.Text.Contains("wallpaper", StringComparison.Ordinal),
            "The approval does not mention the wallpaper layer");
        if (Screen.AllScreens.FirstOrDefault(screen => !screen.Primary) is { } other)
        {
            controls.Consent.Checked = true;
            controls.Mode(other).SelectedItem = DisplayMode.Interactive;
            controls.Verify(Placement.Mixed, DisplayLayout.SpanDisplays);
            primary.SelectedItem = DisplayMode.Interactive;
            controls.Verify(Placement.AboveIcons, DisplayLayout.SpanDisplays);
            controls.Mode(other).SelectedItem = DisplayMode.Off;
            controls.Verify(Placement.AboveIcons, DisplayLayout.SelectedDisplay);
        }
        controls.Destination.SelectedIndex = 0;
        controls.Verify(Placement.Preview, DisplayLayout.SelectedDisplay);
    }

    private static void CheckPresets()
    {
        using var controls = new Controls(HostOptions.Parse([]));
        controls.Preset.SelectedItem = ContentPreset.GoogleEarth;
        controls.Verify(Placement.AboveIcons, DisplayLayout.SelectedDisplay);
        Check.True(!controls.Page.Visible && !controls.Folder.Visible && !controls.Region.Visible, "Earth exposed a manual source or size");
        controls.Consent.Checked = true;
        controls.Preset.SelectedItem = ContentPreset.TaskManager;
        Check.True(!controls.Consent.Checked && !controls.Page.Visible && !controls.Folder.Visible && !controls.Region.Visible &&
            controls.Shows("Windows Task Manager"), "Task Manager retained consent or requested a source");
        controls.Consent.Checked = true;
        if (!Environment.IsPrivilegedProcess)
            Check.True(!controls.Start.Enabled && controls.Shows("run DesktopProjection as administrator"), "Missing administrator guidance");
        controls.Preset.SelectedItem = ContentPreset.FileExplorer;
        Check.True(controls.Folder.Visible && !controls.Region.Visible && !controls.Consent.Checked &&
            !controls.Start.Enabled && controls.Shows("existing folder"), "Folder selection kept approval or allowed an empty path");
        controls.Folder.Text = AppContext.BaseDirectory;
        controls.Mode(Screen.PrimaryScreen!).SelectedItem = DisplayMode.Off;
        Check.True(!controls.Start.Enabled && controls.Shows("at least one display"), "An empty display selection was not explained");
    }

    private static void CheckAddress()
    {
        var output = Console.Out;
        using var written = new StringWriter();
        Console.SetOut(written);
        var settings = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.dat");
        try
        {
            var options = HostOptions.Parse(["--source", PrivateAddress, "--region", "20,30,500,400"]);
            var saved = LastProjection.Capture(options.Request(false), ContentSource.Create(PrivateAddress),
                options.Hotkey.Label, ControlPanel.ReadDisplays());
            Check.True(saved.Save(settings) is null && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(settings)).Contains("PRIVATE_"),
                "The address was not saved privately");
            using var controls = new Controls(HostOptions.Parse([]), settings, restoreLast: true);
            Check.Equal(PrivateAddress, controls.Page.Text, "Address restored from the protected settings");
            Check.Equal("20,30,500,400", controls.Region.Text, "Saved custom region");
            Check.True(controls.All.Where(control => control != controls.Page).All(control => !control.Text.Contains("PRIVATE_")) &&
                !controls.TrayAction("Start last projection").Text!.Contains("PRIVATE_") &&
                written.ToString() is { Length: > 0 } text && !text.Contains("PRIVATE_"), "The page address appears outside its own box");
            File.WriteAllBytes(settings, [1, 2, 3]);
            using var damaged = new Controls(HostOptions.Parse([]), settings, restoreLast: true);
            Check.True(damaged.Page.Text.Length == 0 && damaged.Shows("LastProjectionUnavailable") &&
                !damaged.TrayAction("Start last projection").Enabled, "Corrupt settings did not open the default controls");
        }
        finally { Console.SetOut(output); File.Delete(settings); }
    }

    private static void CheckReadiness()
    {
        using var controls = new Controls(HostOptions.Parse([]));
        Check.True(!controls.Start.Enabled && controls.Shows("choose a file"), "An empty address allowed Start or was not explained");
        controls.Page.Text = "example.invalid";
        Check.True(!controls.Start.Enabled && controls.Shows("https://"), "An incomplete address allowed Start or was not explained");
        controls.Page.Text = "https://example.invalid/";
        Check.True(!controls.Start.Enabled && controls.Shows("stop hotkey"), "Start was allowed without the stop hotkey");
        controls.Region.Text = "0,0,100,100";
        Check.True(!controls.Start.Enabled && controls.Shows("320 by 240"), "An invalid region allowed Start or was not explained");

        controls.Destination.SelectedIndex = 1;
        controls.Mode(Screen.PrimaryScreen!).SelectedItem = DisplayMode.Background;
        controls.Panel.Size = controls.Panel.MinimumSize;
        controls.Panel.PerformLayout();
        foreach (var action in controls.Start.Parent!.Controls.Cast<Control>().Append(controls.Consent))
        {
            var bounds = controls.Panel.RectangleToClient(action.RectangleToScreen(action.ClientRectangle));
            Check.True(!bounds.IsEmpty && controls.Panel.ClientRectangle.Contains(bounds), "An action is clipped at minimum size: " + action.Text);
        }
        var actions = controls.Panel.RectangleToClient(controls.Start.RectangleToScreen(controls.Start.ClientRectangle));
        Check.True(controls.Panel.ClientSize.Height - actions.Bottom < controls.Start.Height, "Empty space below the actions");
    }

    private static void CheckMissingDisplay()
    {
        using var controls = new Controls(HostOptions.Parse(
            ["--placement", "Mixed", "--foreground-monitors", "missing", "--source", "https://example.invalid/"]));
        Check.True(!controls.Start.Enabled && controls.Shows("not connected"), "A display that is not connected was ignored");
        controls.Mode(Screen.PrimaryScreen!).SelectedItem = DisplayMode.Interactive;
        Check.True(!controls.Shows("not connected"), "Choosing the displays again did not help");

        using var unplugged = new Controls(HostOptions.Parse(
            ["--preset", "GoogleEarth", "--monitor", Screen.PrimaryScreen!.DeviceName + ",missing"]));
        Check.True(unplugged.Shows("not connected"), "A missing target was silently replaced");
        unplugged.Consent.Checked = true;
        unplugged.All.OfType<Button>().Single(button => button.Text == "Refresh").PerformClick();
        Check.True(!unplugged.Shows("not connected") && !unplugged.Consent.Checked &&
            unplugged.Mode(Screen.PrimaryScreen!).SelectedItem is DisplayMode.Interactive,
            "Refresh did not keep the displayed choice and request new approval");
    }

    private static void CheckRestore()
    {
        using var controls = new Controls(HostOptions.Parse(["--preset", "GoogleEarth", "--hotkey", "Ctrl+Alt+Shift+K"]));
        Application.DoEvents();
        Point Position(Control control) => controls.Panel.PointToClient(control.PointToScreen(Point.Empty));
        var start = Position(controls.Start);
        var preset = Position(controls.Preset);
        var size = controls.Panel.Size;
        controls.Panel.WindowState = FormWindowState.Minimized;
        Check.True(!controls.Panel.Visible && !NativeMethods.IsWindowVisible(controls.Panel.Handle) && controls.Panel.Tray.Visible,
            "Minimize left the controls on the taskbar");
        Check.True(!controls.TrayAction("Start last projection").Enabled && !controls.TrayAction("Stop").Enabled,
            "An unused panel offered to start or stop a projection");
        controls.TrayAction("Open controls").PerformClick();
        Check.True(controls.Panel.Visible && controls.Panel.WindowState == FormWindowState.Normal, "Tray did not restore the controls");
        Check.Equal(start, Position(controls.Start), "Restoring the panel moved the actions");
        Check.Equal(preset, Position(controls.Preset), "Restoring the panel moved the preset picker");
        controls.Panel.Size = controls.Panel.MinimumSize;
        controls.Panel.Size = size;
        Check.Equal(start, Position(controls.Start), "Widening the panel did not restore the action row");
        Check.Equal(preset, Position(controls.Preset), "Widening the panel did not restore the settings");
    }

    internal sealed class Controls : IDisposable
    {
        public ControlPanel Panel { get; }
        public Control[] All { get; }
        public ComboBox Destination { get; }
        public ComboBox Preset { get; }
        public TextBox Page { get; }
        public TextBox Folder { get; }
        public TextBox Region { get; }
        public CheckBox Consent { get; }
        public Button Start { get; }
        public Button Stop { get; }
        private readonly TextBox _diagnostics;
        private readonly ComboBox _display;

        public Controls(HostOptions options, string? settingsPath = null, bool restoreLast = false)
        {
            Panel = new ControlPanel(options, settingsPath, restoreLast);
            Panel.Show();
            All = Descendants(Panel).ToArray();
            Destination = Named<ComboBox>("Show in");
            Preset = Named<ComboBox>("Preset");
            _display = Named<ComboBox>("Display");
            Page = Named<TextBox>("Address or file");
            Folder = Named<TextBox>("Folder");
            Region = Named<TextBox>("Region (px)");
            Consent = All.OfType<CheckBox>().Single();
            Start = All.OfType<Button>().Single(button => button.Text == "Start");
            Stop = All.OfType<Button>().Single(button => button.Text == "Stop");
            _diagnostics = All.OfType<TextBox>().Single(control => control.Multiline && control.ReadOnly);
        }

        private T Named<T>(string name) where T : Control => All.OfType<T>().Single(control => control.AccessibleName == name);
        public ComboBox Mode(Screen screen) => Named<ComboBox>(screen.DeviceName);
        public ToolStripItem TrayAction(string text) => Panel.Tray.ContextMenuStrip!.Items.Cast<ToolStripItem>()
            .Single(item => item.Text?.StartsWith(text, StringComparison.Ordinal) == true);
        public bool Shows(string text) => All.OfType<Label>().Any(label => label.Text.Contains(text, StringComparison.Ordinal));

        public void Verify(Placement placement, DisplayLayout layout)
        {
            var desktop = placement != Placement.Preview;
            Check.Equal(desktop, Destination.SelectedIndex == 1, "Selected destination");
            using var json = JsonDocument.Parse(_diagnostics.Text);
            Check.Equal(placement.ToString(), json.RootElement.GetProperty("placement").GetString(), "Reported placement");
            Check.Equal(layout.ToString(), json.RootElement.GetProperty("layout").GetString(), "Reported layout");
            Check.Equal("Stopped", json.RootElement.GetProperty("state").GetString(), "Selecting a placement started the page");
            Check.Equal(!desktop, _display.Visible, "Preview display choice");
            foreach (var screen in Screen.AllScreens)
            {
                var mode = Mode(screen);
                Check.Equal(desktop, mode.Visible, "Desktop display choice");
                var label = mode.Parent!.Controls.OfType<Label>().Single();
                Check.True(label.Text.Length > 0 && label.Text.StartsWith(screen.DeviceName.Split('\\')[^1], StringComparison.Ordinal),
                    "The display choice has no visible device identifier");
            }
            Check.True(!Consent.Checked, "Selecting a placement kept an earlier approval");
            Check.Equal(placement != DesktopProjection.Placement.Preview, Consent.Visible, "Approval is asked only for desktop placement");
        }

        public void Dispose() => Panel.Dispose();

        private static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(child => Descendants(child).Prepend(child));
    }
}
