using System.Globalization;

namespace DesktopProjection.Controlled;

internal sealed record Hotkey(uint Modifiers, uint Key, string Label)
{
    public static Hotkey Parse(string text)
    {
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || parts[^1].Length != 1 ||
            char.ToUpperInvariant(parts[^1][0]) is < 'A' or > 'Z')
            throw new ConfigurationException(new("InvalidHotkey", "Use Ctrl+Alt+[Shift+]A through Z; Windows and debugger keys are not accepted."));
        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            uint bit = part.ToUpperInvariant() switch
            {
                "CTRL" => 2,
                "ALT" => 1,
                "SHIFT" => 4,
                _ => 0,
            };
            if (bit == 0 || (modifiers & bit) != 0)
                throw new ConfigurationException(new("InvalidHotkey", "Hotkey modifiers must be unique Ctrl, Alt, and optional Shift."));
            modifiers |= bit;
        }
        if ((modifiers & 3) != 3)
            throw new ConfigurationException(new("InvalidHotkey", "The stop hotkey must include Ctrl and Alt."));
        var key = char.ToUpperInvariant(parts[^1][0]);
        return new(modifiers | 0x4000, key, $"Ctrl+Alt+{((modifiers & 4) != 0 ? "Shift+" : "")}{key}");
    }
}

internal sealed record HostOptions(
    Backend Backend, Interaction Interaction, string? DisplayId, Region? Region,
    string? Source, Hotkey Hotkey, bool Describe, bool Help, WindowPolicy WindowPolicy = WindowPolicy.Ordinary,
    DisplayLayout Layout = DisplayLayout.SelectedDisplay, IconLayer IconLayer = IconLayer.AboveIcons,
    IReadOnlyList<string>? ForegroundDisplays = null)
{
    public static HostOptions Parse(string[] args)
    {
        var backend = Backend.PreviewWindow;
        var interaction = Interaction.Focused;
        var windowPolicy = WindowPolicy.Ordinary;
        var layout = DisplayLayout.SelectedDisplay;
        var iconLayer = IconLayer.AboveIcons;
        string? display = null, source = null;
        string[]? foreground = null;
        Region? region = null;
        var hotkey = Hotkey.Parse("Ctrl+Alt+Shift+P");
        bool describe = false, help = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option))
                throw new ConfigurationException(new("DuplicateOption", "Each command-line option may be supplied only once."));
            if (option == "--help") { help = true; continue; }
            if (option == "--describe") { describe = true; continue; }
            if (option is not ("--backend" or "--interaction" or "--window-policy" or "--layout" or "--icon-layer" or "--foreground-monitors" or "--monitor" or "--region" or "--source" or "--hotkey"))
                throw new ConfigurationException(new("UnknownOption", "Unknown command-line option. Use --help for supported options."));
            if (++i >= args.Length)
                throw new ConfigurationException(new("MissingOptionValue", "A command-line option is missing its value."));
            var value = args[i];
            switch (option)
            {
                case "--backend":
                    backend = ParseEnum<Backend>(value, "InvalidBackend");
                    break;
                case "--interaction":
                    interaction = ParseEnum<Interaction>(value, "InvalidInteraction");
                    break;
                case "--window-policy":
                    windowPolicy = ParseEnum<WindowPolicy>(value, "InvalidWindowPolicy");
                    break;
                case "--layout":
                    layout = ParseEnum<DisplayLayout>(value, "InvalidLayout");
                    break;
                case "--icon-layer":
                    iconLayer = ParseEnum<IconLayer>(value, "InvalidIconLayer");
                    break;
                case "--foreground-monitors":
                    foreground = value.Split(',', StringSplitOptions.TrimEntries);
                    if (foreground.Any(string.IsNullOrEmpty) || foreground.Distinct(StringComparer.Ordinal).Count() != foreground.Length)
                        throw new ConfigurationException(new("InvalidForegroundMonitors", "Supply distinct current display device names separated by commas."));
                    break;
                case "--monitor":
                    if (string.IsNullOrWhiteSpace(value))
                        throw new ConfigurationException(new("InvalidMonitor", "Supply a current display device name."));
                    display = value;
                    break;
                case "--region": region = ParseRegion(value); break;
                case "--source": source = value; break;
                case "--hotkey": hotkey = Hotkey.Parse(value); break;
            }
        }
        if (layout == DisplayLayout.SpanDisplays && (display is not null || region is not null))
            throw new ConfigurationException(new("SpanSelectionConflict", "SpanDisplays uses all current displays; omit --monitor and --region."));
        if (foreground is not null && iconLayer != IconLayer.PerDisplay)
            throw new ConfigurationException(new("ForegroundDisplaysWithoutPerDisplay", "--foreground-monitors applies only to --icon-layer PerDisplay."));
        return new(backend, interaction, display, region, source, hotkey, describe, help, windowPolicy, layout, iconLayer, foreground);
    }

    private static T ParseEnum<T>(string text, string code) where T : struct, Enum
    {
        var name = Enum.GetNames<T>().FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (name is null)
            throw new ConfigurationException(new(code, "Select a named value listed in --help; numeric enum values are not accepted."));
        return Enum.Parse<T>(name);
    }

    public static Region ParseRegion(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4)
            throw new ConfigurationException(new("InvalidRegion", "Use x,y,width,height relative to the display working area."));
        var values = new int[4];
        for (var i = 0; i < values.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                throw new ConfigurationException(new("InvalidRegion", "Region coordinates must be 32-bit integers."));
        if (values[0] < 0 || values[1] < 0 || values[2] < 320 || values[3] < 240)
            throw new ConfigurationException(new("InvalidRegion", "Use nonnegative offsets and a size of at least 320 by 240."));
        return new(values[0], values[1], values[2], values[3]);
    }
}

internal sealed record ContentSource(Uri Uri, string Kind)
{
    public string DisplayName => Uri.IsFile ? Path.GetFileName(Uri.LocalPath) :
        Uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    public static ContentSource Create(string? value)
    {
        var uri = value is null
            ? new Uri(Path.Combine(AppContext.BaseDirectory, "Content", "InputLab", "index.html"))
            : System.Uri.TryCreate(value, UriKind.Absolute, out var parsed) ? parsed
            : throw new ConfigurationException(new("InvalidSource", "Supply an absolute local file URI or an HTTPS URL."));
        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.IsUnc || uri.Scheme is not ("file" or "https"))
            throw new ConfigurationException(new("InvalidSource", "Only local file URIs and HTTPS URLs without embedded credentials are allowed."));
        if (uri.IsFile && (!Path.IsPathFullyQualified(uri.LocalPath) || !File.Exists(uri.LocalPath)))
            throw new ConfigurationException(new("ContentFileMissing", "The selected content file is missing. Build to copy the default InputLab assets."));
        return new(uri, uri.IsFile ? "LocalFile" : "Https");
    }

    public bool AllowsNavigation(string target)
    {
        if (target == "about:blank") return true;
        if (!System.Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.IsUnc)
            return false;
        if (!Uri.IsFile)
            return uri.Scheme == "https" && uri.IdnHost.Equals(Uri.IdnHost, StringComparison.OrdinalIgnoreCase) && uri.Port == Uri.Port;
        if (!uri.IsFile) return false;
        try
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(Uri.LocalPath));
            if (root is null) return false;
            if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
            return Path.GetFullPath(uri.LocalPath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (PathTooLongException) { return false; }
    }
}
