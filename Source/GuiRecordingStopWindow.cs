#nullable enable

using Gtk;
using System.Diagnostics;
using Action = System.Action;

namespace BioGTK
{
    internal sealed class GuiRecordingStopWindow : Window
    {
        private readonly CancellationTokenSource stop = new();
        private Action? restoreRecorder;
        private bool pressHeld;
        private volatile GuiAutomation.StopPress? pointerPress;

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
        internal GuiAutomation.StopPress? PointerPress => pointerPress;

        [GLib.ConnectBefore]
        private void StopPressed(object sender, ButtonPressEventArgs args)
        {
            if (args.Event.Button != 1)
                return;

            pressHeld = true;
            pointerPress = ReadStopPress(Stopwatch.GetTimestamp());
            stop.Cancel();
        }

        private GuiAutomation.StopPress ReadStopPress(long timestamp)
        {
            if (OperatingSystem.IsWindows() && WindowsGuiElements.GetPhysicalWindowBounds(Window.Handle) is { } native)
                return new GuiAutomation.StopPress(timestamp, native.X, native.Y, native.Width, native.Height, 1);

            Window.GetOrigin(out int x, out int y);
            var size = Allocation;
            int scale = ScaleFactor;
            if (OperatingSystem.IsMacOS() && Gdk.Display.Default?.PrimaryMonitor is { } primary)
                return FromQuartzBounds(timestamp, new Gdk.Rectangle(x, y, size.Width, size.Height), primary.Geometry);

            if (OperatingSystem.IsWindows())
            {
                // Convert the GDK coordinates if Windows cannot report the physical window bounds.
                var origin = WindowsGuiElements.GetVirtualScreenOrigin();
                return new GuiAutomation.StopPress(timestamp, x * scale + origin.X, y * scale + origin.Y,
                    size.Width * scale, size.Height * scale, 1);
            }

            return new GuiAutomation.StopPress(timestamp, x, y, size.Width, size.Height, scale);
        }

        // GDK's root covers every display. Quartz mouse events use points relative to the primary display.
        internal static GuiAutomation.StopPress FromQuartzBounds(long timestamp, Gdk.Rectangle bounds, Gdk.Rectangle primary) =>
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
    }
}
