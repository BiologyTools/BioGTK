using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

internal static class StartupHook
{
    public static void Initialize()
    {
        var gtk = Assembly.Load("GtkSharp").GetType("Gtk.Application", true)!;
        gtk.GetMethod("Init", Type.EmptyTypes)!.Invoke(null, null);
        new Thread(Probe).Start();
        gtk.GetMethod("Run", Type.EmptyTypes)!.Invoke(null, null);
    }

    private static void Probe()
    {
        try
        {
            if (!AppContext.TryGetSwitch("BioLib.EnableMacOSImageJDialogs", out bool enabled) || !enabled)
                throw new InvalidOperationException("The installed app did not enable the IKVM dialog runtime.");

            var bioLib = Assembly.Load("BioLib");
            var controller = bioLib.GetType("BioLib.Fiji", true)!;
            controller.GetMethod("InitializeCommandMetadata")!.Invoke(null, null);
            var bioGtk = Assembly.Load("BioGTK");
            VerifyGuiAutomationBridge(bioGtk);
            var commands = bioGtk.GetType("BioGTK.ImageJCommands", true)!;
            var run = commands.GetMethod("RunAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var java = Assembly.Load("IKVM.Java");
            var fiji = Assembly.Load("fiji");
            RunCommand(controller, run, fiji, java, "Gamma...", "Gamma", 64);
            RunCommand(controller, run, fiji, java, "Gaussian Blur...", "Gaussian Blur", 5);
            Environment.Exit(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            var inner = error.InnerException ?? error;
            inner.GetType().GetMethod("printStackTrace", Type.EmptyTypes)?.Invoke(inner, null);
            Environment.Exit(1);
        }
    }

    private static void VerifyGuiAutomationBridge(Assembly bioGtk)
    {
        var automation = bioGtk.GetType("BioGTK.GuiAutomation");
        if (automation == null)
            return;

        var packagedLibrary = Path.Combine(AppContext.BaseDirectory, "libuiohook.dylib");
        var library = NativeLibrary.Load(packagedLibrary);
        try
        {
            var providerType = Assembly.Load("SharpHook").GetType("SharpHook.Providers.UioHookProvider", true)!;
            var provider = providerType.GetProperty("Instance")!.GetValue(null)!;
            var features = (Enum)providerType.GetMethod("GetOptionalFeatureSupport")!.Invoke(provider, null)!;
            var required = (Enum)Enum.Parse(features.GetType(), "AbsoluteMouseMovement, AbsoluteMouseButtonCoordinates");
            if (!features.HasFlag(required))
                throw new InvalidOperationException($"The packaged macOS input hook reported unexpected capabilities: {features}.");

            Console.WriteLine("The packaged macOS GUI input hook loaded and reported absolute pointer support.");
            bool trusted = (bool)providerType.GetMethod("IsAxApiEnabled")!.Invoke(provider, new object[] { false })!;
            Console.WriteLine($"Accessibility access for the packaged app: {(trusted ? "granted" : "unavailable")}.");
            var record = automation.GetMethod("RecordAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            if (trusted && record?.GetParameters().Length == 4)
                VerifyGuiCapture(automation, record);
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    private static void VerifyGuiCapture(Type automation, MethodInfo record)
    {
        bool canPost = CGPreflightPostEventAccess();
        var nativeMove = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? expectedMove = null;
        EventHandler onLog = (_, args) =>
        {
            string? expected = Volatile.Read(ref expectedMove);
            if (expected == null)
                return;
            object? entry = args.GetType().GetProperty("LogEntry")?.GetValue(args);
            var text = entry?.GetType().GetProperty("FullText")?.GetValue(entry) as string;
            if (text?.Contains("dispatch_mouse_move", StringComparison.Ordinal) == true && text.Contains(expected, StringComparison.Ordinal))
                nativeMove.TrySetResult();
        };
        using var logger = canPost ? ObserveNativeInput(onLog) : null;
        var instance = Activator.CreateInstance(automation)!;
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = (Task)record.Invoke(instance, new object?[] { stop.Token, null, false, ready })!;
        nint pointer = 0;
        var marker = new Point();
        try
        {
            var first = Task.WhenAny(ready.Task, capture).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (first == capture)
            {
                capture.GetAwaiter().GetResult();
                throw new InvalidOperationException("The macOS GUI recorder stopped before its input hook became ready.");
            }
            if (capture.IsCompleted)
                throw new InvalidOperationException("The macOS GUI recorder stopped immediately after startup.");

            if (canPost)
            {
                pointer = CGEventCreate(0);
                if (pointer == 0)
                    throw new InvalidOperationException("Could not read the Quartz pointer position.");
                Point position = CGEventGetLocation(pointer);
                marker = new Point { X = Math.Truncate(position.X), Y = Math.Truncate(position.Y) };
                // The native hook marks software-posted Quartz input as simulated.
                Volatile.Write(ref expectedMove, $"Mouse moved to {unchecked((uint)(int)marker.X)}, {unchecked((uint)(int)marker.Y)}.");
                PostMove(new Point { X = marker.X + (marker.X > 5 ? -3 : 3), Y = marker.Y });
                Thread.Sleep(100);
                PostMove(marker);
                nativeMove.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            Thread.Sleep(500);
            if (capture.IsCompleted)
            {
                capture.GetAwaiter().GetResult();
                throw new InvalidOperationException("The macOS GUI recorder stopped without a stop request.");
            }
        }
        finally
        {
            stop.Cancel();
            if (pointer != 0)
                CFRelease(pointer);
        }

        capture.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        var result = capture.GetType().GetProperty("Result")!.GetValue(capture)!;
        var events = (IEnumerable)result.GetType().GetProperty("Events")!.GetValue(result)!;
        if (canPost)
        {
            bool recordedSyntheticMove = events.Cast<object>().Any(input =>
            {
                var type = input.GetType();
                return type.GetProperty("Kind")!.GetValue(input)?.ToString() == "Move" &&
                    Convert.ToInt32(type.GetProperty("X")!.GetValue(input)) == (int)marker.X &&
                    Convert.ToInt32(type.GetProperty("Y")!.GetValue(input)) == (int)marker.Y;
            });
            if (recordedSyntheticMove)
                throw new InvalidOperationException("The packaged macOS recorder included a simulated Quartz movement in the recording.");
            Console.WriteLine("The packaged GUI input hook received Quartz pointer input, filtered simulated movement, and stopped on request.");
        }
        else
            Console.WriteLine("The packaged GUI recorder started and stopped. Quartz event posting is unavailable to this runner.");
    }

    private static IDisposable ObserveNativeInput(EventHandler onLog)
    {
        var type = Assembly.Load("SharpHook").GetType("SharpHook.Logging.LogSource", true)!;
        var register = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == "RegisterOrGet" && method.GetParameters().Length == 1);
        var debug = Enum.Parse(register.GetParameters()[0].ParameterType, "Debug");
        var source = register.Invoke(null, new[] { debug })!;
        var messages = type.GetEvent("MessageLogged")!;
        var handler = Delegate.CreateDelegate(messages.EventHandlerType!, onLog.Target, onLog.Method);
        messages.AddEventHandler(source, handler);
        return (IDisposable)source;
    }

    private static void PostMove(Point point)
    {
        const uint mouseMoved = 5;
        const uint sessionTap = 1;
        nint movement = CGEventCreateMouseEvent(0, mouseMoved, point, 0);
        if (movement == 0)
            throw new InvalidOperationException("Could not create Quartz test movement.");
        try { CGEventPost(sessionTap, movement); }
        finally { CFRelease(movement); }
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public double X;
        public double Y;
    }

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CGPreflightPostEventAccess();
    [DllImport(CoreGraphics)]
    private static extern nint CGEventCreate(nint source);
    [DllImport(CoreGraphics)]
    private static extern Point CGEventGetLocation(nint input);
    [DllImport(CoreGraphics)]
    private static extern nint CGEventCreateMouseEvent(nint source, uint type, Point position, uint button);
    [DllImport(CoreGraphics)]
    private static extern void CGEventPost(uint location, nint input);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint reference);

    private static void RunCommand(Type controller, MethodInfo run, Assembly fiji, Assembly java,
        string command, string title, int expectedPixel)
    {
        var processorType = fiji.GetType("ij.process.ByteProcessor", true)!;
        var processor = Activator.CreateInstance(processorType, 9, 9)!;
        processorType.GetMethod("putPixel", new[] { typeof(int), typeof(int), typeof(int) })!
            .Invoke(processor, new object[] { 4, 4, 128 });
        var imageType = fiji.GetType("ij.ImagePlus", true)!;
        var image = Activator.CreateInstance(imageType, "Installer dialog verification", processor)!;
        var convert = controller.GetMethod("GetBioImage")!;
        var volume = Activator.CreateInstance(convert.GetParameters()[1].ParameterType)!;
        var source = convert.Invoke(null, new[] { image, volume, 1.0, 1.0, 1.0 })!;

        var configure = new Thread(() => AcceptDialog(fiji, java, title)) { IsBackground = true };
        configure.Start();
        var task = (Task)run.Invoke(null, new[] { source, $"run(\"{command}\");", false, false, false, false, "" })!;
        task.GetAwaiter().GetResult();
        if (!configure.Join(TimeSpan.FromSeconds(20)))
            throw new TimeoutException($"The {title} dialog did not complete.");

        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var getPixel = result.GetType().GetMethod("GetValue",
            new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) })!;
        int pixel = Convert.ToInt32(getPixel.Invoke(result, new object[] { 0, 0, 0, 4, 4 }));
        if (pixel != expectedPixel)
            throw new InvalidOperationException($"{title} produced {pixel}, expected {expectedPixel}.");
        Console.WriteLine($"{title} passed through BioGTK.ImageJCommands; center pixel changed from 128 to {pixel}.");
    }

    private static void AcceptDialog(Assembly fiji, Assembly java, string title)
    {
        try
        {
            var window = java.GetType("java.awt.Window", true)!;
            var dialogType = fiji.GetType("ij.gui.GenericDialog", true)!;
            var getWindows = window.GetMethod("getWindows", Type.EmptyTypes)!;
            var actionEventType = java.GetType("java.awt.event.ActionEvent", true)!;
            for (int attempt = 0; attempt < 300; attempt++)
            {
                foreach (object dialog in (Array)getWindows.Invoke(null, null)!)
                {
                    if (!dialogType.IsInstanceOfType(dialog) ||
                        !Equals(dialogType.GetMethod("isShowing")!.Invoke(dialog, null), true) ||
                        dialogType.GetMethod("getTitle")!.Invoke(dialog, null) is not string actualTitle ||
                        actualTitle.TrimEnd('.', '…') != title)
                        continue;

                    Console.WriteLine($"{title} ImageJ dialog opened with GTK running.");
                    var fields = dialogType.GetMethod("getNumericFields")!.Invoke(dialog, null)!;
                    var field = fields.GetType().GetMethod("elementAt")!.Invoke(fields, new object[] { 0 })!;
                    field.GetType().GetMethod("setText")!.Invoke(field, new object[] { "2" });
                    var buttons = (Array)dialogType.GetMethod("getButtons")!.Invoke(dialog, null)!;
                    object action = Activator.CreateInstance(actionEventType, buttons.GetValue(0), 1001, "OK")!;
                    dialogType.GetMethod("actionPerformed", new[] { actionEventType })!.Invoke(dialog, new[] { action });
                    return;
                }
                Thread.Sleep(100);
            }
            throw new TimeoutException($"No visible {title} dialog was found.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.Exit(1);
        }
    }
}
