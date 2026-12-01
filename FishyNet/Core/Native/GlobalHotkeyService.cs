using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FishyNet.Core.Native;

/// <summary>
/// Registers optional Win32 global hotkeys (Ctrl+Alt+G Gaming Boost, Ctrl+Alt+H Mini HUD,
/// Ctrl+Alt+P Pause/Resume Redirection) via RegisterHotKey and cleanly unregisters them on Dispose.
/// </summary>
public sealed partial class GlobalHotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int HotkeyGamingBoost = 0x4601;
    private const int HotkeyMiniHud = 0x4602;
    private const int HotkeyToggleRedirection = 0x4603;

    private const uint VK_G = 0x47;
    private const uint VK_H = 0x48;
    private const uint VK_P = 0x50;

    private HwndSource? _hwndSource;
    private nint _hwnd;
    private bool _disposed;

    public event Action? GamingBoostRequested;
    public event Action? MiniHudToggleRequested;
    public event Action? RedirectionToggleRequested;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint hWnd, int id);

    public void Attach(Window window)
    {
        if (_disposed || _hwnd != nint.Zero) return;

        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == nint.Zero) return;

        _hwnd = handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);

        uint mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        _ = RegisterHotKey(_hwnd, HotkeyGamingBoost, mods, VK_G);
        _ = RegisterHotKey(_hwnd, HotkeyMiniHud, mods, VK_H);
        _ = RegisterHotKey(_hwnd, HotkeyToggleRedirection, mods, VK_P);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case HotkeyGamingBoost:
                    GamingBoostRequested?.Invoke();
                    handled = true;
                    break;
                case HotkeyMiniHud:
                    MiniHudToggleRequested?.Invoke();
                    handled = true;
                    break;
                case HotkeyToggleRedirection:
                    RedirectionToggleRequested?.Invoke();
                    handled = true;
                    break;
            }
        }

        return nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        if (_hwnd != nint.Zero)
        {
            _ = UnregisterHotKey(_hwnd, HotkeyGamingBoost);
            _ = UnregisterHotKey(_hwnd, HotkeyMiniHud);
            _ = UnregisterHotKey(_hwnd, HotkeyToggleRedirection);
            _hwnd = nint.Zero;
        }
    }
}
