#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace BioGTK
{
    [SupportedOSPlatform("linux")]
    internal static class LinuxGuiElements
    {
        private const string AtSpi = "libatspi.so.0";
        private const string GObject = "libgobject-2.0.so.0";
        private const string GLib = "libglib-2.0.so.0";
        private const int ScreenCoordinates = 0;
        private const int ActiveState = 1;
        private const int FocusedState = 12;
        private const int ShowingState = 25;
        private const int VisibleState = 30;
        private const int ScrollPaneRole = 49;

        private static readonly object access = new object();
        private static bool initialized;

        internal static string? SessionType => Environment.GetEnvironmentVariable("XDG_SESSION_TYPE")?.ToLowerInvariant();

        internal static bool HasX11Display =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) && (SessionType switch
            {
                "x11" => true,
                "wayland" => false,
                _ => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            });

        internal static GuiElementTarget? Capture(short x, short y, bool wheel = false, bool retryNewWindow = false)
        {
            lock (access)
            {
                try
                {
                    var top = X11GuiWindow.FindAt(x, y);
                    if (top == null)
                        return null;

                    var target = CaptureInWindow(top, x, y, wheel);
                    if (target != null || !retryNewWindow)
                        return target;

                    // A newly mapped X11 window can receive clicks before its AT-SPI tree is available.
                    Thread.Sleep(50);
                    return X11GuiWindow.FindAt(x, y) == top ? CaptureInWindow(top, x, y, wheel) : null;
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    // This point may lack an accessibility provider, or its window may already be gone.
                    return null;
                }
            }
        }

        private static GuiElementTarget? CaptureInWindow(X11GuiWindow top, short x, short y, bool wheel)
        {
            using var desktop = GetDesktop();
            using var scope = FindWindowAt(desktop, top, x, y);
            if (scope == null)
                return null;

            using var hit = HitTest(scope, x, y);
            using var scroll = wheel ? FindScrollPane(scope, hit, x, y) : null;
            var element = scroll ?? hit;
            var path = GetPath(scope, element);
            if (path == null || !TryGetBounds(element, out var bounds) || !bounds.Contains(x, y))
                return null;

            return CreateTarget(top.ProcessId, path, checked(x - bounds.X), checked(y - bounds.Y));
        }

        internal static GuiElementTarget? CaptureFocus()
        {
            lock (access)
            {
                try
                {
                    using var desktop = GetDesktop();
                    using var scope = FindActiveWindow(desktop);
                    if (scope == null)
                        return null;

                    // Bound optional lookup work in providers with very large or unresponsive trees.
                    var search = Stopwatch.StartNew();
                    int remaining = 1200;
                    using var element = FindFocused(scope.Element, 0);
                    var path = element == null ? null : GetPath(scope.Element, element);
                    return path == null ? null : CreateTarget(scope.ProcessId, path, 0, 0);

                    Accessible? FindFocused(Accessible candidate, int depth)
                    {
                        if (remaining-- <= 0 || depth >= GuiElementTarget.MaximumPathLength ||
                            search.ElapsedMilliseconds >= 650)
                            return null;
                        using var states = States(candidate);
                        if (HasState(states, FocusedState))
                            return candidate.Retain();
                        if (!HasState(states, ShowingState))
                            return null;

                        foreach (var child in Children(candidate))
                        {
                            var found = FindFocused(child, depth + 1);
                            if (found != null)
                                return found;
                            if (remaining <= 0 || search.ElapsedMilliseconds >= 650)
                                break;
                        }
                        return null;
                    }
                }
                catch (Exception ex) when (Unavailable(ex))
                {
                    return null;
                }
            }
        }

        private static bool Unavailable(Exception error) => error is DllNotFoundException or EntryPointNotFoundException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or OverflowException;

        private static GuiElementTarget CreateTarget(int pid, IReadOnlyList<GuiElementPathSegment> path, int offsetX, int offsetY)
        {
            using var process = Process.GetProcessById(pid);
            var leaf = path[^1];
            return new GuiElementTarget(process.ProcessName, path[0].Name, leaf.Identifier, leaf.Name,
                leaf.Role, 0, leaf.Index, offsetX, offsetY, GuiElementBackend.LinuxAtSpi, path);
        }

        internal static void Focus(GuiElementTarget target) => WithTarget(target, (_, scope, element) =>
        {
            if (IsFocused())
                return true;

            using var windowStates = States(scope.Element);
            if (!HasState(windowStates, ActiveState))
                GrabFocus(scope.Element);
            GrabFocus(element);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (IsFocused())
                    return true;
                Thread.Sleep(25);
            }
            throw new InvalidOperationException($"Focus “{target.Name}” in “{target.WindowName}” before replaying.");

            bool IsFocused()
            {
                using var window = States(scope.Element);
                using var control = States(element);
                return HasState(window, ActiveState) && HasState(control, FocusedState);
            }
        });

        internal static (int X, int Y) Resolve(GuiElementTarget target, bool wheel = false) => WithTarget(target, (desktop, scope, element) =>
        {
            if (!TryGetBounds(element, out var bounds))
                throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” has no visible bounds.");

            int x = checked(bounds.X + target.OffsetX);
            int y = checked(bounds.Y + target.OffsetY);
            if (!bounds.Contains(x, y))
                throw new InvalidOperationException($"The recorded point is outside “{target.Name}”.");

            // Verify the actual X11 owner and then the accessible control at the point.
            var top = X11GuiWindow.FindAt(x, y);
            using var hitWindow = top?.ProcessId == scope.ProcessId ? FindWindowAt(desktop, top, x, y) : null;
            if (hitWindow == null || !hitWindow.IsSame(scope.Element))
                throw new InvalidOperationException($"Bring “{target.WindowName}” to the front before replaying.");
            using var hit = HitTest(hitWindow, x, y);
            using var scroll = wheel ? FindScrollPane(hitWindow, hit, x, y) : null;
            if (!(scroll ?? hit).IsSame(element))
                throw new InvalidOperationException($"The recorded point is covered by another control in “{target.WindowName}”.");

            return (x, y);
        });

        private static Accessible? FindScrollPane(Accessible scope, Accessible hit, int x, int y)
        {
            var current = hit.Retain();
            try
            {
                for (int depth = 0; depth < GuiElementTarget.MaximumPathLength; depth++)
                {
                    if (atspi_accessible_get_role(current, 0) == ScrollPaneRole &&
                        TryGetBounds(current, out var bounds) && bounds.Contains(x, y))
                        return current.Retain();
                    if (current.IsSame(scope))
                        break;
                    using var parent = new Accessible(atspi_accessible_get_parent(current, 0));
                    if (parent.IsInvalid || parent.IsSame(current))
                        break;
                    var retainedParent = parent.Retain();
                    current.Dispose();
                    current = retainedParent;
                }
                return null;
            }
            finally
            {
                current.Dispose();
            }
        }

        private static T WithTarget<T>(GuiElementTarget target, Func<Accessible, OwnedWindow, Accessible, T> action)
        {
            lock (access)
            {
                try
                {
                    var path = target.AccessibilityPath ??
                        throw new InvalidDataException("The recording is missing its Linux accessibility path.");
                    using var desktop = GetDesktop();
                    var processes = Process.GetProcessesByName(target.ProcessName);
                    var pids = new HashSet<int>();
                    foreach (var process in processes)
                    {
                        using (process)
                            pids.Add(process.Id);
                    }

                    using var scope = FindRecordedWindow(desktop, pids, path[0]);
                    using var element = FollowPath(scope.Element, path, target);
                    return action(desktop, scope, element);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    throw new InvalidOperationException("The native libraries needed to replay this Linux accessibility target are unavailable.", ex);
                }
            }
        }

        private static Accessible GetDesktop()
        {
            if (!initialized)
            {
                if (atspi_init() is not (0 or 1))
                    throw new InvalidOperationException("Could not connect to the Linux desktop accessibility service.");
                atspi_set_timeout(400, 400);
                initialized = true;
            }
            var desktop = new Accessible(atspi_get_desktop(0));
            if (!desktop.IsInvalid)
                return desktop;
            desktop.Dispose();
            throw new InvalidOperationException("Could not open the Linux accessibility desktop.");
        }

        private static Accessible? FindWindowAt(Accessible desktop, X11GuiWindow top, int x, int y)
        {
            Accessible? result = null;
            foreach (var (_, window) in Windows(desktop, new HashSet<int> { top.ProcessId }))
            {
                if (!TryGetBounds(window, out var bounds) || !bounds.Contains(x, y) ||
                    (top.Title.Length != 0 ? Name(window) != top.Title : (bounds.X, bounds.Y) != (top.X, top.Y)))
                    continue;

                if (result != null)
                {
                    result.Dispose();
                    return null;
                }
                result = window.Retain();
            }
            return result;
        }

        private static OwnedWindow FindRecordedWindow(Accessible desktop, HashSet<int> pids, GuiElementPathSegment identity)
        {
            OwnedWindow? result = null;
            try
            {
                foreach (var (pid, window) in Windows(desktop, pids))
                {
                    if (!Matches(window, identity))
                        continue;
                    if (result != null)
                        throw new InvalidOperationException($"More than one open window matches “{identity.Name}”.");
                    result = new OwnedWindow(pid, window.Retain());
                }
                return result ?? throw new GuiTargetNotReadyException($"The recorded window “{identity.Name}” was not found.");
            }
            catch
            {
                result?.Dispose();
                throw;
            }
        }

        private static OwnedWindow? FindActiveWindow(Accessible desktop)
        {
            OwnedWindow? result = null;
            foreach (var (pid, window) in Windows(desktop))
            {
                using var states = States(window);
                if (!HasState(states, ActiveState) || !HasState(states, ShowingState))
                    continue;
                if (result != null)
                {
                    result.Dispose();
                    return null;
                }
                result = new OwnedWindow(pid, window.Retain());
            }
            return result;
        }

        private static IEnumerable<(int ProcessId, Accessible Element)> Windows(Accessible desktop, HashSet<int>? pids = null)
        {
            foreach (var application in Children(desktop))
            {
                int pid = unchecked((int)atspi_accessible_get_process_id(application, 0));
                if (pid > 0 && (pids == null || pids.Contains(pid)))
                {
                    foreach (var window in Children(application))
                        yield return (pid, window);
                }
            }
        }

        private static Accessible HitTest(Accessible scope, int x, int y)
        {
            var current = scope.Retain();
            try
            {
                for (int depth = 1; depth < GuiElementTarget.MaximumPathLength; depth++)
                {
                    using var component = Component(current);
                    using var hit = new Accessible(component.IsInvalid ? 0 :
                        atspi_component_get_accessible_at_point(component, x, y, ScreenCoordinates, 0));
                    Accessible? next = !hit.IsInvalid && !hit.IsSame(current) ? hit.Retain() : FindOnlyChildAt(current, x, y);
                    if (next == null)
                        break;

                    current.Dispose();
                    current = next;
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        private static Accessible? FindOnlyChildAt(Accessible parent, int x, int y)
        {
            Accessible? result = null;
            foreach (var child in Children(parent))
            {
                if (!TryGetBounds(child, out var bounds) || !bounds.Contains(x, y))
                    continue;
                if (result != null)
                {
                    result.Dispose();
                    return null;
                }
                result = child.Retain();
            }
            return result;
        }

        private static IReadOnlyList<GuiElementPathSegment>? GetPath(Accessible scope, Accessible element)
        {
            var path = new Stack<GuiElementPathSegment>();
            var current = element.Retain();
            try
            {
                for (int depth = 0; depth < GuiElementTarget.MaximumPathLength; depth++)
                {
                    var identity = new GuiElementPathSegment(Role(current), Identifier(current), Name(current), 0);
                    if (identity.Role == "0")
                        return null;
                    if (current.IsSame(scope))
                    {
                        path.Push(identity);
                        return path.ToArray();
                    }

                    using var parent = new Accessible(atspi_accessible_get_parent(current, 0));
                    if (parent.IsInvalid || parent.IsSame(current))
                        return null;

                    int index = 0;
                    bool found = false;
                    foreach (var sibling in Children(parent))
                    {
                        if (sibling.IsSame(current))
                        {
                            found = true;
                            break;
                        }
                        if (Matches(sibling, identity))
                            index++;
                    }
                    if (!found)
                        return null;

                    path.Push(identity with { Index = index });
                    var retainedParent = parent.Retain();
                    current.Dispose();
                    current = retainedParent;
                }
                return null;
            }
            finally
            {
                current.Dispose();
            }
        }

        private static Accessible FollowPath(Accessible scope, IReadOnlyList<GuiElementPathSegment> path, GuiElementTarget target)
        {
            var current = scope.Retain();
            try
            {
                for (int depth = 1; depth < path.Count; depth++)
                {
                    var identity = path[depth];
                    int index = 0;
                    Accessible? next = null;
                    foreach (var child in Children(current))
                    {
                        if (Matches(child, identity) && index++ == identity.Index)
                        {
                            next = child.Retain();
                            break;
                        }
                    }
                    if (next == null)
                        throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” in “{target.WindowName}” was not found.");
                    current.Dispose();
                    current = next;
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        private static IEnumerable<Accessible> Children(Accessible parent)
        {
            int count = atspi_accessible_get_child_count(parent, 0);
            for (int i = 0; i < count; i++)
            {
                // Consumers retain any objects they keep past this iteration.
                using var child = new Accessible(atspi_accessible_get_child_at_index(parent, i, 0));
                if (!child.IsInvalid)
                    yield return child;
            }
        }

        private static bool Matches(Accessible element, GuiElementPathSegment identity) =>
            Role(element) == identity.Role &&
            (identity.Identifier.Length != 0 ? Identifier(element) == identity.Identifier : Name(element) == identity.Name);

        private static string Role(Accessible element) => atspi_accessible_get_role(element, 0).ToString(CultureInfo.InvariantCulture);

        private static string Name(Accessible element) => ReadString(atspi_accessible_get_name(element, 0));

        private static string Identifier(Accessible element)
        {
            try
            {
                return ReadString(atspi_accessible_get_accessible_id(element, 0));
            }
            catch (EntryPointNotFoundException)
            {
                // Older AT-SPI versions still support matching by role and accessible name.
                return "";
            }
        }

        private static string ReadString(nint text)
        {
            if (text == 0)
                return "";
            try { return Marshal.PtrToStringUTF8(text) ?? ""; }
            finally { g_free(text); }
        }

        private static Accessible Component(Accessible element) => new Accessible(atspi_accessible_get_component_iface(element));

        private static Accessible States(Accessible element) => new Accessible(atspi_accessible_get_state_set(element));

        private static bool HasState(Accessible states, int state) =>
            !states.IsInvalid && atspi_state_set_contains(states, state) != 0;

        private static void GrabFocus(Accessible element)
        {
            using var component = Component(element);
            if (!component.IsInvalid)
                atspi_component_grab_focus(component, 0);
        }

        private static bool TryGetBounds(Accessible element, out Bounds bounds)
        {
            bounds = default;
            using var states = States(element);
            if (!HasState(states, ShowingState) || !HasState(states, VisibleState))
                return false;

            using var component = Component(element);
            nint value = component.IsInvalid ? 0 : atspi_component_get_extents(component, ScreenCoordinates, 0);
            if (value == 0)
                return false;
            try
            {
                bounds = Marshal.PtrToStructure<Bounds>(value);
                return bounds.Width > 0 && bounds.Height > 0;
            }
            finally
            {
                g_free(value);
            }
        }

        private sealed record OwnedWindow(int ProcessId, Accessible Element) : IDisposable
        {
            public void Dispose() => Element.Dispose();
        }

        private sealed class Accessible : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal Accessible(nint value) : base(ownsHandle: true) => SetHandle(value);
            internal Accessible Retain() => new Accessible(g_object_ref(this));
            internal bool IsSame(Accessible other) => handle == other.handle;
            protected override bool ReleaseHandle()
            {
                g_object_unref(handle);
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Bounds
        {
            internal int X, Y, Width, Height;
            internal bool Contains(int x, int y) =>
                x >= X && x < (long)X + Width && y >= Y && y < (long)Y + Height;
        }

        [DllImport(AtSpi)] private static extern int atspi_init();
        [DllImport(AtSpi)] private static extern void atspi_set_timeout(int timeout, int startup);
        [DllImport(AtSpi)] private static extern nint atspi_get_desktop(int index);
        [DllImport(AtSpi)] private static extern int atspi_accessible_get_child_count(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_child_at_index(Accessible element, int index, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_parent(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern uint atspi_accessible_get_process_id(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern int atspi_accessible_get_role(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_name(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_accessible_id(Accessible element, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_component_iface(Accessible element);
        [DllImport(AtSpi)] private static extern nint atspi_accessible_get_state_set(Accessible element);
        [DllImport(AtSpi)] private static extern int atspi_state_set_contains(Accessible set, int state);
        [DllImport(AtSpi)] private static extern int atspi_component_grab_focus(Accessible component, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_component_get_accessible_at_point(Accessible component, int x, int y, int coordinates, nint error);
        [DllImport(AtSpi)] private static extern nint atspi_component_get_extents(Accessible component, int coordinates, nint error);
        [DllImport(GObject)] private static extern nint g_object_ref(Accessible element);
        [DllImport(GObject)] private static extern void g_object_unref(nint element);
        [DllImport(GLib)] private static extern void g_free(nint value);
    }
}
