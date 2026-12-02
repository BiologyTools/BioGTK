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

            var button = new Button("Stop GUI recording") { TooltipText = "Stop recording (F12)" };
            button.ButtonPressEvent += StopPressed;
            button.ButtonReleaseEvent += StopReleased;
            button.GrabBrokenEvent += (_, _) => EndPress();
            button.Clicked += (_, _) => stop.Cancel();
            DeleteEvent += (_, args) => { args.RetVal = true; stop.Cancel(); };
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
            long timestamp = Stopwatch.GetTimestamp();
            Window.GetOrigin(out int x, out int y);
            var size = Allocation;
            int width = size.Width;
            int height = size.Height;
            int scale = ScaleFactor;
            if (OperatingSystem.IsWindows())
            {
                // GDK uses the virtual desktop origin and logical units for its Windows event coordinates.
                var origin = WindowsGuiElements.GetVirtualScreenOrigin();
                x = x * scale + origin.X;
                y = y * scale + origin.Y;
                width *= scale;
                height *= scale;
                scale = 1;
            }
            pointerPress = new GuiAutomation.StopPress(timestamp, x, y, width, height, scale);
            stop.Cancel();
        }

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
