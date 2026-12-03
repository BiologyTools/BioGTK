#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SharpHook.Providers;

namespace BioGTK
{
    [SupportedOSPlatform("macos")]
    internal static class MacGuiElements
    {
        private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const uint Utf8 = 0x08000100;
        private const uint PointValue = 1;
        private const uint SizeValue = 2;

        internal static void EnsureAccess(bool promptUserIfDisabled = false)
        {
            if (AXIsProcessTrusted() != 0 || (promptUserIfDisabled && UioHookProvider.Instance.IsAxApiEnabled(true)))
                return;

            throw new InvalidOperationException(GuiAutomation.MacAccessibilityAccessMessage);
        }

        internal static void RequestInputMonitoringIfNeeded()
        {
            if (!CGPreflightListenEventAccess())
                CGRequestListenEventAccess();
        }

        [DllImport(CoreGraphics)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool CGPreflightListenEventAccess();

        [DllImport(CoreGraphics)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool CGRequestListenEventAccess();

        internal static GuiElementTarget? Capture(short x, short y, bool wheel = false)
        {
            if (AXIsProcessTrusted() == 0)
                return null;

            try
            {
                using var desktop = CreateDesktop();
                using var hit = HitTest(desktop, x, y);
                using var scroll = wheel && hit != null ? FindScrollArea(hit, x, y) : null;
                var element = scroll ?? hit;
                if (element == null || !TryGetBounds(element, out var bounds) || !bounds.Contains(x, y))
                    return null;
                return DescribeTarget(element, x - Round(bounds.Position.X), y - Round(bounds.Position.Y));
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                return null;
            }
        }

        internal static GuiElementTarget? CaptureFocus()
        {
            if (AXIsProcessTrusted() == 0)
                return null;

            try
            {
                using var desktop = CreateDesktop();
                using var focused = ReadElement(desktop, "AXFocusedUIElement");
                return focused == null ? null : DescribeTarget(focused, 0, 0);
            }
            catch (Exception ex) when (Unavailable(ex))
            {
                return null;
            }
        }

        private static bool Unavailable(Exception error) => error is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or OverflowException;

        private static GuiElementTarget? DescribeTarget(CfReference element, int offsetX, int offsetY)
        {
            if (AXUIElementGetPid(element, out int pid) != 0)
                return null;

            using var process = Process.GetProcessById(pid);
            var path = GetPath(element);
            if (path == null || string.IsNullOrWhiteSpace(process.ProcessName))
                return null;

            var control = path[^1];
            return new GuiElementTarget(process.ProcessName, path[0].Name, control.Identifier, control.Name,
                control.Role, 0, control.Index, offsetX, offsetY, GuiElementBackend.MacAccessibility, path);
        }

        internal static void Focus(GuiElementTarget target)
        {
            EnsureAccess();
            var path = target.AccessibilityPath ??
                throw new InvalidDataException("The recording is missing its macOS accessibility path.");
            using var desktop = CreateDesktop();
            using var scope = FindScope(target, path[0]);
            using var element = FollowPath(scope, target, path);
            if (HasFocus())
                return;

            nint framework = NativeLibrary.Load(CoreFoundation);
            try
            {
                nint trueValue = Marshal.ReadIntPtr(NativeLibrary.GetExport(framework, "kCFBooleanTrue"));
                if (AXUIElementGetPid(scope, out int pid) == 0)
                {
                    using var foreground = ReadElement(desktop, "AXFocusedApplication");
                    if (foreground == null || AXUIElementGetPid(foreground, out int currentPid) != 0 || currentPid != pid)
                    {
                        using var application = new CfReference(AXUIElementCreateApplication(pid));
                        if (!application.IsInvalid)
                            SetTrueAttribute(application, "AXFrontmost", trueValue);
                    }
                }

                if (path[0].Role == "AXWindow")
                {
                    using var raise = CreateString("AXRaise");
                    AXUIElementPerformAction(scope, raise);
                }

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    SetTrueAttribute(element, "AXFocused", trueValue);
                    if (HasFocus())
                        return;
                    Thread.Sleep(25);
                }
            }
            finally
            {
                NativeLibrary.Free(framework);
            }
            throw new InvalidOperationException($"Focus “{target.Name}” in “{target.WindowName}” before replaying.");

            bool HasFocus()
            {
                using var focused = ReadElement(desktop, "AXFocusedUIElement");
                return focused != null && CFEqual(element.DangerousGetHandle(), focused.DangerousGetHandle()) != 0;
            }
        }

        internal static (int X, int Y) Resolve(GuiElementTarget target, bool wheel = false)
        {
            EnsureAccess();
            var path = target.AccessibilityPath ??
                throw new InvalidDataException("The recording is missing its macOS accessibility path.");
            using var desktop = CreateDesktop();
            using var scope = FindScope(target, path[0]);
            using var element = FollowPath(scope, target, path);
            if (!TryGetBounds(element, out var bounds))
                throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” has no visible bounds.");

            int x = checked(Round(bounds.Position.X) + target.OffsetX);
            int y = checked(Round(bounds.Position.Y) + target.OffsetY);
            if (!bounds.Contains(x, y))
                throw new InvalidOperationException($"The recorded point is outside “{target.Name}”.");

            if (!IsHit())
            {
                if (path[0].Role == "AXWindow")
                {
                    using var raise = CreateString("AXRaise");
                    if (AXUIElementPerformAction(scope, raise) == 0)
                    {
                        for (int attempt = 0; attempt < 4; attempt++)
                        {
                            Thread.Sleep(20);
                            if (IsHit())
                                return (x, y);
                        }
                    }
                }

                throw new InvalidOperationException($"The recorded point for “{target.Name}” is covered or unavailable. Bring “{target.WindowName}” to the front.");
            }

            return (x, y);

            bool IsHit()
            {
                using var hit = HitTest(desktop, x, y);
                using var scroll = wheel && hit != null ? FindScrollArea(hit, x, y) : null;
                var recipient = scroll ?? hit;
                return recipient != null && CFEqual(element.DangerousGetHandle(), recipient.DangerousGetHandle()) != 0;
            }
        }

        private static CfReference? FindScrollArea(CfReference hit, int x, int y)
        {
            var current = Retain(hit.DangerousGetHandle());
            try
            {
                for (int depth = 0; depth < GuiElementTarget.MaximumPathLength; depth++)
                {
                    var role = ReadString(current.DangerousGetHandle(), "AXRole");
                    if (role == "AXScrollArea" && TryGetBounds(current, out var bounds) && bounds.Contains(x, y))
                        return Retain(current.DangerousGetHandle());
                    if (role is "AXWindow" or "AXMenuBar")
                        break;
                    var parent = ReadElement(current, "AXParent");
                    if (parent == null)
                        break;
                    current.Dispose();
                    current = parent;
                }
                return null;
            }
            finally
            {
                current.Dispose();
            }
        }

        private static IReadOnlyList<GuiElementPathSegment>? GetPath(CfReference element)
        {
            var path = new Stack<GuiElementPathSegment>();
            var current = Retain(element.DangerousGetHandle());
            try
            {
                for (int level = 0; level < GuiElementTarget.MaximumPathLength; level++)
                {
                    var identity = Describe(current.DangerousGetHandle());
                    if (identity.Role is "AXWindow" or "AXMenuBar")
                    {
                        path.Push(identity);
                        return path.ToArray();
                    }
                    if (string.IsNullOrEmpty(identity.Role))
                        return null;

                    using var parent = ReadElement(current, "AXParent");
                    if (parent == null)
                        return null;
                    using var children = ReadArray(parent.DangerousGetHandle(), "AXChildren");
                    if (children == null)
                        return null;

                    int index = 0;
                    bool found = false;
                    foreach (nint child in Elements(children))
                    {
                        if (CFEqual(child, current.DangerousGetHandle()) != 0)
                        {
                            found = true;
                            break;
                        }
                        if (Matches(child, identity))
                            index++;
                    }
                    if (!found)
                        return null;

                    path.Push(identity with { Index = index });
                    var retainedParent = Retain(parent.DangerousGetHandle());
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

        private static CfReference FindScope(GuiElementTarget target, GuiElementPathSegment identity)
        {
            var processes = Process.GetProcessesByName(target.ProcessName);
            CfReference? result = null;
            try
            {
                foreach (var process in processes)
                {
                    using var application = new CfReference(AXUIElementCreateApplication(process.Id));
                    if (application.IsInvalid)
                        continue;

                    if (identity.Role == "AXMenuBar")
                    {
                        using var menu = ReadElement(application, "AXMenuBar");
                        if (menu != null)
                            Consider(menu.DangerousGetHandle());
                    }
                    else
                    {
                        using var windows = ReadArray(application.DangerousGetHandle(), "AXWindows");
                        if (windows != null)
                            foreach (nint window in Elements(windows))
                                Consider(window);
                    }
                }
                return result ?? throw new GuiTargetNotReadyException($"The recorded window or menu “{target.WindowName}” was not found.");
            }
            catch
            {
                result?.Dispose();
                throw;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            void Consider(nint candidate)
            {
                if (!Matches(candidate, identity))
                    return;
                if (result != null)
                    throw new InvalidOperationException($"More than one open window or menu matches “{target.WindowName}”.");
                result = Retain(candidate);
            }
        }

        private static CfReference FollowPath(CfReference scope, GuiElementTarget target, IReadOnlyList<GuiElementPathSegment> path)
        {
            var current = Retain(scope.DangerousGetHandle());
            try
            {
                for (int depth = 1; depth < path.Count; depth++)
                {
                    var identity = path[depth];
                    using var children = ReadArray(current.DangerousGetHandle(), "AXChildren");
                    int index = 0;
                    nint match = 0;
                    if (children != null)
                    {
                        foreach (nint child in Elements(children))
                        {
                            if (Matches(child, identity) && index++ == identity.Index)
                            {
                                match = child;
                                break;
                            }
                        }
                    }
                    if (match == 0)
                        throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” in “{target.WindowName}” was not found.");

                    var retainedChild = Retain(match);
                    current.Dispose();
                    current = retainedChild;
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        private static GuiElementPathSegment Describe(nint element) =>
            new GuiElementPathSegment(ReadString(element, "AXRole"), ReadString(element, "AXIdentifier"), ReadName(element), 0);

        private static bool Matches(nint element, GuiElementPathSegment identity) =>
            ReadString(element, "AXRole") == identity.Role &&
            (identity.Identifier.Length != 0
                ? ReadString(element, "AXIdentifier") == identity.Identifier
                : ReadName(element) == identity.Name);

        private static string ReadName(nint element)
        {
            var title = ReadString(element, "AXTitle");
            return title.Length != 0 ? title : ReadString(element, "AXDescription");
        }

        private static CfReference CreateDesktop()
        {
            var desktop = new CfReference(AXUIElementCreateSystemWide());
            if (desktop.IsInvalid)
            {
                desktop.Dispose();
                throw new InvalidOperationException("macOS Accessibility could not open the desktop.");
            }

            AXUIElementSetMessagingTimeout(desktop, 0.35f);
            return desktop;
        }

        private static CfReference? HitTest(CfReference desktop, int x, int y) =>
            AXUIElementCopyElementAtPosition(desktop, x, y, out nint value) == 0 && value != 0 ? new CfReference(value) : null;

        private static CfReference? ReadAttribute(nint element, string name)
        {
            using var attribute = CreateString(name);
            return AXUIElementCopyAttributeValue(element, attribute, out nint value) == 0 && value != 0 ? new CfReference(value) : null;
        }

        private static CfReference? ReadElement(CfReference element, string name)
        {
            var value = ReadAttribute(element.DangerousGetHandle(), name);
            if (value != null && CFGetTypeID(value.DangerousGetHandle()) == AXUIElementGetTypeID())
                return value;
            value?.Dispose();
            return null;
        }

        private static void SetTrueAttribute(CfReference element, string name, nint trueValue)
        {
            using var attribute = CreateString(name);
            AXUIElementSetAttributeValue(element, attribute, trueValue);
        }

        private static CfReference? ReadArray(nint element, string name)
        {
            var value = ReadAttribute(element, name);
            if (value != null && CFGetTypeID(value.DangerousGetHandle()) == CFArrayGetTypeID())
                return value;
            value?.Dispose();
            return null;
        }

        private static IEnumerable<nint> Elements(CfReference array)
        {
            nint count = CFArrayGetCount(array);
            nuint elementType = AXUIElementGetTypeID();
            for (nint i = 0; i < count; i++)
            {
                nint value = CFArrayGetValueAtIndex(array, i);
                if (value != 0 && CFGetTypeID(value) == elementType)
                    yield return value;
            }
        }

        private static string ReadString(nint element, string name)
        {
            using var value = ReadAttribute(element, name);
            if (value == null || CFGetTypeID(value.DangerousGetHandle()) != CFStringGetTypeID())
                return "";

            nint maximum = CFStringGetMaximumSizeForEncoding(CFStringGetLength(value), Utf8);
            if (maximum < 0 || maximum >= int.MaxValue)
                return "";
            var utf8 = new byte[(int)maximum + 1];
            if (CFStringGetCString(value, utf8, utf8.Length, Utf8) == 0)
                return "";
            int length = Array.IndexOf(utf8, (byte)0);
            return length >= 0 ? Encoding.UTF8.GetString(utf8, 0, length) : "";
        }

        private static bool TryGetBounds(CfReference element, out Bounds bounds)
        {
            using var position = ReadAttribute(element.DangerousGetHandle(), "AXPosition");
            using var size = ReadAttribute(element.DangerousGetHandle(), "AXSize");
            bounds = default;
            if (position == null || size == null || CFGetTypeID(position.DangerousGetHandle()) != AXValueGetTypeID() ||
                CFGetTypeID(size.DangerousGetHandle()) != AXValueGetTypeID() ||
                AXValueGetValue(position, PointValue, out var location) == 0 || AXValueGetValue(size, SizeValue, out var extent) == 0 ||
                !double.IsFinite(location.X) || !double.IsFinite(location.Y) ||
                !double.IsFinite(extent.X) || !double.IsFinite(extent.Y) || extent.X <= 0 || extent.Y <= 0)
                return false;
            bounds = new Bounds(location, extent);
            return true;
        }

        private static int Round(double value) => checked((int)Math.Round(value));
        private static CfReference Retain(nint value) => new CfReference(CFRetain(value));
        private static CfReference CreateString(string value) => new CfReference(CFStringCreateWithCString(0, value, Utf8));

        private sealed class CfReference : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal CfReference(nint value) : base(ownsHandle: true) => SetHandle(value);

            protected override bool ReleaseHandle()
            {
                CFRelease(handle);
                return true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Pair
        {
            internal double X;
            internal double Y;
        }

        private readonly record struct Bounds(Pair Position, Pair Size)
        {
            internal bool Contains(int x, int y) =>
                x >= Position.X && x < Position.X + Size.X && y >= Position.Y && y < Position.Y + Size.Y;
        }

        [DllImport(ApplicationServices)] private static extern byte AXIsProcessTrusted();
        [DllImport(ApplicationServices)] private static extern nint AXUIElementCreateSystemWide();
        [DllImport(ApplicationServices)] private static extern nint AXUIElementCreateApplication(int pid);
        [DllImport(ApplicationServices)] private static extern int AXUIElementSetMessagingTimeout(CfReference element, float timeout);
        [DllImport(ApplicationServices)] private static extern int AXUIElementGetPid(CfReference element, out int pid);
        [DllImport(ApplicationServices)] private static extern int AXUIElementCopyElementAtPosition(CfReference element, float x, float y, out nint value);
        [DllImport(ApplicationServices)] private static extern int AXUIElementCopyAttributeValue(nint element, CfReference attribute, out nint value);
        [DllImport(ApplicationServices)] private static extern int AXUIElementSetAttributeValue(CfReference element, CfReference attribute, nint value);
        [DllImport(ApplicationServices)] private static extern int AXUIElementPerformAction(CfReference element, CfReference action);
        [DllImport(ApplicationServices)] private static extern nuint AXUIElementGetTypeID();
        [DllImport(ApplicationServices)] private static extern nuint AXValueGetTypeID();
        [DllImport(ApplicationServices)] private static extern byte AXValueGetValue(CfReference value, uint type, out Pair result);
        [DllImport(CoreFoundation)] private static extern nint CFRetain(nint value);
        [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
        [DllImport(CoreFoundation)] private static extern byte CFEqual(nint first, nint second);
        [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(nint value);
        [DllImport(CoreFoundation)] private static extern nuint CFArrayGetTypeID();
        [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(CfReference array);
        [DllImport(CoreFoundation)] private static extern nint CFArrayGetValueAtIndex(CfReference array, nint index);
        [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
        [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
        [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(CfReference value);
        [DllImport(CoreFoundation)] private static extern nint CFStringGetMaximumSizeForEncoding(nint length, uint encoding);
        [DllImport(CoreFoundation)] private static extern byte CFStringGetCString(CfReference value, [Out] byte[] buffer, nint capacity, uint encoding);
    }
}
