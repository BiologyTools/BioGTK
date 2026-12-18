using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace BioGTK;

internal static class MacImageJStartup
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint ApplicationDefinedEvent = 15;
    private static bool initialized;

    // GTK dispatches Cocoa events itself, so NSApplication.isRunning can be false
    // even while GTK is responsive. AWT interprets that as permission to start
    // its own AppKit loop. Initialize AWT inside a short, explicit AppKit loop
    // so it recognizes the existing application and returns control to GTK.
    internal static void Initialize()
    {
        if (initialized)
            return;
        nint app = SendPointer(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        if (SendBool(app, sel_registerName("isRunning")) != 0)
        {
            Console.WriteLine("AppKit is running before ImageJ toolkit initialization.");
            return;
        }
        nint runLoop = CFRunLoopGetMain();
        nint mode = CFStringCreateWithCString(0, "kCFRunLoopDefaultMode", 0x08000100);
        Task? initialize = null;
        var elapsed = Stopwatch.StartNew();
        TimerCallback callback = (timer, _) =>
        {
            if (initialize == null)
            {
                Console.WriteLine("Initializing the ImageJ toolkit inside AppKit.");
                initialize = Task.Run(() => java.awt.Toolkit.getDefaultToolkit());
                return;
            }
            if (!initialize.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(30))
                return;

            CFRunLoopTimerInvalidate(timer);
            Console.WriteLine($"ImageJ toolkit initialization completed: {initialize.IsCompleted}.");
            SendVoidWithArgument(app, sel_registerName("stop:"), 0);
            // A native event wakes NSApplication after stop: has been requested.
            nint wake = CreateEvent(objc_getClass("NSEvent"), sel_registerName(
                "otherEventWithType:location:modifierFlags:timestamp:windowNumber:context:subtype:data1:data2:"),
                ApplicationDefinedEvent, default, 0, 0, 0, 0, 0, 0, 0);
            PostEvent(app, sel_registerName("postEvent:atStart:"), wake, 1);
        };

        nint timer = CFRunLoopTimerCreate(0, CFAbsoluteTimeGetCurrent(), 0.02, 0, 0, callback, 0);
        try
        {
            CFRunLoopAddTimer(runLoop, timer, mode);
            Console.WriteLine("Starting AppKit for ImageJ toolkit initialization.");
            SendVoid(app, sel_registerName("run"));
            Console.WriteLine("AppKit returned control to GTK.");
        }
        finally
        {
            CFRunLoopTimerInvalidate(timer);
            CFRelease(timer);
            CFRelease(mode);
            GC.KeepAlive(callback);
        }

        if (initialize?.IsCompleted != true)
            throw new TimeoutException("The embedded ImageJ toolkit could not attach to AppKit.");
        initialize.GetAwaiter().GetResult();
        initialized = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CocoaPoint { public double X, Y; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TimerCallback(nint timer, nint context);

    [DllImport(ObjectiveC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjectiveC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")] private static extern nint SendPointer(nint receiver, nint selector);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")] private static extern byte SendBool(nint receiver, nint selector);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")] private static extern void SendVoid(nint receiver, nint selector);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")] private static extern void SendVoidWithArgument(nint receiver, nint selector, nint value);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")] private static extern void PostEvent(nint receiver, nint selector, nint ev, byte atStart);
    [DllImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static extern nint CreateEvent(nint receiver, nint selector, nuint type, CocoaPoint location,
        nuint modifiers, double timestamp, nint windowNumber, nint context, short subtype, nint data1, nint data2);

    [DllImport(CoreFoundation)] private static extern nint CFRunLoopGetMain();
    [DllImport(CoreFoundation)] private static extern double CFAbsoluteTimeGetCurrent();
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] private static extern nint CFRunLoopTimerCreate(nint allocator, double fireDate, double interval,
        nuint flags, nint order, TimerCallback callback, nint context);
    [DllImport(CoreFoundation)] private static extern void CFRunLoopAddTimer(nint runLoop, nint timer, nint mode);
    [DllImport(CoreFoundation)] private static extern void CFRunLoopTimerInvalidate(nint timer);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
