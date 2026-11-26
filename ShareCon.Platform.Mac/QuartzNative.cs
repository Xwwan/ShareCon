using System.Runtime.InteropServices;

namespace ShareCon.Platform.Mac;

internal static class QuartzNative
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    internal const uint SessionEventTap = 1;
    internal const uint TapDisabledByTimeout = 0xFFFFFFFE;
    internal const uint TapDisabledByUserInput = 0xFFFFFFFF;
    internal const uint MouseButtonNumber = 3;
    internal const uint MouseDeltaX = 4;
    internal const uint MouseDeltaY = 5;
    internal const uint KeyboardKeycode = 9;
    internal const uint ScrollFixedDeltaY = 93;
    internal const uint ScrollFixedDeltaX = 94;
    internal const uint SourceUserData = 42;
    internal const int Utf8Encoding = 0x08000100;

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Point(double x, double y)
    {
        public readonly double X = x;
        public readonly double Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Size(double width, double height)
    {
        public readonly double Width = width;
        public readonly double Height = height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Rect(Point origin, Size size)
    {
        public readonly Point Origin = origin;
        public readonly Size Size = size;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr TapCallback(IntPtr proxy, uint type, IntPtr eventRef, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options,
        ulong eventsOfInterest, TapCallback callback, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    internal static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);

    [DllImport(CoreGraphics)]
    internal static extern long CGEventGetIntegerValueField(IntPtr eventRef, uint field);

    [DllImport(CoreGraphics)]
    internal static extern double CGEventGetDoubleValueField(IntPtr eventRef, uint field);

    [DllImport(CoreGraphics)]
    internal static extern Point CGEventGetLocation(IntPtr eventRef);

    [DllImport(CoreGraphics)]
    internal static extern int CGWarpMouseCursorPosition(Point position);

    [DllImport(CoreGraphics)]
    internal static extern ulong CGEventGetFlags(IntPtr eventRef);

    [DllImport(CoreGraphics)]
    internal static extern void CGEventSetFlags(IntPtr eventRef, ulong flags);

    [DllImport(CoreGraphics)]
    internal static extern void CGEventSetIntegerValueField(IntPtr eventRef, uint field, long value);

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, Point position, uint mouseButton);

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort key,
        [MarshalAs(UnmanagedType.I1)] bool keyDown);

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units,
        uint wheelCount, int wheel1, int wheel2, int wheel3);

    [DllImport(CoreGraphics)]
    internal static extern void CGEventPost(uint tap, IntPtr eventRef);

    [DllImport(CoreGraphics)]
    internal static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CGPreflightListenEventAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CGRequestListenEventAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CGPreflightPostEventAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool CGRequestPostEventAccess();

    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool AXIsProcessTrusted();

    [DllImport(CoreGraphics)]
    internal static extern int CGGetActiveDisplayList(uint maxDisplays,
        [Out] uint[] activeDisplays, out uint displayCount);

    [DllImport(CoreGraphics)]
    internal static extern Rect CGDisplayBounds(uint display);

    [DllImport(CoreGraphics)]
    internal static extern nuint CGDisplayPixelsWide(uint display);

    [DllImport(CoreGraphics)]
    internal static extern nuint CGDisplayPixelsHigh(uint display);

    [DllImport(CoreFoundation)]
    internal static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);

    [DllImport(CoreFoundation)]
    internal static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundation)]
    internal static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundation)]
    internal static extern void CFRunLoopRemoveSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundation)]
    internal static extern void CFRunLoopRun();

    [DllImport(CoreFoundation)]
    internal static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport(CoreFoundation)]
    internal static extern IntPtr CFStringCreateWithCString(IntPtr allocator,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);

    [DllImport(CoreFoundation)]
    internal static extern void CFRelease(IntPtr value);
}
