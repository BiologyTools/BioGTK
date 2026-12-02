#nullable enable

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Interop.UIAutomationClient;

namespace BioGTK
{
    [SupportedOSPlatform("windows")]
    internal static class WindowsGuiElements
    {
        private const int ControlTypeProperty = 30003;
        private const int ScrollPatternAvailableProperty = 30034;
        private const int ElementNotAvailable = unchecked((int)0x80040201);
        private const uint RootWindow = 2;
        private const uint ExtendedFrameBounds = 9;
        private const int VirtualScreenLeft = 76;
        private const int VirtualScreenTop = 77;

        internal static (int X, int Y) GetVirtualScreenOrigin() =>
            (GetSystemMetrics(VirtualScreenLeft), GetSystemMetrics(VirtualScreenTop));

        internal static (int X, int Y, int Width, int Height)? GetPhysicalWindowBounds(nint gdkWindow)
        {
            nint handle = gdk_win32_window_get_handle(gdkWindow);
            if (handle == 0 || DwmGetWindowAttribute(handle, ExtendedFrameBounds, out var bounds, Marshal.SizeOf<tagRECT>()) != 0 ||
                bounds.right <= bounds.left || bounds.bottom <= bounds.top)
                return null;

            return (bounds.left, bounds.top, bounds.right - bounds.left, bounds.bottom - bounds.top);
        }

        internal static GuiElementTarget? Capture(short x, short y, bool wheel = false)
        {
            try
            {
                var automation = (IUIAutomation)new CUIAutomation8();
                var point = new tagPOINT { x = x, y = y };
                var element = automation.ElementFromPoint(point);
                var windowHandle = TopWindowAt(point, element);
                if (element == null || windowHandle == IntPtr.Zero)
                    return null;

                var window = automation.ElementFromHandle(windowHandle);
                if (wheel)
                    element = FindScrollTarget(automation, window, element, point);
                var bounds = element.CurrentBoundingRectangle;
                if (!Contains(bounds, point))
                    return null;

                return Describe(automation, window, element, x - bounds.left, y - bounds.top);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or Win32Exception)
            {
                return null;
            }
        }

        internal static GuiElementTarget? CaptureFocus()
        {
            try
            {
                var foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                    return null;

                var automation = (IUIAutomation)new CUIAutomation8();
                var element = automation.GetFocusedElement();
                if (element == null || element.CurrentIsOffscreen != 0)
                    return null;
                var window = automation.ElementFromHandle(foreground);
                return Describe(automation, window, element, 0, 0);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or Win32Exception)
            {
                return null;
            }
        }

        private static GuiElementTarget? Describe(IUIAutomation automation, IUIAutomationElement window, IUIAutomationElement element,
            int offsetX, int offsetY)
        {
            using var process = Process.GetProcessById(window.CurrentProcessId);
            var target = new GuiElementTarget(process.ProcessName, window.CurrentName ?? "", element.CurrentAutomationId ?? "",
                element.CurrentName ?? "", element.CurrentClassName ?? "", element.CurrentControlType, 0, offsetX, offsetY);
            var matches = FindMatches(automation, window, target);
            int index = matches.FindIndex(candidate => automation.CompareElements(candidate, element) != 0);
            return index < 0 ? null : target with { Index = index };
        }

        internal static void Focus(GuiElementTarget target)
        {
            var automation = (IUIAutomation)new CUIAutomation8();
            var (window, element) = FindRecordedElement(automation, target);
            var windowHandle = (IntPtr)window.CurrentNativeWindowHandle;
            if (IsFocused())
                return;

            if (windowHandle != IntPtr.Zero && windowHandle != GetForegroundWindow())
                SetForegroundWindow(windowHandle);
            try
            {
                element.SetFocus();
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException($"Focus “{target.Name}” in “{target.WindowName}” before replaying.", ex);
            }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (IsFocused())
                    return;
                Thread.Sleep(25);
            }
            throw new InvalidOperationException($"Focus “{target.Name}” in “{target.WindowName}” before replaying.");

            bool IsFocused()
            {
                if (windowHandle == IntPtr.Zero || windowHandle != GetForegroundWindow())
                    return false;
                var focused = automation.GetFocusedElement();
                return focused != null && automation.CompareElements(focused, element) != 0;
            }
        }

        internal static (int X, int Y) Resolve(GuiElementTarget target, bool wheel = false)
        {
            var automation = (IUIAutomation)new CUIAutomation8();
            var match = FindRecordedElement(automation, target);
            var bounds = match.Element.CurrentBoundingRectangle;
            if (bounds.right <= bounds.left || bounds.bottom <= bounds.top)
                throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” has no visible bounds.");
            var position = new tagPOINT
            {
                x = checked(bounds.left + target.OffsetX),
                y = checked(bounds.top + target.OffsetY)
            };
            if (!Contains(bounds, position))
                throw new InvalidOperationException($"The recorded point is outside “{target.Name}”.");

            var hit = automation.ElementFromPoint(position);
            var windowHandle = (IntPtr)match.Window.CurrentNativeWindowHandle;
            if (windowHandle != IntPtr.Zero && TopWindowAt(position, hit) != windowHandle)
            {
                SetForegroundWindow(windowHandle);
                hit = automation.ElementFromPoint(position);
                if (TopWindowAt(position, hit) != windowHandle)
                    throw new InvalidOperationException($"Bring “{target.WindowName}” to the front before replaying.");
            }

            if (wheel && hit != null)
                hit = FindScrollTarget(automation, match.Window, hit, position);
            if (hit == null || automation.CompareElements(match.Element, hit) == 0)
                throw new InvalidOperationException($"The recorded point is covered by another control in “{target.WindowName}”.");

            return (position.x, position.y);
        }

        private static bool Contains(tagRECT rect, tagPOINT point) =>
            point.x >= rect.left && point.x < rect.right && point.y >= rect.top && point.y < rect.bottom;

        private static IUIAutomationElement FindScrollTarget(IUIAutomation automation, IUIAutomationElement window,
            IUIAutomationElement hit, tagPOINT point)
        {
            var walker = automation.RawViewWalker;
            var current = hit;
            for (int depth = 0; current != null && depth < GuiElementTarget.MaximumPathLength; depth++)
            {
                if (current.GetCurrentPropertyValue(ScrollPatternAvailableProperty) is true &&
                    Contains(current.CurrentBoundingRectangle, point))
                    return current;
                if (automation.CompareElements(current, window) != 0)
                    break;
                current = walker.GetParentElement(current);
            }
            return hit;
        }

        private static (IUIAutomationElement Window, IUIAutomationElement Element) FindRecordedElement(IUIAutomation automation,
            GuiElementTarget target)
        {
            var matches = new List<(IUIAutomationElement Window, IUIAutomationElement Element)>();
            foreach (var process in Process.GetProcessesByName(target.ProcessName))
            {
                using (process)
                {
                    // Owned popups can sit under their owner in UI Automation's tree.
                    foreach (var handle in GetVisibleWindows((uint)process.Id))
                    {
                        try
                        {
                            var window = automation.ElementFromHandle(handle);
                            if (window == null || !string.Equals(window.CurrentName, target.WindowName, StringComparison.Ordinal))
                                continue;

                            var found = FindMatches(automation, window, target);
                            if (target.Index < found.Count)
                                matches.Add((window, found[target.Index]));
                        }
                        catch (COMException ex) when (ex.ErrorCode == ElementNotAvailable)
                        {
                            // The window closed while it was being inspected.
                        }
                    }
                }
            }

            if (matches.Count == 0)
                throw new GuiTargetNotReadyException($"The recorded control “{target.Name}” in “{target.WindowName}” was not found.");
            if (matches.Count > 1)
                throw new InvalidOperationException($"The recorded control “{target.Name}” in “{target.WindowName}” matches more than one window.");

            return matches[0];
        }

        private static List<IUIAutomationElement> FindMatches(IUIAutomation automation, IUIAutomationElement window, GuiElementTarget target)
        {
            var matches = new List<IUIAutomationElement>();
            if (Matches(window, target))
                matches.Add(window);

            var candidates = window.FindAll(TreeScope.TreeScope_Descendants,
                automation.CreatePropertyCondition(ControlTypeProperty, target.ControlType));
            for (int i = 0; i < candidates.Length; i++)
            {
                var candidate = candidates.GetElement(i);
                if (Matches(candidate, target))
                    matches.Add(candidate);
            }
            return matches;
        }

        private static bool Matches(IUIAutomationElement element, GuiElementTarget target) =>
            element.CurrentControlType == target.ControlType &&
            (target.AutomationId.Length > 0
                ? string.Equals(element.CurrentAutomationId, target.AutomationId, StringComparison.Ordinal)
                : string.Equals(element.CurrentName, target.Name, StringComparison.Ordinal) &&
                  string.Equals(element.CurrentClassName, target.ClassName, StringComparison.Ordinal));

        private static List<nint> GetVisibleWindows(uint processId)
        {
            var windows = new List<nint>();
            if (!EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out uint windowProcessId);
                if (windowProcessId == processId && IsWindowVisible(window))
                    windows.Add(window);
                return true;
            }, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return windows;
        }

        private static IntPtr TopWindowAt(tagPOINT point, IUIAutomationElement? hit)
        {
            var window = WindowFromPoint(point);
            // Some owned GTK popups are visible to UI Automation even when the native hit is empty.
            if (window == 0 && hit != null)
                window = (nint)hit.CurrentNativeWindowHandle;
            return GetAncestor(window, RootWindow);
        }

        private delegate bool EnumWindowsCallback(nint window, nint parameter);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint window);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(tagPOINT point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("libgdk-3-0.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern nint gdk_win32_window_get_handle(nint window);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(nint window, uint attribute, out tagRECT bounds, int size);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}
