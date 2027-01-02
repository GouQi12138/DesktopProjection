using System.Globalization;

namespace DesktopProjection;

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

internal sealed record HostOptions(Placement Placement, DisplayLayout Layout, string? DisplayId, Region? Region,
    string? Source, Hotkey Hotkey, bool Describe, bool Help, IReadOnlyList<string>? ForegroundDisplays = null,
    IReadOnlyList<string>? TargetDisplays = null, ContentPreset Preset = ContentPreset.WebPage)
{
    public ProjectionRequest Request(bool approved) =>
        new(Placement, Layout, DisplayId, Region, approved, ForegroundDisplays, TargetDisplays, Preset);

    public static HostOptions Parse(string[] args)
    {
        var placement = Placement.Preview;
        var preset = ContentPreset.WebPage;
        DisplayLayout? layout = null;
        string? display = null, source = null;
        string[]? foreground = null, targets = null;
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
            if (option is not ("--preset" or "--placement" or "--layout" or "--foreground-monitors" or "--monitor" or "--region" or "--source" or "--hotkey"))
                throw new ConfigurationException(new("UnknownOption", "Unknown command-line option. Use --help for supported options."));
            if (++i >= args.Length)
                throw new ConfigurationException(new("MissingOptionValue", "A command-line option is missing its value."));
            var value = args[i];
            switch (option)
            {
                case "--preset":
                    preset = ParseEnum<ContentPreset>(value, "InvalidPreset");
                    break;
                case "--placement":
                    placement = ParseEnum<Placement>(value, "InvalidPlacement");
                    break;
                case "--layout":
                    layout = ParseEnum<DisplayLayout>(value, "InvalidLayout");
                    break;
                case "--foreground-monitors":
                    foreground = ParseDisplays(value, "InvalidForegroundMonitors");
                    break;
                case "--monitor":
                    var ids = ParseDisplays(value, "InvalidMonitor");
                    if (ids.Length == 1) display = ids[0];
                    else targets = ids;
                    break;
                case "--region": region = ParseRegion(value); break;
                case "--source": source = value; break;
                case "--hotkey": hotkey = Hotkey.Parse(value); break;
            }
        }
        if (preset is ContentPreset.GoogleEarth or ContentPreset.TaskManager && source is not null)
            throw new ConfigurationException(new("PresetSourceConflict", $"Omit --source for {ProjectionNames.Label(preset)}."));
        if (preset != ContentPreset.WebPage && region is not null)
            throw new ConfigurationException(new("PresetRegionConflict", "Only a custom web page accepts a region."));
        if (preset != ContentPreset.WebPage && !seen.Contains("--placement")) placement = Placement.AboveIcons;
        if (targets is not null)
        {
            if (layout == DisplayLayout.SelectedDisplay)
                throw new ConfigurationException(new("SpanSelectionConflict", "Multiple displays require SpanDisplays."));
            layout = DisplayLayout.SpanDisplays;
        }
        if (ProjectionPolicy.RequiredLayout(placement) is { } required)
        {
            if (layout is not null && layout != required)
                throw new ConfigurationException(ProjectionPolicy.LayoutUnavailable(placement));
            layout = required;
        }
        if (layout == DisplayLayout.SpanDisplays && (display is not null || region is not null))
            throw new ConfigurationException(new("SpanSelectionConflict", "A span cannot also specify a single display or region."));
        if (foreground is not null && placement != Placement.Mixed)
            throw new ConfigurationException(new("ForegroundDisplaysWithoutMixed", "--foreground-monitors applies only to --placement Mixed."));
        return new(placement, layout ?? DisplayLayout.SelectedDisplay, display, region, source, hotkey, describe, help, foreground, targets, preset);
    }

    private static string[] ParseDisplays(string value, string code)
    {
        var ids = value.Split(',', StringSplitOptions.TrimEntries);
        if (ids.Any(string.IsNullOrEmpty) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new ConfigurationException(new(code, "Supply distinct current display device names separated by commas."));
        return ids;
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
    public const string EarthAddress = "https://earth.google.com/web/";

    public static ContentSource Create(string? address, ContentPreset preset = ContentPreset.WebPage)
    {
        // Explorer's "Copy as path" adds quotation marks.
        address = preset == ContentPreset.GoogleEarth ? EarthAddress : (address ?? "").Trim().Trim('"');
        if (preset == ContentPreset.FileExplorer)
        {
            if (!System.Uri.TryCreate(address, UriKind.Absolute, out var folder) || !folder.IsFile ||
                folder.IsUnc || !Path.IsPathFullyQualified(folder.LocalPath) || !Directory.Exists(folder.LocalPath))
                throw new ConfigurationException(new("FolderRequired", "Choose an existing folder on this computer."));
            return new(folder, "Folder");
        }
        if (address.Length == 0)
            throw new ConfigurationException(new("PageRequired", "Enter an https:// address or choose a file."));
        if (!System.Uri.TryCreate(address, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.IsUnc || uri.Scheme is not ("file" or "https"))
            throw new ConfigurationException(new("InvalidSource", "Use a full https:// address without a user name or password, or the full path of a file on this computer."));
        if (uri.IsFile && (!Path.IsPathFullyQualified(uri.LocalPath) || !File.Exists(uri.LocalPath)))
            throw new ConfigurationException(new("ContentFileMissing", "The selected page file does not exist."));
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
