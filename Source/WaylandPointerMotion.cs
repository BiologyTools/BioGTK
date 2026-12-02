#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BioGTK
{
    internal sealed class WaylandPointerMotion : IDisposable
    {
        private const string Libinput = "libinput.so.10";
        private const string Libc = "libc.so.6";
        private const int DeviceAdded = 1;
        private const int KeyboardKey = 300;
        private const int PointerMotion = 400;
        private const int PointerButton = 402;
        private const int PointerScrollWheel = 404;
        private const int PointerScrollFinger = 405;
        private const int PointerScrollContinuous = 406;
        private const int FirstButtonCode = 0x110;
        private const int LastButtonCode = 0x117;

        internal readonly record struct EventTime(long Timestamp, long Sequence);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int OpenDevice(nint path, int flags, nint userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CloseDevice(int descriptor, nint userData);

        private static readonly OpenDevice openDevice = (path, flags, _) =>
        {
            int descriptor = open(path, flags);
            return descriptor >= 0 ? descriptor : -Marshal.GetLastPInvokeError();
        };

        private static readonly CloseDevice closeDevice = (descriptor, _) => close(descriptor);

        private nint deviceInterface;
        private nint context;
        private long sequence;
        private double remainderX;
        private double remainderY;
        private readonly Dictionary<(GuiInputKind Kind, int Detail), Queue<EventTime>> actionTimes = new();

        internal List<(GuiInput Input, EventTime Time)> Samples { get; } = new();
        internal bool IsHealthy { get; private set; }
        internal EventTime? LastLeftButtonPress { get; private set; }

        private WaylandPointerMotion()
        {
            deviceInterface = Marshal.AllocHGlobal(2 * IntPtr.Size);
            Marshal.WriteIntPtr(deviceInterface, Marshal.GetFunctionPointerForDelegate(openDevice));
            Marshal.WriteIntPtr(deviceInterface, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(closeDevice));
        }

        internal static WaylandPointerMotion? TryOpen()
        {
            // Validate libc before libinput can invoke the managed device callbacks.
            if (!NativeLibrary.TryLoad(Libc, out nint libc))
                return null;
            NativeLibrary.Free(libc);

            var motion = new WaylandPointerMotion();
            try
            {
                nint udev = udev_new();
                if (udev == 0)
                    return null;

                try
                {
                    motion.context = libinput_udev_create_context(motion.deviceInterface, 0, udev);
                    if (motion.context == 0)
                        return null;

                    string? seat = Environment.GetEnvironmentVariable("XDG_SEAT");
                    if (libinput_udev_assign_seat(motion.context, string.IsNullOrEmpty(seat) ? "seat0" : seat) != 0)
                        return null;

                    motion.IsHealthy = true;
                    return motion;
                }
                finally
                {
                    udev_unref(udev);
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
            finally
            {
                if (!motion.IsHealthy)
                    motion.Dispose();
            }
        }

        // SharpHook supplies accelerated deltas, but its Wayland simulator posts raw relative input.
        // Use the same event clock for adjacent clicks, keys, and scrolls, even in a batch of input.
        internal void Read(long startedAt, long stoppedAt)
        {
            if (!IsHealthy)
                return;

            try
            {
                if (libinput_dispatch(context) != 0)
                {
                    IsHealthy = false;
                    return;
                }

                nint inputEvent;
                while ((inputEvent = libinput_get_event(context)) != 0)
                {
                    try
                    {
                        ReadEvent(inputEvent, startedAt, stoppedAt);
                    }
                    finally
                    {
                        libinput_event_destroy(inputEvent);
                    }
                }
            }
            catch (EntryPointNotFoundException)
            {
                IsHealthy = false;
            }
        }

        private void ReadEvent(nint inputEvent, long startedAt, long stoppedAt)
        {
            int type = libinput_event_get_type(inputEvent);
            if (type == DeviceAdded)
            {
                // Match the input hook's tap settings so touchpad button events line up.
                nint device = libinput_event_get_device(inputEvent);
                if (libinput_device_config_tap_get_finger_count(device) > 0)
                    libinput_device_config_tap_set_enabled(device, 1);
                return;
            }

            if (type == KeyboardKey)
            {
                nint keyboard = libinput_event_get_keyboard_event(inputEvent);
                var time = GetEventTime(libinput_event_keyboard_get_time_usec(keyboard));
                if (time.Timestamp >= startedAt && time.Timestamp < stoppedAt)
                {
                    var kind = libinput_event_keyboard_get_key_state(keyboard) == 1 ? GuiInputKind.KeyDown : GuiInputKind.KeyUp;
                    AddActionTime(kind, (int)libinput_event_keyboard_get_key(keyboard), time);
                }
                return;
            }

            if (type is not (PointerMotion or PointerButton or PointerScrollWheel or PointerScrollFinger or PointerScrollContinuous))
                return;

            nint pointer = libinput_event_get_pointer_event(inputEvent);
            var pointerTime = GetEventTime(libinput_event_pointer_get_time_usec(pointer));
            if (pointerTime.Timestamp < startedAt || pointerTime.Timestamp >= stoppedAt)
                return;

            if (type == PointerMotion)
            {
                short x = ToDeviceDelta(libinput_event_pointer_get_dx_unaccelerated(pointer), ref remainderX);
                short y = ToDeviceDelta(libinput_event_pointer_get_dy_unaccelerated(pointer), ref remainderY);
                if (x != 0 || y != 0)
                    Samples.Add((new GuiInput(GuiInputKind.MoveRelative, 0, x, y, HasPointerPosition: false), pointerTime));
            }
            else if (type == PointerButton)
            {
                int button = (int)libinput_event_pointer_get_button(pointer);
                if (button is >= FirstButtonCode and <= LastButtonCode)
                {
                    var kind = libinput_event_pointer_get_button_state(pointer) == 1 ? GuiInputKind.MouseDown : GuiInputKind.MouseUp;
                    AddActionTime(kind, button - FirstButtonCode + 1, pointerTime);
                    if (button == FirstButtonCode && kind == GuiInputKind.MouseDown)
                        LastLeftButtonPress = pointerTime;
                }
            }
            else
            {
                for (int axis = 0; axis <= 1; axis++)
                {
                    if (libinput_event_pointer_has_axis(pointer, axis) == 0)
                        continue;
                    double amount = type == PointerScrollWheel
                        ? libinput_event_pointer_get_scroll_value_v120(pointer, axis)
                        : libinput_event_pointer_get_scroll_value(pointer, axis);
                    if (amount != 0)
                        AddActionTime(GuiInputKind.Wheel, axis, pointerTime);
                }
            }
        }

        private EventTime GetEventTime(ulong microseconds)
        {
            // Linux Stopwatch and libinput both use CLOCK_MONOTONIC.
            long timestamp = (long)(microseconds / 1_000_000) * Stopwatch.Frequency +
                (long)(microseconds % 1_000_000) * Stopwatch.Frequency / 1_000_000;
            return new EventTime(timestamp, sequence++);
        }

        private void AddActionTime(GuiInputKind kind, int detail, EventTime time)
        {
            if (!actionTimes.TryGetValue((kind, detail), out var times))
                actionTimes.Add((kind, detail), times = new Queue<EventTime>());
            times.Enqueue(time);
        }

        internal EventTime? TakeActionTime(GuiInputKind kind, int detail, long observedAt)
        {
            if (!IsHealthy || !actionTimes.TryGetValue((kind, detail), out var times))
                return null;

            // Ignore unmatched events that are too old to be the current hook event.
            while (times.TryPeek(out var time) && time.Timestamp <= observedAt)
            {
                times.Dequeue();
                if (Stopwatch.GetElapsedTime(time.Timestamp, observedAt) <= TimeSpan.FromMilliseconds(500))
                    return time;
            }
            return null;
        }

        private static short ToDeviceDelta(double delta, ref double remainder)
        {
            double exact = delta + remainder;
            double whole = Math.Round(exact);
            remainder = exact - whole;
            return (short)Math.Clamp(whole, short.MinValue, short.MaxValue);
        }

        public void Dispose()
        {
            if (context != 0)
                context = libinput_unref(context);
            Marshal.FreeHGlobal(deviceInterface);
            deviceInterface = 0;
            IsHealthy = false;
        }

        [DllImport(Libc, SetLastError = true)]
        private static extern int open(nint path, int flags);

        [DllImport(Libc)]
        private static extern int close(int descriptor);

        [DllImport("libudev.so.1")]
        private static extern nint udev_new();

        [DllImport("libudev.so.1")]
        private static extern nint udev_unref(nint udev);

        [DllImport(Libinput)]
        private static extern nint libinput_udev_create_context(nint deviceInterface, nint userData, nint udev);

        [DllImport(Libinput)]
        private static extern int libinput_udev_assign_seat(nint context, [MarshalAs(UnmanagedType.LPUTF8Str)] string seat);

        [DllImport(Libinput)]
        private static extern nint libinput_unref(nint context);

        [DllImport(Libinput)]
        private static extern int libinput_dispatch(nint context);

        [DllImport(Libinput)]
        private static extern nint libinput_get_event(nint context);

        [DllImport(Libinput)]
        private static extern void libinput_event_destroy(nint inputEvent);

        [DllImport(Libinput)]
        private static extern int libinput_event_get_type(nint inputEvent);

        [DllImport(Libinput)]
        private static extern nint libinput_event_get_device(nint inputEvent);

        [DllImport(Libinput)]
        private static extern int libinput_device_config_tap_get_finger_count(nint device);

        [DllImport(Libinput)]
        private static extern int libinput_device_config_tap_set_enabled(nint device, int state);

        [DllImport(Libinput)]
        private static extern nint libinput_event_get_keyboard_event(nint inputEvent);

        [DllImport(Libinput)]
        private static extern ulong libinput_event_keyboard_get_time_usec(nint keyboard);

        [DllImport(Libinput)]
        private static extern uint libinput_event_keyboard_get_key(nint keyboard);

        [DllImport(Libinput)]
        private static extern int libinput_event_keyboard_get_key_state(nint keyboard);

        [DllImport(Libinput)]
        private static extern nint libinput_event_get_pointer_event(nint inputEvent);

        [DllImport(Libinput)]
        private static extern ulong libinput_event_pointer_get_time_usec(nint pointer);

        [DllImport(Libinput)]
        private static extern double libinput_event_pointer_get_dx_unaccelerated(nint pointer);

        [DllImport(Libinput)]
        private static extern double libinput_event_pointer_get_dy_unaccelerated(nint pointer);

        [DllImport(Libinput)]
        private static extern uint libinput_event_pointer_get_button(nint pointer);

        [DllImport(Libinput)]
        private static extern int libinput_event_pointer_get_button_state(nint pointer);

        [DllImport(Libinput)]
        private static extern int libinput_event_pointer_has_axis(nint pointer, int axis);

        [DllImport(Libinput)]
        private static extern double libinput_event_pointer_get_scroll_value(nint pointer, int axis);

        [DllImport(Libinput)]
        private static extern double libinput_event_pointer_get_scroll_value_v120(nint pointer, int axis);
    }
}
