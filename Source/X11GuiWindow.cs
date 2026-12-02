#nullable enable

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BioGTK
{
    [SupportedOSPlatform("linux")]
    internal sealed record X11GuiWindow(uint WindowId, int ProcessId, string Title, int X, int Y)
    {
        private const string Xcb = "libxcb.so.1";
        private const uint Cardinal = 6;
        private const uint String = 31;
        private const uint WindowName = 39;

        internal static X11GuiWindow? FindAt(int x, int y)
        {
            if (x < short.MinValue || x > short.MaxValue || y < short.MinValue || y > short.MaxValue)
                return null;

            var display = xcb_connect(0, out int screen);
            if (display == 0)
                return null;
            try
            {
                if (xcb_connection_has_error(display) != 0)
                    return null;
                var screens = xcb_setup_roots_iterator(xcb_get_setup(display));
                for (int i = 0; i < screen && screens.Remaining > 0; i++)
                    xcb_screen_next(ref screens);
                if (screens.Remaining <= 0 || screens.Data == 0)
                    return null;

                uint root = unchecked((uint)Marshal.ReadInt32(screens.Data));
                uint pidAtom = FindAtom(display, "_NET_WM_PID");
                if (pidAtom == 0)
                    return null;

                // Follow mapped children under the point, including window-manager reparenting frames.
                uint window = root;
                for (int depth = 0; window != 0 && depth < 32; depth++)
                {
                    var request = xcb_translate_coordinates(display, root, window, (short)x, (short)y);
                    using var translation = new Reply(xcb_translate_coordinates_reply(display, request, 0));
                    if (translation.IsInvalid)
                        return null;
                    var coordinates = Marshal.PtrToStructure<Coordinates>(translation.DangerousGetHandle());
                    if (coordinates.SameScreen == 0)
                        return null;

                    if (window != root)
                    {
                        using var owner = GetProperty(display, window, pidAtom, Cardinal, 1);
                        int pid = !owner.IsInvalid && Marshal.ReadByte(owner.DangerousGetHandle(), 1) == 32 &&
                            xcb_get_property_value_length(owner) == sizeof(int)
                                ? Marshal.ReadInt32(xcb_get_property_value(owner))
                                : 0;
                        if (pid > 0)
                        {
                            var title = ReadTitle(display, window);
                            return new X11GuiWindow(window, pid, title, x - coordinates.X, y - coordinates.Y);
                        }
                    }

                    if (coordinates.Child == window)
                        return null;
                    window = coordinates.Child;
                }
                return null;
            }
            finally
            {
                xcb_disconnect(display);
            }
        }

        private static string ReadTitle(nint display, uint window)
        {
            string title = ReadName(FindAtom(display, "_NET_WM_NAME"), 0, Encoding.UTF8);
            return title.Length > 0 ? title : ReadName(WindowName, String, Encoding.Latin1);

            string ReadName(uint name, uint type, Encoding encoding)
            {
                if (name == 0)
                    return "";
                using var reply = GetProperty(display, window, name, type, 1024);
                if (reply.IsInvalid || Marshal.ReadByte(reply.DangerousGetHandle(), 1) != 8 ||
                    Marshal.ReadInt32(reply.DangerousGetHandle(), 12) != 0) // Bytes remaining after this property reply.
                    return "";
                int length = xcb_get_property_value_length(reply);
                if (length <= 0)
                    return "";
                var bytes = new byte[length];
                Marshal.Copy(xcb_get_property_value(reply), bytes, 0, length);
                return encoding.GetString(bytes).TrimEnd('\0');
            }
        }

        private static uint FindAtom(nint display, string name)
        {
            var cookie = xcb_intern_atom(display, 1, (ushort)name.Length, name);
            using var reply = new Reply(xcb_intern_atom_reply(display, cookie, 0));
            return reply.IsInvalid ? 0 : unchecked((uint)Marshal.ReadInt32(reply.DangerousGetHandle(), 8));
        }

        private static Reply GetProperty(nint display, uint window, uint property, uint type, uint length) =>
            new Reply(xcb_get_property_reply(display, xcb_get_property(display, 0, window, property, type, 0, length), 0));

        private sealed class Reply : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal Reply(nint value) : base(ownsHandle: true) => SetHandle(value);
            protected override bool ReleaseHandle()
            {
                free(handle);
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Cookie { internal uint Sequence; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Screens { internal nint Data; internal int Remaining; internal int Index; }

        [StructLayout(LayoutKind.Sequential)]
        private struct Coordinates
        {
            internal byte ResponseType;
            internal byte SameScreen;
            internal ushort Sequence;
            internal uint Length;
            internal uint Child;
            internal short X;
            internal short Y;
        }

        [DllImport(Xcb)] private static extern nint xcb_connect(nint display, out int screen);
        [DllImport(Xcb)] private static extern int xcb_connection_has_error(nint display);
        [DllImport(Xcb)] private static extern void xcb_disconnect(nint display);
        [DllImport(Xcb)] private static extern nint xcb_get_setup(nint display);
        [DllImport(Xcb)] private static extern Screens xcb_setup_roots_iterator(nint setup);
        [DllImport(Xcb)] private static extern void xcb_screen_next(ref Screens iterator);
        [DllImport(Xcb)] private static extern Cookie xcb_translate_coordinates(nint display, uint source, uint destination, short x, short y);
        [DllImport(Xcb)] private static extern nint xcb_translate_coordinates_reply(nint display, Cookie cookie, nint error);
        [DllImport(Xcb)] private static extern Cookie xcb_intern_atom(nint display, byte onlyIfExists, ushort length, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(Xcb)] private static extern nint xcb_intern_atom_reply(nint display, Cookie cookie, nint error);
        [DllImport(Xcb)] private static extern Cookie xcb_get_property(nint display, byte delete, uint window, uint property, uint type, uint offset, uint length);
        [DllImport(Xcb)] private static extern nint xcb_get_property_reply(nint display, Cookie cookie, nint error);
        [DllImport(Xcb)] private static extern nint xcb_get_property_value(Reply reply);
        [DllImport(Xcb)] private static extern int xcb_get_property_value_length(Reply reply);
        [DllImport("libc.so.6")] private static extern void free(nint value);
    }
}
