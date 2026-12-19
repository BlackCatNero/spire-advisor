using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>
/// A borderless always-on-top window that tracks the game window and holds the advisor's own drawing
/// (HUD, highlights, settings, feedback, popups, top-bar figure). Window capture of the game then leaves
/// the advisor out, and the "SpireAdvisor" window can be captured on its own.
///
/// The window is clipped to the pixels that actually belong to the advisor. A game build without a
/// transparent framebuffer cannot paint a fullscreen clear color over the table.
/// Clicks land on the advisor only over its buttons and panels; everything else falls through to the game.
/// </summary>
public sealed class CaptureOverlay : IDisposable
{
    public readonly List<Rect2> Interactive = new List<Rect2>();
    public readonly List<Rect2> Visual = new List<Rect2>();

    private readonly Node _gameRoot;
    private Window? _window;
    private bool _enabled;
    private bool _failed;
    private bool _logged;
    private int _waitFrames;
    private int _regionHash;
    private bool _regionValid;
    private Vector2I _regionSize;

    public CaptureOverlay(Node gameRoot)
    {
        _gameRoot = gameRoot;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_failed || value == _enabled)
            {
                return;
            }
            if (value && !EnsureWindow())
            {
                return;
            }
            Node from = _enabled && _window != null ? _window : _gameRoot;
            _enabled = value && _window != null;
            Node to = _enabled ? _window! : _gameRoot;
            if (from != to)
            {
                MoveOurLayers(from, to);
            }
            if (!_enabled && _window != null && GodotObject.IsInstanceValid(_window))
            {
                _window.Visible = false;
            }
        }
    }

    /// <summary>Where new advisor canvas layers should be parented.</summary>
    public Node UiParent => _enabled && _window != null && GodotObject.IsInstanceValid(_window) ? _window : _gameRoot;

    /// <summary>Match the game window's position, size and stretch. Call once per frame before UI layout.</summary>
    public void SyncToGame()
    {
        if (!_enabled || _window == null || !GodotObject.IsInstanceValid(_window))
        {
            return;
        }
        if (!Realize(out IntPtr hwnd))
        {
            return;
        }
        CopyStretch();
        Vector2I pos = DisplayServer.WindowGetPosition(0);
        Vector2I size = DisplayServer.WindowGetSize(0);
        if (size.X < 32 || size.Y < 32 || IsMinimized(hwnd))
        {
            _window.Visible = false;
            return;
        }
        if (_window.Position != pos)
        {
            _window.Position = pos;
        }
        if (_window.Size != size)
        {
            _window.Size = size;
        }
        if (_window.Title != "SpireAdvisor")
        {
            _window.Title = "SpireAdvisor";
        }
    }

    /// <summary>Clip the window to <see cref="Interactive"/> and <see cref="Visual"/> and publish the click shape.</summary>
    public void ApplyShape()
    {
        if (!_enabled || _window == null || !GodotObject.IsInstanceValid(_window))
        {
            return;
        }
        if (!Realize(out IntPtr hwnd))
        {
            return;
        }
        bool foreground = IsForeground(hwnd);
        bool any = HasArea(Interactive) || HasArea(Visual);
        Vector2I size = DisplayServer.WindowGetSize(0);
        // Stay visible while another app is in front so a capture tool can still select this window.
        // Always-on-top is only needed while the game itself is the foreground window.
        bool show = any && size.X >= 32 && size.Y >= 32 && !IsMinimized(hwnd);
        int id = _window.GetWindowId();
        if (id > 0)
        {
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.AlwaysOnTop, show && foreground, id);
        }
        if (!show)
        {
            // A hidden window never lays its panels out, so the first frames have no rectangles yet.
            // Stay visible to Godot and clip the OS window to nothing until those rectangles exist.
            if (!any && !IsMinimized(hwnd) && size.X >= 32 && size.Y >= 32)
            {
                if (OperatingSystem.IsWindows())
                {
                    ApplyRegion(hwnd, 1f, 1f);
                    _regionValid = false;
                }
                _window.MousePassthrough = true;
                _window.Visible = true;
                return;
            }
            _window.Visible = false;
            _window.MousePassthrough = true;
            return;
        }

        float sx = 1f, sy = 1f;
        ClientScale(hwnd, ref sx, ref sy);
        if (OperatingSystem.IsWindows())
        {
            int hash = RegionHash();
            if (!_regionValid || hash != _regionHash || size != _regionSize)
            {
                _regionValid = true;
                _regionHash = hash;
                _regionSize = size;
                ApplyRegion(hwnd, sx, sy);
            }
            TryPerPixelAlpha(hwnd);
        }

        bool clickable = HasArea(Interactive);
        if (id > 0)
        {
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.MousePassthrough, !clickable, id);
        }
        _window.MousePassthrough = !clickable;
        _window.MousePassthroughPolygon = clickable ? BuildPolygon(Interactive, sx, sy) : Array.Empty<Vector2>();
        _window.Visible = true;
        if (!_logged)
        {
            _logged = true;
            SpireAdvisor.Log.Info("capture window ready: \"SpireAdvisor\" can be shared separately from the game");
        }
    }

    public void Dispose()
    {
        _enabled = false;
        if (_window != null && GodotObject.IsInstanceValid(_window))
        {
            _window.Visible = false;
            _window.QueueFree();
        }
        _window = null;
    }

    private bool EnsureWindow()
    {
        if (_window != null && GodotObject.IsInstanceValid(_window))
        {
            return true;
        }
        if (!OperatingSystem.IsWindows() && !TransparencyAllowed())
        {
            SpireAdvisor.Log.Warn("separate capture window needs per-pixel transparency on this platform; drawing inside the game");
            _failed = true;
            return false;
        }
        try
        {
            ProjectSettings.SetSetting("display/window/per_pixel_transparency/allowed", true);
        }
        catch
        {
            // The engine reads this at startup. The window is still clipped to the advisor's own pixels.
        }

        Vector2I size = DisplayServer.WindowGetSize(0);
        if (size.X < 32 || size.Y < 32)
        {
            size = new Vector2I(1280, 720);
        }
        Window win = new Window
        {
            Title = "SpireAdvisor",
            Borderless = true,
            AlwaysOnTop = true,
            Unfocusable = true,
            Transparent = true,
            TransparentBg = true,
            Unresizable = true,
            ForceNative = true,
            Visible = false,
            MousePassthrough = true,
            Size = size,
            Position = DisplayServer.WindowGetPosition(0),
        };
        _gameRoot.AddChild(win);
        _window = win;
        int id = win.GetWindowId();
        // Window id 0 is the game itself. Flags must never be applied to it.
        if (id > 0)
        {
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Transparent, true, id);
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, true, id);
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.AlwaysOnTop, true, id);
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.NoFocus, true, id);
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.MousePassthrough, true, id);
        }
        CopyStretch();
        return true;
    }

    private bool Realize(out IntPtr hwnd)
    {
        hwnd = OurHwnd();
        if (hwnd == IntPtr.Zero)
        {
            _window!.Visible = true;
            hwnd = OurHwnd();
            if (hwnd == IntPtr.Zero)
            {
                _window.Visible = false;
                if (++_waitFrames > 20)
                {
                    Fail("separate capture window was not created; drawing inside the game");
                }
                return false;
            }
        }
        IntPtr game = GameHwnd();
        if (game != IntPtr.Zero && hwnd == game)
        {
            Fail("separate capture window was embedded in the game; drawing inside the game");
            hwnd = IntPtr.Zero;
            return false;
        }
        _waitFrames = 0;
        return true;
    }

    private void Fail(string message)
    {
        if (_failed)
        {
            return;
        }
        _failed = true;
        _enabled = false;
        if (_window != null && GodotObject.IsInstanceValid(_window))
        {
            MoveOurLayers(_window, _gameRoot);
            _window.Visible = false;
            _window.QueueFree();
        }
        _window = null;
        SpireAdvisor.Log.Warn(message);
    }

    private void CopyStretch()
    {
        if (_window == null)
        {
            return;
        }
        Viewport? game = _gameRoot.GetViewport();
        if (game == null)
        {
            return;
        }
        if (_window.ContentScaleMode != game.ContentScaleMode)
        {
            _window.ContentScaleMode = game.ContentScaleMode;
        }
        if (_window.ContentScaleAspect != game.ContentScaleAspect)
        {
            _window.ContentScaleAspect = game.ContentScaleAspect;
        }
        if (Math.Abs(_window.ContentScaleFactor - game.ContentScaleFactor) > 0.001f)
        {
            _window.ContentScaleFactor = game.ContentScaleFactor;
        }
        if (game.ContentScaleSize.X > 0 && game.ContentScaleSize.Y > 0 && _window.ContentScaleSize != game.ContentScaleSize)
        {
            _window.ContentScaleSize = game.ContentScaleSize;
        }
    }

    private IntPtr OurHwnd()
    {
        if (_window == null || !GodotObject.IsInstanceValid(_window))
        {
            return IntPtr.Zero;
        }
        int id = _window.GetWindowId();
        if (id <= 0)
        {
            return IntPtr.Zero;
        }
        return new IntPtr(DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, id));
    }

    private static IntPtr GameHwnd()
    {
        return new IntPtr(DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, 0));
    }

    private bool IsForeground(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows())
        {
            return DisplayServer.WindowIsFocused(0);
        }
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            return DisplayServer.WindowIsFocused(0);
        }
        return fg == GameHwnd() || fg == hwnd;
    }

    private static bool IsMinimized(IntPtr overlay)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        IntPtr game = GameHwnd();
        return (game != IntPtr.Zero && IsIconic(game)) || (overlay != IntPtr.Zero && IsIconic(overlay));
    }

    private void ClientScale(IntPtr hwnd, ref float sx, ref float sy)
    {
        if (!OperatingSystem.IsWindows() || _window == null || !GetClientRect(hwnd, out Rect cr))
        {
            return;
        }
        int cw = cr.Right - cr.Left;
        int ch = cr.Bottom - cr.Top;
        Vector2 view = _window.GetVisibleRect().Size;
        if (view.X > 1f && cw > 1)
        {
            sx = cw / view.X;
        }
        if (view.Y > 1f && ch > 1)
        {
            sy = ch / view.Y;
        }
    }

    private void ApplyRegion(IntPtr hwnd, float sx, float sy)
    {
        IntPtr acc = CreateRectRgn(0, 0, 0, 0);
        bool any = Or(ref acc, Interactive, sx, sy) | Or(ref acc, Visual, sx, sy);
        if (!any)
        {
            DeleteObject(acc);
            IntPtr empty = CreateRectRgn(0, 0, 0, 0);
            if (SetWindowRgn(hwnd, empty, false) == 0)
            {
                DeleteObject(empty);
            }
            return;
        }
        if (SetWindowRgn(hwnd, acc, false) == 0)
        {
            DeleteObject(acc);
        }
    }

    private static bool Or(ref IntPtr acc, List<Rect2> rects, float sx, float sy)
    {
        bool any = false;
        foreach (Rect2 r in rects)
        {
            if (r.Size.X < 2f || r.Size.Y < 2f)
            {
                continue;
            }
            int x1 = (int)Math.Floor(r.Position.X * sx);
            int y1 = (int)Math.Floor(r.Position.Y * sy);
            int x2 = (int)Math.Ceiling((r.Position.X + r.Size.X) * sx);
            int y2 = (int)Math.Ceiling((r.Position.Y + r.Size.Y) * sy);
            if (x2 <= x1 || y2 <= y1)
            {
                continue;
            }
            IntPtr one = CreateRectRgn(x1, y1, x2, y2);
            IntPtr dest = CreateRectRgn(0, 0, 0, 0);
            CombineRgn(dest, acc, one, 2);
            DeleteObject(one);
            DeleteObject(acc);
            acc = dest;
            any = true;
        }
        return any;
    }

    private static void TryPerPixelAlpha(IntPtr hwnd)
    {
        // An empty blur region asks DWM to use the window's alpha channel, when the framebuffer has one.
        IntPtr rgn = CreateRectRgn(0, 0, -1, -1);
        var bb = new BlurBehind
        {
            Flags = 0x1 | 0x2,
            Enable = 1,
            Region = rgn,
        };
        try
        {
            DwmEnableBlurBehindWindow(hwnd, ref bb);
        }
        catch
        {
            // The clip region still limits the window if DWM is unavailable.
        }
        DeleteObject(rgn);
    }

    private int RegionHash()
    {
        int h = 17;
        void Mix(List<Rect2> list)
        {
            foreach (Rect2 r in list)
            {
                h = unchecked(h * 31 + (int)r.Position.X);
                h = unchecked(h * 31 + (int)r.Position.Y);
                h = unchecked(h * 31 + (int)r.Size.X);
                h = unchecked(h * 31 + (int)r.Size.Y);
            }
        }
        Mix(Interactive);
        Mix(Visual);
        return h;
    }

    private static bool HasArea(List<Rect2> rects)
    {
        foreach (Rect2 r in rects)
        {
            if (r.Size.X >= 2f && r.Size.Y >= 2f)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>One even-odd polygon covering every rectangle, so the gaps between them still click the game.</summary>
    private static Vector2[] BuildPolygon(List<Rect2> rects, float sx, float sy)
    {
        int n = 0;
        foreach (Rect2 r in rects)
        {
            if (r.Size.X >= 2f && r.Size.Y >= 2f)
            {
                n++;
            }
        }
        if (n == 0)
        {
            return Array.Empty<Vector2>();
        }
        var pts = new List<Vector2>(n * 6);
        bool first = true;
        Vector2 home = default;
        foreach (Rect2 r in rects)
        {
            if (r.Size.X < 2f || r.Size.Y < 2f)
            {
                continue;
            }
            Vector2 a = new Vector2(r.Position.X * sx, r.Position.Y * sy);
            Vector2 c = new Vector2((r.Position.X + r.Size.X) * sx, (r.Position.Y + r.Size.Y) * sy);
            if (first)
            {
                home = a;
                first = false;
                pts.Add(a);
            }
            else
            {
                pts.Add(a);
            }
            pts.Add(new Vector2(c.X, a.Y));
            pts.Add(c);
            pts.Add(new Vector2(a.X, c.Y));
            pts.Add(a);
            if (a != home)
            {
                pts.Add(home);
            }
        }
        return pts.ToArray();
    }

    private static void MoveOurLayers(Node from, Node to)
    {
        if (from == to)
        {
            return;
        }
        var moving = new List<Node>();
        foreach (Node child in from.GetChildren())
        {
            if (child is CanvasLayer && child.Name.ToString().StartsWith("SpireAdvisor", StringComparison.Ordinal))
            {
                moving.Add(child);
            }
        }
        foreach (Node child in moving)
        {
            from.RemoveChild(child);
            to.AddChild(child);
        }
    }

    private static bool TransparencyAllowed()
    {
        try
        {
            return ProjectSettings.GetSetting("display/window/per_pixel_transparency/allowed").AsBool();
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind
    {
        public uint Flags;
        public int Enable;
        public IntPtr Region;
        public int Transition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref BlurBehind blur);
}
