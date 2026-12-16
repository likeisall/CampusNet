using CampusNet.App.Helpers;
using CampusNet.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace CampusNet.App.Services;

public sealed record SurfacePreset(
    string Key,
    string Label,
    Color SwatchLight,
    Color SwatchDark,
    Color LightChrome,
    Color LightCanvas,
    Color DarkChrome,
    Color DarkCanvas,
    bool IsMica = false);

public sealed record AccentPreset(
    string Key,
    string Label,
    Color LightColor,
    Color DarkColor,
    bool IsSystem = false);

public static class ThemeManager
{
    public static readonly IReadOnlyList<SurfacePreset> Surfaces =
    [
        new("clean",      "纯净浅灰", Hex("#ECEFF4"), Hex("#1E222B"), Hex("#ECEFF4"), Hex("#F5F7FA"), Hex("#15181E"), Hex("#1C2028")),
        new("mist-blue",  "雾蓝清风", Hex("#DCEAF8"), Hex("#18283C"), Hex("#E4EEF8"), Hex("#F1F6FC"), Hex("#111924"), Hex("#16202E")),
        new("warm-paper", "暖纸米白", Hex("#EFE9DE"), Hex("#2B251F"), Hex("#F0ECE4"), Hex("#F8F6F1"), Hex("#1C1916"), Hex("#24201C")),
        new("mint",       "薄荷青雾", Hex("#DCEEE6"), Hex("#172C24"), Hex("#E4F2EC"), Hex("#F1F8F5"), Hex("#111C18"), Hex("#16241F")),
        new("lavender",   "暮紫微光", Hex("#E7E4F5"), Hex("#231E36"), Hex("#ECEAF6"), Hex("#F5F4FB"), Hex("#181623"), Hex("#201D2E")),
        new("mica",       "云母透明", Hex("#E2E8F0"), Hex("#2D3340"), Colors.Transparent, Colors.Transparent, Colors.Transparent, Colors.Transparent, IsMica: true)
    ];

    public static readonly IReadOnlyList<AccentPreset> Accents =
    [
        new("classic-blue", "经典蓝", Hex("#005BAC"), Hex("#3B8CE2")),
        new("apple-blue", "清爽蓝",   Hex("#0067C0"), Hex("#4EA8F5")),
        new("emerald",    "翡翠绿",   Hex("#15803D"), Hex("#34D399")),
        new("indigo",     "靛青紫",   Hex("#4F46E5"), Hex("#818CF8")),
        new("coral",      "珊瑚红",   Hex("#C83E3B"), Hex("#F87171")),
        new("slate",      "极简墨灰", Hex("#334155"), Hex("#64748B")),
        new("system",     "跟随系统", Hex("#0067C0"), Hex("#60A5FA"), IsSystem: true)
    ];

    public static bool ResolveIsDark(string? uiTheme) => (uiTheme ?? "system").Trim().ToLowerInvariant() switch
    {
        "dark" => true,
        "light" => false,
        _ => !WindowHelper.IsAppLightTheme()
    };

    public static bool IsMicaSupported()
    {
        try { return MicaController.IsSupported(); }
        catch { return false; }
    }

    public static void Apply(Window window, FrameworkElement rootElement, AppConfig cfg)
    {
        var isDark = ResolveIsDark(cfg.UiTheme);
        var surface = Surfaces.FirstOrDefault(s => s.Key == cfg.UiSurface) ?? Surfaces[0];
        if (surface.IsMica && !IsMicaSupported())
            surface = Surfaces[0];
        var accent = Accents.FirstOrDefault(a => a.Key == cfg.UiAccent) ?? Accents[0];

        // 1. 同步深浅主题与 DWM 原生标题栏（防止切深浅色时闪白或按钮看不清）
        rootElement.RequestedTheme = (cfg.UiTheme ?? "system").ToLowerInvariant() switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default
        };
        WindowHelper.ApplyDwmTheme(window, isDark);
        WindowHelper.SyncTitleBarColors(window, isDark);

        // 2. 应用底色或云母材质（原地改 SolidColorBrush.Color，全页面零延迟无闪烁同步）
        if (surface.IsMica)
        {
            if (window.SystemBackdrop is not MicaBackdrop)
                window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            SetBrushColor("AppChromeBrush", Colors.Transparent);
            SetBrushColor("AppCanvasBrush", isDark ? Color.FromArgb(90, 28, 30, 36) : Color.FromArgb(145, 255, 255, 255));
        }
        else
        {
            if (window.SystemBackdrop is not null)
                window.SystemBackdrop = null;
            SetBrushColor("AppChromeBrush", isDark ? surface.DarkChrome : surface.LightChrome);
            SetBrushColor("AppCanvasBrush", isDark ? surface.DarkCanvas : surface.LightCanvas);
        }

        // 3. 应用按钮/开关/导航主色调
        var primaryColor = ResolveAccentColor(accent, isDark);
        var hoverColor = AdjustBrightness(primaryColor, isDark ? 1.12 : 0.90);
        var pressedColor = AdjustBrightness(primaryColor, isDark ? 0.88 : 0.80);

        SetBrushColor("AppAccentBrush", primaryColor);
        SetBrushColor("AppAccentHoverBrush", hoverColor);
        SetBrushColor("AppAccentPressedBrush", pressedColor);
        SetBrushColor("AppAccentSoftBrush", Color.FromArgb(isDark ? (byte)42 : (byte)28, primaryColor.R, primaryColor.G, primaryColor.B));
    }

    public static Color ResolveAccentColor(AccentPreset preset, bool isDark)
    {
        if (preset.IsSystem)
        {
            try
            {
                return new UISettings().GetColorValue(isDark ? UIColorType.AccentLight2 : UIColorType.Accent);
            }
            catch { }
        }
        return isDark ? preset.DarkColor : preset.LightColor;
    }

    private static void SetBrushColor(string resourceKey, Color color)
    {
        if (Application.Current.Resources.TryGetValue(resourceKey, out var obj) && obj is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    private static Color AdjustBrightness(Color c, double factor)
    {
        static byte Clamp(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);
        return Color.FromArgb(c.A, Clamp(c.R * factor), Clamp(c.G * factor), Clamp(c.B * factor));
    }

    public static Color Hex(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length == 6)
        {
            return Color.FromArgb(255,
                Convert.ToByte(s[0..2], 16),
                Convert.ToByte(s[2..4], 16),
                Convert.ToByte(s[4..6], 16));
        }
        if (s.Length == 8)
        {
            return Color.FromArgb(
                Convert.ToByte(s[0..2], 16),
                Convert.ToByte(s[2..4], 16),
                Convert.ToByte(s[4..6], 16),
                Convert.ToByte(s[6..8], 16));
        }
        return Colors.Transparent;
    }
}
