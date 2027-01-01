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
        CheckAddress();
        CheckReadiness();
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
        controls.Placement.SelectedItem = Placement.AboveIcons;
        controls.Verify(Placement.AboveIcons, DisplayLayout.SelectedDisplay);
        controls.Consent.Checked = true;
        controls.Layout.SelectedItem = DisplayLayout.SpanDisplays;
        controls.Verify(Placement.AboveIcons, DisplayLayout.SpanDisplays);
        var aboveIcons = controls.Consent.Text;
        controls.Consent.Checked = true;
        controls.Placement.SelectedItem = Placement.BehindIcons;
        controls.Verify(Placement.BehindIcons, DisplayLayout.SpanDisplays);
        Check.True(controls.Consent.Text != aboveIcons && controls.Consent.Text.Contains("wallpaper", StringComparison.Ordinal),
            "The approval does not mention the wallpaper layer");
        controls.Layout.SelectedItem = DisplayLayout.SelectedDisplay;
        controls.Placement.SelectedItem = Placement.Mixed;
        controls.Verify(Placement.Mixed, DisplayLayout.SpanDisplays);
        controls.Placement.SelectedItem = Placement.Preview;
        controls.Verify(Placement.Preview, DisplayLayout.SelectedDisplay);
    }

    private static void CheckAddress()
    {
        var output = Console.Out;
        using var written = new StringWriter();
        Console.SetOut(written);
        try
        {
            using var controls = new Controls(HostOptions.Parse(["--source", PrivateAddress]));
            Check.Equal(PrivateAddress, controls.Page.Text, "Address given on the command line");
            Check.True(controls.All.Where(control => control != controls.Page).All(control => !control.Text.Contains("PRIVATE_")) &&
                written.ToString() is { Length: > 0 } text && !text.Contains("PRIVATE_"), "The page address appears outside its own box");
        }
        finally { Console.SetOut(output); }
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

        controls.Placement.SelectedItem = Placement.BehindIcons;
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
        controls.Foreground.SetItemChecked(0, true);
        Check.True(!controls.Shows("not connected"), "Choosing the displays again did not help");
    }

    private sealed class Controls : IDisposable
    {
        public ControlPanel Panel { get; }
        public Control[] All { get; }
        public ComboBox Placement { get; }
        public ComboBox Layout { get; }
        public TextBox Page { get; }
        public TextBox Region { get; }
        public CheckBox Consent { get; }
        public Button Start { get; }
        public CheckedListBox Foreground { get; }
        private readonly TextBox _diagnostics;
        private readonly ComboBox _display;

        public Controls(HostOptions options)
        {
            Panel = new ControlPanel(options);
            Panel.Show();
            All = Descendants(Panel).ToArray();
            Placement = Named<ComboBox>("Show in");
            Layout = Named<ComboBox>("Displays");
            _display = Named<ComboBox>("Display");
            Page = Named<TextBox>("Address or file");
            Region = Named<TextBox>("Region (px)");
            Consent = All.OfType<CheckBox>().Single();
            Start = All.OfType<Button>().Single(button => button.Text == "Start");
            Foreground = All.OfType<CheckedListBox>().Single();
            _diagnostics = All.OfType<TextBox>().Single(control => control.Multiline && control.ReadOnly);
        }

        private T Named<T>(string name) where T : Control => All.OfType<T>().Single(control => control.AccessibleName == name);
        public bool Shows(string text) => All.OfType<Label>().Any(label => label.Text.Contains(text, StringComparison.Ordinal));

        public void Verify(Placement placement, DisplayLayout layout)
        {
            Check.Equal<object?>(placement, Placement.SelectedItem, "Selected placement");
            Check.Equal<object?>(layout, Layout.SelectedItem, "Selected layout");
            using var json = JsonDocument.Parse(_diagnostics.Text);
            Check.Equal(placement.ToString(), json.RootElement.GetProperty("placement").GetString(), "Reported placement");
            Check.Equal(layout.ToString(), json.RootElement.GetProperty("layout").GetString(), "Reported layout");
            Check.Equal("Stopped", json.RootElement.GetProperty("state").GetString(), "Selecting a placement started the page");
            Check.Equal(ProjectionPolicy.RequiredLayout(placement) is null, Layout.Enabled, "Layout choice");
            Check.Equal(layout == DisplayLayout.SelectedDisplay, _display.Enabled, "Display choice");
            Check.Equal(placement == DesktopProjection.Placement.Mixed, Foreground.Enabled, "Displays above the icons");
            Check.Equal(Screen.AllScreens.Length, Foreground.Items.Count, "Listed displays");
            Check.True(!Consent.Checked, "Selecting a placement kept an earlier approval");
            Check.Equal(placement != DesktopProjection.Placement.Preview, Consent.Visible, "Approval is asked only for desktop placement");
        }

        public void Dispose() => Panel.Dispose();

        private static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(child => Descendants(child).Prepend(child));
    }
}
