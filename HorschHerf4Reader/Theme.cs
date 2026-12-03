using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SpColor = ScottPlot.Color;

#pragma warning disable WPF0001 // ThemeMode (Fluent light/dark for all standard controls) is marked experimental

namespace HorschHerf4Reader;

/// <summary>
/// Light / dark theme. Standard controls are themed by WPF's Fluent ThemeMode; the app's own colours are
/// brushes in Application.Resources (used via DynamicResource) and the chart colours below.
/// </summary>
public static class Theme
{
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HorschHerf4Reader", "settings.json");

    // app colours: key → (light, dark)
    private static readonly Dictionary<string, (string Light, string Dark)> Brushes = new()
    {
        ["AppBg"]        = ("#F4F5F7", "#16181D"),
        ["CardBg"]       = ("#FFFFFF", "#1F2228"),
        ["SubtleBg"]     = ("#FAFBFC", "#1A1D22"),
        ["Text"]         = ("#111827", "#E5E7EB"),
        ["Muted"]        = ("#6B7280", "#9CA3AF"),
        ["Border"]       = ("#DADDE3", "#33373F"),
        ["GridLine"]     = ("#EEF0F3", "#2A2E35"),
        ["HeaderBg"]     = ("#1F2937", "#0E1014"),
        ["HeaderDivider"]= ("#4B5563", "#3A3F48"),
        ["DropBorder"]   = ("#B8C0CC", "#4B5260"),
        ["PinBg"]        = ("#EEF2FF", "#23263A"),
        ["PinBorder"]    = ("#C7D2FE", "#3F4470"),
        ["HoverBg"]      = ("#F01F2937", "#F0353A44"),
        ["Error"]        = ("#B91C1C", "#F87171"),
    };

    // chart colours
    public static SpColor PlotBg => SpColor.FromHex(IsDark ? "#1F2228" : "#FFFFFF");
    public static SpColor PlotGrid => SpColor.FromHex(IsDark ? "#2E323A" : "#EEF0F3");
    public static SpColor PlotAxis => SpColor.FromHex(IsDark ? "#C9CDD4" : "#1F2937");
    public static SpColor PlotRefLine => SpColor.FromHex(IsDark ? "#D1D5DB" : "#374151");
    public static SpColor PinLine => SpColor.FromHex(IsDark ? "#A5B4FC" : "#4F46E5");

    private static readonly string[] LightPalette =
    [
        "#1f77b4", "#ff7f0e", "#2ca02c", "#d62728", "#9467bd", "#8c564b", "#e377c2", "#7f7f7f",
        "#bcbd22", "#17becf", "#000080", "#a0522d", "#00a86b", "#ff1493", "#556b2f", "#daa520",
    ];
    // same hues, brightened where the light variant would vanish on a dark background
    private static readonly string[] DarkPalette =
    [
        "#4ea3e8", "#ff9a3c", "#4cc24c", "#f05454", "#b293e0", "#c08a7a", "#f09bd6", "#b0b0b0",
        "#d8d93a", "#3fd6e6", "#7b8cff", "#d9875a", "#2fd897", "#ff5fb0", "#9bc46a", "#f2c14e",
    ];
    public static SpColor[] Palette => (IsDark ? DarkPalette : LightPalette).Select(SpColor.FromHex).ToArray();

    /// <summary>Called once at startup: saved choice, otherwise the Windows app theme.</summary>
    public static void Initialize()
    {
        bool dark;
        try
        {
            var json = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            dark = json.RootElement.GetProperty("theme").GetString() == "dark";
        }
        catch
        {
            dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is int v && v == 0;
        }
        Apply(dark, save: false);
    }

    public static void Toggle() => Apply(!IsDark, save: true);

    /// <summary>
    /// The theme's ListBoxItem style binds Horizontal/VerticalContentAlignment to the parent ItemsControl
    /// (RelativeSource FindAncestor). During a theme switch the items are briefly detached from the window,
    /// so that lookup fails and WPF logs binding errors. Detached items only see application resources, so
    /// the fixed values have to live there, on top of the current theme's style (re-created on every switch).
    /// </summary>
    private static void OverrideListBoxItemStyle(Application app)
    {
        app.Resources.Remove(typeof(ListBoxItem));
        var style = new Style(typeof(ListBoxItem), app.TryFindResource(typeof(ListBoxItem)) as Style);
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        app.Resources[typeof(ListBoxItem)] = style;
    }

    private static void Apply(bool dark, bool save)
    {
        IsDark = dark;
        var app = Application.Current;
        app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;

        OverrideListBoxItemStyle(app);

        foreach (var (key, (light, darkHex)) in Brushes)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkHex : light));
            brush.Freeze();
            app.Resources[key] = brush;
        }

        if (save)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { theme = dark ? "dark" : "light" }));
            }
            catch { /* not being able to remember the choice is not worth an error */ }
        }
        Changed?.Invoke();
    }
}
