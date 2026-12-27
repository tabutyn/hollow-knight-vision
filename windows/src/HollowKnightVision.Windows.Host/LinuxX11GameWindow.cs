using System.Runtime.InteropServices;
using System.Text;
using HollowKnightVision.Windows.Core;

namespace HollowKnightVision.Windows.Host;

/// <summary>Window-only capture for the CLI on Xorg and XWayland.</summary>
internal sealed class LinuxX11GameWindow : IDisposable
{
    private const string X11 = "libX11.so.6";
    private const string Composite = "libXcomposite.so.1";
    private const int Viewable = 2;
    private const int ZPixmap = 2;
    private const int RedirectAutomatic = 0;
    private const nint ClientMessage = 33;
    private const nint SubstructureEvents = (1 << 19) | (1 << 20);
    private static readonly object ErrorHandlerLock = new();
    private static readonly ErrorHandler IgnoreXError = (_, _) => 0;
    private static readonly (uint Symbol, InputButtons Button)[] GameKeys =
    [
        (0xff51, InputButtons.Left), (0xff52, InputButtons.Up), (0xff53, InputButtons.Right), (0xff54, InputButtons.Down),
        ('a', InputButtons.ActionA), ('z', InputButtons.ActionZ), ('x', InputButtons.ActionX), ('i', InputButtons.Inventory),
        ('p', InputButtons.PauseMenu), (0xff1b, InputButtons.PauseMenu), ('f', InputButtons.QuickCast),
        ('c', InputButtons.Dash), ('e', InputButtons.SuperDash), ('d', InputButtons.DreamNail)
    ];

    private readonly nint display;
    private readonly nuint root;
    private DesktopCaptureTarget? redirectedTarget;

    internal LinuxX11GameWindow()
    {
        lock (ErrorHandlerLock)
        {
            display = XOpenDisplay(nint.Zero);
            if (display == nint.Zero) throw new InvalidOperationException(
                "Cannot connect to the X11 display. Run Vision in the game's Xorg or XWayland session.");
            root = XDefaultRootWindow(display);
        }
    }

    private static T WithErrorHandler<T>(Func<T> read)
    {
        // Xlib's error handler is shared by the CLI's discovery and capture
        // connections. A window can vanish between any two X11 requests.
        lock (ErrorHandlerLock)
        {
            var prior = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(IgnoreXError));
            try { return read(); }
            finally { XSetErrorHandler(prior); }
        }
    }

    internal static HollowKnightWindow? FindBest()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return null;
        using var connection = new LinuxX11GameWindow();
        return WithErrorHandler(connection.FindBestWindow);
    }

    private HollowKnightWindow? FindBestWindow()
    {
        var windows = ReadWords(root, "_NET_CLIENT_LIST", 33);
        if (windows.Length == 0) windows = RootChildren();
        var candidates = windows.Select(ReadWindow).OfType<HollowKnightWindow>().ToArray();
        var index = GameWindowSelection.BestIndex(candidates.Select(window => new GameWindowCandidate(
            window.Title, window.ClientWidth, window.ClientHeight, window.IsMinimized)).ToArray());
        return index is { } selected ? candidates[selected] : null;
    }

    internal static bool OwnsForegroundWindow(int processId)
    {
        using var connection = new LinuxX11GameWindow();
        return WithErrorHandler(() =>
        {
            var active = connection.ReadWords(connection.root, "_NET_ACTIVE_WINDOW", 33).FirstOrDefault();
            return active != 0 && connection.ReadWindow(active)?.ProcessId == processId;
        });
    }

    internal static bool Activate(nint window, int processId)
    {
        using var connection = new LinuxX11GameWindow();
        return WithErrorHandler(() => connection.RequestActivation(window, processId));
    }

    private bool RequestActivation(nint window, int processId)
    {
        var handle = (nuint)window;
        if (ReadWindow(handle)?.ProcessId != processId) return false;
        if (HasInputFocus(handle)) return true;
        var atom = XInternAtom(display, "_NET_ACTIVE_WINDOW", 1);
        if (atom == 0) return false;
        // XEvent is a union of 24 longs. The EWMH request uses a client
        // message with source 1 (an application) and CurrentTime.
        var message = new nint[24];
        message[0] = ClientMessage;
        message[3] = display;
        message[4] = window;
        message[5] = (nint)atom;
        message[6] = 32;
        message[7] = 1;
        message[9] = (nint)ReadWords(root, "_NET_ACTIVE_WINDOW", 33).FirstOrDefault();
        if (XSendEvent(display, root, 0, SubstructureEvents, message) == 0)
            return false;
        XFlush(display);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasInputFocus(handle))
                return true;
            Thread.Sleep(20);
        }
        return false;
    }

    internal BgraFrame Capture(HollowKnightWindow window, long captureId) => WithErrorHandler(() =>
    {
        try { return CaptureFrame(window, captureId); }
        catch (InvalidOperationException)
        {
            ReleaseRedirect();
            throw;
        }
    });

    internal InputButtons? ReadInput(HollowKnightWindow window) => WithErrorHandler<InputButtons?>(() =>
    {
        var target = (nuint)window.Handle;
        XGetInputFocus(display, out var focus, out _);
        if (!IsInsideWindow(focus, target)) return null;
        var active = ReadWords(root, "_NET_ACTIVE_WINDOW", 33).FirstOrDefault();
        if (active != 0 && active != target) return null;
        var keys = new byte[32];
        if (XQueryKeymap(display, keys) == 0) return null;
        XGetInputFocus(display, out var current, out _);
        if (current != focus) return null;

        var held = InputButtons.None;
        foreach (var (symbol, button) in GameKeys)
        {
            var code = XKeysymToKeycode(display, symbol);
            if (code != 0 && (keys[code / 8] & (1 << (code % 8))) != 0) held |= button;
        }
        return held;
    });

    private bool HasInputFocus(nuint target)
    {
        XGetInputFocus(display, out var focus, out _);
        if (!IsInsideWindow(focus, target)) return false;
        var active = ReadWords(root, "_NET_ACTIVE_WINDOW", 33).FirstOrDefault();
        return active == 0 || active == target;
    }

    private bool IsInsideWindow(nuint focus, nuint target)
    {
        while (focus > 1 && focus != root)
        {
            if (focus == target) return true;
            var result = XQueryTree(display, focus, out _, out var parent, out var children, out _);
            if (children != nint.Zero) XFree(children);
            if (result == 0 || parent == focus) return false;
            focus = parent;
        }
        return false;
    }

    private BgraFrame CaptureFrame(HollowKnightWindow window, long captureId)
    {
        var handle = (nuint)window.Handle;
        if (ReadWindow(handle) is not { IsMinimized: false } current
            || current.ProcessId != window.ProcessId
            || XGetWindowAttributes(display, handle, out var attributes) == 0
            || attributes.MapState != Viewable)
            throw new InvalidOperationException("Hollow Knight's X11 window is gone or minimized.");

        if (XCompositeQueryVersion(display, out var major, out var minor) == 0
            || (major == 0 && minor < 2))
            throw new InvalidOperationException("Target-window capture requires X Composite 0.2 or later.");
        var visual = Marshal.PtrToStructure<XVisual>(attributes.Visual);
        if (!BitConverter.IsLittleEndian || visual.RedMask != 0xff0000
            || visual.GreenMask != 0xff00 || visual.BlueMask != 0xff)
            throw new InvalidOperationException("The game window uses an unsupported X11 pixel format.");

        var target = new DesktopCaptureTarget(window.Handle, window.ProcessId);
        if (redirectedTarget != target)
        {
            ReleaseRedirect();
            XCompositeRedirectWindow(display, handle, RedirectAutomatic);
            XSync(display, 0);
            redirectedTarget = target;
            // Xorg can start with an empty backing pixmap when the game was
            // occluded before redirection. Give Unity time to publish pixels.
            Thread.Sleep(34);
        }

        var pixmap = XCompositeNameWindowPixmap(display, handle);
        try
        {
            // A window pixmap has its own storage, so an overlapping app or
            // Vision's preview cannot end up in the captured game image.
            var image = XGetImage(display, pixmap, attributes.Border, attributes.Border,
                (uint)attributes.Width, (uint)attributes.Height, nuint.MaxValue, ZPixmap);
            if (image == nint.Zero)
                throw new InvalidOperationException("X11 could not read the game pixmap. The window may have resized.");
            try
            {
                var data = Marshal.PtrToStructure<XImage>(image);
                if (data.BitsPerPixel != 32 || data.ByteOrder != 0 || data.Data == nint.Zero)
                    throw new InvalidOperationException("The game window uses an unsupported X11 image layout.");
                var pixels = new byte[checked(data.Stride * attributes.Height)];
                Marshal.Copy(data.Data, pixels, 0, pixels.Length);
                // Pixels are XRGB (or ARGB), so expose an opaque BGRA frame.
                for (var row = 0; row < attributes.Height; row++)
                    for (var x = 0; x < attributes.Width; x++)
                        pixels[row * data.Stride + x * BgraFrame.BytesPerPixel + 3] = 255;
                return new BgraFrame(attributes.Width, attributes.Height, data.Stride,
                    pixels, captureId, DateTimeOffset.UtcNow);
            }
            finally
            {
                XDestroyImage(image);
            }
        }
        finally
        {
            XFreePixmap(display, pixmap);
            XSync(display, 0);
        }
    }

    private void ReleaseRedirect()
    {
        if (redirectedTarget is not { } target) return;
        redirectedTarget = null;
        var handle = (nuint)target.WindowHandle;
        // The server can give a replacement game process the same window ID.
        if (ReadWords(handle, "_NET_WM_PID", 6).FirstOrDefault() == (nuint)target.ProcessId)
        {
            XCompositeUnredirectWindow(display, handle, RedirectAutomatic);
            XSync(display, 0);
        }
    }

    private HollowKnightWindow? ReadWindow(nuint window)
    {
        var pid = ReadWords(window, "_NET_WM_PID", 6).FirstOrDefault();
        if (pid == 0 || pid > int.MaxValue || (int)pid == Environment.ProcessId) return null;
        var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
        var name = Path.GetFileName(target);
        var owner = ReadWords(window, "WM_TRANSIENT_FOR", 33).FirstOrDefault();
        if (!SourceWindowIdentity.IsHollowKnightProcess(name)
            || (owner != 0 && owner != root)
            || XGetWindowAttributes(display, window, out var attributes) == 0
            || attributes.OverrideRedirect != 0
            || !SourceWindowIdentity.IsCaptureWindow(name, (int)pid, Environment.ProcessId,
                true, attributes.Width, attributes.Height)) return null;
        var title = ReadTitle(window);
        // The native Unity game can set WM_TRANSIENT_FOR to the root window.
        // An ordinary game window in that case still advertises the normal type.
        if (owner == root)
        {
            var normal = XInternAtom(display, "_NET_WM_WINDOW_TYPE_NORMAL", 1);
            if (!string.Equals(title.Trim(), "Hollow Knight", StringComparison.OrdinalIgnoreCase)
                || normal == 0 || !ReadWords(window, "_NET_WM_WINDOW_TYPE", 4).Contains(normal))
                return null;
        }
        return new HollowKnightWindow((nint)window, (int)pid, name!, title,
            attributes.Width, attributes.Height, attributes.MapState != Viewable);
    }

    private string ReadTitle(nuint window)
    {
        var property = XInternAtom(display, "_NET_WM_NAME", 1);
        var utf8 = XInternAtom(display, "UTF8_STRING", 1);
        if (property != 0 && utf8 != 0
            && ReadProperty(window, property, utf8, 8, (data, size) =>
                Marshal.PtrToStringUTF8(data, size) ?? "") is { Length: > 0 } title) return title;
        var legacy = XInternAtom(display, "WM_NAME", 1);
        return legacy == 0 ? "" : ReadProperty(window, legacy, 31, 8, (data, size) =>
        {
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            return Encoding.Latin1.GetString(bytes);
        }) ?? "";
    }

    private nuint[] ReadWords(nuint window, string name, nuint type)
    {
        var property = XInternAtom(display, name, 1);
        return property == 0 ? [] : ReadProperty(window, property, type, 32, CopyWords) ?? [];
    }

    private T? ReadProperty<T>(nuint window, nuint property, nuint type, int format,
        Func<nint, int, T> read) where T : class
    {
        var result = XGetWindowProperty(display, window, property, 0, 4096, 0, type,
            out var actualType, out var actualFormat, out var count, out _, out var data);
        try
        {
            return result == 0 && data != nint.Zero && actualType == type && actualFormat == format
                ? read(data, checked((int)count)) : null;
        }
        finally
        {
            if (data != nint.Zero) XFree(data);
        }
    }

    private nuint[] RootChildren()
    {
        var result = XQueryTree(display, root, out _, out _, out var children, out var count);
        try
        {
            return result == 0 || children == nint.Zero ? [] : CopyWords(children, checked((int)count));
        }
        finally
        {
            if (children != nint.Zero) XFree(children);
        }
    }

    private static nuint[] CopyWords(nint data, int count)
    {
        var result = new nuint[count];
        for (var i = 0; i < count; i++) result[i] = (nuint)Marshal.ReadIntPtr(data, i * nint.Size);
        return result;
    }

    public void Dispose() => WithErrorHandler(() => XCloseDisplay(display));

    [StructLayout(LayoutKind.Sequential)]
    private struct XAttributes
    {
        internal int X, Y, Width, Height, Border, Depth;
        internal nint Visual;
        internal nuint Root;
        internal int Class, BitGravity, WindowGravity, BackingStore;
        internal nuint BackingPlanes, BackingPixel;
        internal int SaveUnder;
        internal nuint Colormap;
        internal int MapInstalled, MapState;
        internal nint AllEventMasks, YourEventMask, DoNotPropagateMask;
        internal int OverrideRedirect;
        internal nint Screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XVisual
    {
        internal nint Extension;
        internal nuint Id;
        internal int Class;
        internal nuint RedMask, GreenMask, BlueMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImage
    {
        internal int Width, Height, Offset, Format;
        internal nint Data;
        internal int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, Stride, BitsPerPixel;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ErrorHandler(nint display, nint error);

    [DllImport(X11)] private static extern nint XOpenDisplay(nint name);
    [DllImport(X11)] private static extern int XCloseDisplay(nint display);
    [DllImport(X11)] private static extern nint XSetErrorHandler(nint handler);
    [DllImport(X11)] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport(X11)] private static extern nuint XInternAtom(nint display, string name, int onlyIfExists);
    [DllImport(X11)] private static extern int XGetWindowAttributes(nint display, nuint window, out XAttributes attributes);
    [DllImport(X11)] private static extern int XGetWindowProperty(nint display, nuint window, nuint property,
        nint offset, nint length, int delete, nuint type, out nuint actualType, out int actualFormat,
        out nuint count, out nuint remaining, out nint data);
    [DllImport(X11)] private static extern int XQueryTree(nint display, nuint window, out nuint root,
        out nuint parent, out nint children, out uint count);
    [DllImport(X11)] private static extern int XGetInputFocus(nint display, out nuint focus, out int revertTo);
    [DllImport(X11)] private static extern int XQueryKeymap(nint display, [Out] byte[] keys);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(nint display, nuint symbol);
    [DllImport(X11)] private static extern int XSendEvent(nint display, nuint window, int propagate,
        nint mask, nint[] message);
    [DllImport(X11)] private static extern int XFlush(nint display);
    [DllImport(X11)] private static extern int XSync(nint display, int discard);
    [DllImport(X11)] private static extern int XFree(nint data);
    [DllImport(X11)] private static extern int XFreePixmap(nint display, nuint pixmap);
    [DllImport(X11)] private static extern nint XGetImage(nint display, nuint drawable, int x, int y,
        uint width, uint height, nuint planes, int format);
    [DllImport(X11)] private static extern int XDestroyImage(nint image);
    [DllImport(Composite)] private static extern int XCompositeQueryVersion(nint display, out int major, out int minor);
    [DllImport(Composite)] private static extern void XCompositeRedirectWindow(nint display, nuint window, int update);
    [DllImport(Composite)] private static extern void XCompositeUnredirectWindow(nint display, nuint window, int update);
    [DllImport(Composite)] private static extern nuint XCompositeNameWindowPixmap(nint display, nuint window);
}
