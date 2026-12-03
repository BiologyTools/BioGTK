#nullable enable

using Gtk;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Action = System.Action;
using StopPress = global::Automation.NET.GuiAutomation.StopPress;

namespace BioGTK
{
    internal sealed class GuiRecordingStopWindow : Window
    {
        private const uint ExtendedFrameBounds = 9;
        private const int VirtualScreenLeft = 76;
        private const int VirtualScreenTop = 77;

        private readonly CancellationTokenSource stop = new();
        private Action? restoreRecorder;
        private bool pressHeld;
        private volatile StopPress? pointerPress;

        internal GuiRecordingStopWindow() : base("GUI recording")
        {
            Decorated = false;
            Resizable = false;
            KeepAbove = true;
            AcceptFocus = false;
            FocusOnMap = false;
            SkipTaskbarHint = true;
            TypeHint = Gdk.WindowTypeHint.Utility;
            BorderWidth = 6;
            SetDefaultSize(148, 42);
            var monitor = Gdk.Display.Default?.PrimaryMonitor;
            if (monitor != null)
            {
                var area = monitor.Workarea;
                Move(area.X + Math.Max(0, area.Width - 172), area.Y + 12);
            }

            var button = new Button("Stop GUI recording") { TooltipText = $"Press {GuiRecorderControls.StopShortcut} to stop recording." };
            button.ButtonPressEvent += StopPressed;
            button.ButtonReleaseEvent += StopReleased;
            button.GrabBrokenEvent += (_, _) => EndPress();
            button.Clicked += (_, _) => stop.Cancel();
            DeleteEvent += (_, args) =>
            {
                args.RetVal = true;
                EndPress();
                stop.Cancel();
            };
            Add(button);
        }

        internal CancellationToken Token => stop.Token;
        internal StopPress? PointerPress => pointerPress;

        [GLib.ConnectBefore]
        private void StopPressed(object sender, ButtonPressEventArgs args)
        {
            if (args.Event.Button != 1)
                return;

            pressHeld = true;
            pointerPress = ReadStopPress(Stopwatch.GetTimestamp());
            stop.Cancel();
        }

        private StopPress ReadStopPress(long timestamp)
        {
            if (OperatingSystem.IsWindows() && ReadPhysicalWindowBounds(timestamp) is { } native)
                return native;

            Window.GetOrigin(out int x, out int y);
            var size = Allocation;
            int scale = ScaleFactor;
            if (OperatingSystem.IsMacOS() && Gdk.Display.Default?.PrimaryMonitor is { } primary)
                return FromQuartzBounds(timestamp, new Gdk.Rectangle(x, y, size.Width, size.Height), primary.Geometry);

            if (OperatingSystem.IsWindows())
            {
                // Convert the GDK coordinates if Windows cannot report the physical window bounds.
                return new StopPress(timestamp, x * scale + GetSystemMetrics(VirtualScreenLeft), y * scale + GetSystemMetrics(VirtualScreenTop),
                    size.Width * scale, size.Height * scale, 1);
            }

            return new StopPress(timestamp, x, y, size.Width, size.Height, scale);
        }

        private StopPress? ReadPhysicalWindowBounds(long timestamp)
        {
            nint handle = gdk_win32_window_get_handle(Window.Handle);
            if (handle == 0 || DwmGetWindowAttribute(handle, ExtendedFrameBounds, out var bounds, Marshal.SizeOf<WindowBounds>()) != 0 ||
                bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
                return null;

            return new StopPress(timestamp, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 1);
        }

        // GDK's root covers every display. Quartz mouse events use points relative to the primary display.
        internal static StopPress FromQuartzBounds(long timestamp, Gdk.Rectangle bounds, Gdk.Rectangle primary) =>
            new(timestamp, bounds.X - primary.X, bounds.Y - primary.Y, bounds.Width, bounds.Height, 1);

        [GLib.ConnectBefore]
        private void StopReleased(object sender, ButtonReleaseEventArgs args)
        {
            if (args.Event.Button == 1)
                EndPress();
        }

        internal void Finish(Action restore)
        {
            restoreRecorder = restore;
            FinishIfReleased();
        }

        private void EndPress()
        {
            pressHeld = false;
            if (restoreRecorder == null)
                return;

            // GTK can emit Clicked after the release signal returns.
            GLib.Idle.Add(() =>
            {
                FinishIfReleased();
                return false;
            });
        }

        private void FinishIfReleased()
        {
            if (pressHeld || restoreRecorder == null)
                return;

            var restore = restoreRecorder;
            restoreRecorder = null;
            Dispose();
            stop.Dispose();
            restore();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowBounds
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("libgdk-3-0.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern nint gdk_win32_window_get_handle(nint window);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(nint window, uint attribute, out WindowBounds bounds, int size);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
    }
}
