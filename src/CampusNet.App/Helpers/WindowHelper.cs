using System.Runtime.InteropServices;
using CampusNet.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace CampusNet.App.Helpers;

public static partial class WindowHelper
{
    private const int SW_RESTORE = 9;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static IntPtr GetHwnd(Window window) => WindowNative.GetWindowHandle(window);

    public static AppWindow GetAppWindow(Window window)
    {
        var hwnd = GetHwnd(window);
        var id = Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(id);
    }

    public static void ApplyDwmTheme(Window window, bool isDark)
    {
        try
        {
            var hwnd = GetHwnd(window);
            var dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch { }
    }

    public static void SyncTitleBarColors(Window window, bool isDark)
    {
        try
        {
            var tb = GetAppWindow(window).TitleBar;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            if (isDark)
            {
                tb.ButtonForegroundColor = Color.FromArgb(255, 241, 245, 249);
                tb.ButtonInactiveForegroundColor = Color.FromArgb(140, 241, 245, 249);
                tb.ButtonHoverForegroundColor = Colors.White;
                tb.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
                tb.ButtonPressedForegroundColor = Color.FromArgb(220, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = Color.FromArgb(40, 255, 255, 255);
            }
            else
            {
                tb.ButtonForegroundColor = Color.FromArgb(255, 30, 41, 59);
                tb.ButtonInactiveForegroundColor = Color.FromArgb(140, 30, 41, 59);
                tb.ButtonHoverForegroundColor = Colors.Black;
                tb.ButtonHoverBackgroundColor = Color.FromArgb(16, 15, 23, 42);
                tb.ButtonPressedForegroundColor = Colors.Black;
                tb.ButtonPressedBackgroundColor = Color.FromArgb(28, 15, 23, 42);
            }
        }
        catch { }
    }

    public static void ApplyInitialBounds(Window window, AppConfig cfg, int defaultWidthDip = 960, int defaultHeightDip = 720)
    {
        try
        {
            if (cfg.WindowWidth is int savedW && cfg.WindowHeight is int savedH && savedW >= 720 && savedH >= 520)
            {
                var appWindow = GetAppWindow(window);
                if (cfg.WindowX is int savedX && cfg.WindowY is int savedY && IsBoundsVisibleOnAnyDisplay(savedX, savedY, savedW, savedH))
                {
                    var rect = new RectInt32(savedX, savedY, savedW, savedH);
                    var displayArea = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Primary);
                    if (displayArea is not null)
                    {
                        var work = displayArea.WorkArea;
                        var clampedW = Math.Min(savedW, work.Width);
                        var clampedH = Math.Min(savedH, work.Height);
                        var maxX = Math.Max(work.X, work.X + work.Width - clampedW);
                        var maxY = Math.Max(work.Y, work.Y + work.Height - clampedH);
                        rect = new RectInt32(
                            Math.Clamp(savedX, work.X, maxX),
                            Math.Clamp(savedY, work.Y, maxY),
                            clampedW,
                            clampedH);
                    }
                    appWindow.MoveAndResize(rect);
                    return;
                }

                // 仅恢复有效尺寸，位置落到屏幕外时自动在主屏居中兜底
                appWindow.Resize(new SizeInt32(savedW, savedH));
                CenterOnDisplay(appWindow, savedW, savedH);
                return;
            }
        }
        catch { }

        ResizeAndCenter(window, defaultWidthDip, defaultHeightDip);
    }

    public static bool TryCaptureBounds(Window window, AppConfig cfg)
    {
        try
        {
            var appWindow = GetAppWindow(window);
            if (!appWindow.IsVisible) return false;
            if (appWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State != OverlappedPresenterState.Restored)
            {
                return false;
            }

            var pos = appWindow.Position;
            var size = appWindow.Size;
            if (size.Width < 720 || size.Height < 520) return false;
            if (!IsBoundsVisibleOnAnyDisplay(pos.X, pos.Y, size.Width, size.Height)) return false;

            if (cfg.WindowX == pos.X && cfg.WindowY == pos.Y &&
                cfg.WindowWidth == size.Width && cfg.WindowHeight == size.Height)
            {
                return false;
            }

            cfg.WindowX = pos.X;
            cfg.WindowY = pos.Y;
            cfg.WindowWidth = size.Width;
            cfg.WindowHeight = size.Height;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBoundsVisibleOnAnyDisplay(int x, int y, int w, int h)
    {
        try
        {
            var areas = DisplayArea.FindAll();
            for (var i = 0; i < areas.Count; i++)
            {
                var work = areas[i].WorkArea;
                var overlapX = Math.Min(x + w, work.X + work.Width) - Math.Max(x, work.X);
                var overlapY = Math.Min(y + h, work.Y + work.Height) - Math.Max(y, work.Y);
                if (overlapX >= 160 && overlapY >= 90 && y >= work.Y - 40)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static void CenterOnDisplay(AppWindow appWindow, int pxW, int pxH)
    {
        var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        if (displayArea is null) return;
        var work = displayArea.WorkArea;
        var clampedW = Math.Min(pxW, work.Width);
        var clampedH = Math.Min(pxH, work.Height);
        if (clampedW != pxW || clampedH != pxH)
            appWindow.Resize(new SizeInt32(clampedW, clampedH));
        var x = work.X + (work.Width - clampedW) / 2;
        var y = work.Y + (work.Height - clampedH) / 2;
        appWindow.Move(new PointInt32(Math.Max(work.X, x), Math.Max(work.Y, y)));
    }

    public static void ResizeAndCenter(Window window, int widthDip, int heightDip)
    {
        var hwnd = GetHwnd(window);
        var appWindow = GetAppWindow(window);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var pxW = (int)Math.Round(widthDip * scale);
        var pxH = (int)Math.Round(heightDip * scale);
        appWindow.Resize(new SizeInt32(pxW, pxH));
        CenterOnDisplay(appWindow, pxW, pxH);
    }

    // 首次展示：直接走 WinUI Activate()，等待 XAML 首帧与背景色合成完再现身，避免先闪白壳
    public static void ShowInitial(Window window)
    {
        window.Activate();
        SetForegroundWindow(GetHwnd(window));
    }

    // 从托盘恢复显示
    public static void ShowAndFocus(Window window)
    {
        var hwnd = GetHwnd(window);
        var appWindow = GetAppWindow(window);
        appWindow.Show();
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);
        window.Activate();
        SetForegroundWindow(hwnd);
    }

    public static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("SystemUsesLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    public static bool IsAppLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return true;
    }
}
