#nullable enable

using System.Diagnostics;
using SharpHook;
using SharpHook.Data;
using SharpHook.Providers;
using SharpHook.Simulation;

namespace BioGTK
{
    public sealed class GuiAutomation
    {
        internal const string MacAccessibilityAccessMessage =
            "Allow BioGTK under System Settings → Privacy & Security → Accessibility, then try recording or replaying again.";

        private static readonly TimeSpan TargetReadyTimeout = TimeSpan.FromSeconds(2);
        private static readonly object sync = new object();
        private static CancellationTokenSource? active;
        private readonly IGlobalHookProvider? hookProvider;
        private readonly IFeatureProvider? features;
        private readonly Func<IEventSimulator> createSimulator;

        internal static string RecordingsDirectory => Path.Combine(AppStorage.UserDataDirectory, "GUI Recordings");

        public IReadOnlyList<string> GetSavedRecordingNames() => RecordingLibrary.GetNames(RecordingsDirectory);

        internal GuiRecording LoadSavedRecording(string name) =>
            GuiRecording.Load(RecordingLibrary.FindFile(RecordingsDirectory, name));

        public async Task RunSavedRecordingAsync(string name, TimeSpan preparationTime = default) =>
            await ReplayAsync(LoadSavedRecording(name), preparationTime).ConfigureAwait(false);

        public GuiAutomation() : this(null, null, () => EventSimulator.Create("BioGTK"))
        {
        }

        internal GuiAutomation(IGlobalHookProvider? hookProvider, IFeatureProvider? features, Func<IEventSimulator> createSimulator)
        {
            this.hookProvider = hookProvider;
            this.features = features;
            this.createSimulator = createSimulator;
        }

        public void Stop()
        {
            lock (sync)
                active?.Cancel();
        }

        public Task<GuiRecording> RecordAsync() => RecordAsync(CancellationToken.None);

        internal Task<GuiRecording> RecordAsync(CancellationToken stopToken, Func<StopPress?>? getStopPress = null,
            bool promptUserIfDisabled = false, TaskCompletionSource? inputReady = null) =>
            WithHookAsync(async (hook, run, token) =>
        {
            var events = new List<(GuiInput Input, Task<GuiElementTarget?>? Target, long Timestamp, WaylandPointerMotion.EventTime? NativeTime)>();
            bool hasPointerPosition = (features ?? UioHookProvider.Instance).GetOptionalFeatureSupport()
                .HasFlag(UioHookFeature.AbsoluteMouseButtonCoordinates);
            var linuxBackend = GetLinuxBackend();
            bool usesLibinput = UsesLibinput(linuxBackend);
            using var waylandMotion = linuxBackend == LinuxBackend.Wayland ? WaylandPointerMotion.TryOpen() : null;
            long motionStartedAt = long.MaxValue;
            long motionStoppedAt = long.MaxValue;
            long nativeStopKeyAt = long.MaxValue;
            void StopMotion() => Interlocked.CompareExchange(ref motionStoppedAt, Stopwatch.GetTimestamp(), long.MaxValue);
            using var motionStop = waylandMotion == null ? default : token.Register(StopMotion);
            Task<GuiElementTarget?>? initialFocus = null;
            bool recordedInteraction = false;
            bool stopKeyPressed = false;
            var heldKeys = new HashSet<ushort>();
            var heldButtons = new HashSet<ushort>();
            var draggedButtons = new HashSet<ushort>();

            void Capture(HookEventArgs args, GuiInput input, bool dragging = false)
            {
                // libinput also marks external virtual keyboards and mice as simulated.
                if (stopKeyPressed || (args.IsEventSimulated && !usesLibinput) || token.IsCancellationRequested)
                    return;

                long timestamp = Stopwatch.GetTimestamp();
                waylandMotion?.Read(motionStartedAt, Interlocked.Read(ref motionStoppedAt));
                int detail = args is KeyboardHookEventArgs key ? key.Data.RawCode :
                    input.Kind == GuiInputKind.Wheel ? Convert.ToInt32(input.Horizontal) : input.Button;
                var nativeTime = waylandMotion?.TakeActionTime(input.Kind, detail, timestamp);

                // A key or button can already be held when recording starts.
                if (input.Kind == GuiInputKind.KeyDown)
                    heldKeys.Add(input.Key);
                else if (input.Kind == GuiInputKind.KeyUp && !heldKeys.Remove(input.Key))
                    return;

                if (dragging)
                    draggedButtons.UnionWith(heldButtons);

                bool capturePointerTarget = input.Kind is GuiInputKind.MouseDown or GuiInputKind.Wheel;
                if (input.Kind == GuiInputKind.MouseDown)
                    heldButtons.Add(input.Button);
                else if (input.Kind == GuiInputKind.MouseUp)
                {
                    if (!heldButtons.Remove(input.Button))
                        return;
                    capturePointerTarget = draggedButtons.Remove(input.Button);
                }

                Task<GuiElementTarget?>? target = null;
                if (capturePointerTarget && input.HasPointerPosition &&
                    (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ||
                        (OperatingSystem.IsLinux() && LinuxGuiElements.HasX11Display)))
                {
                    bool wheel = input.Kind == GuiInputKind.Wheel;
                    // Keep the wheel deltas and their timings, while sharing the lookup within a burst.
                    if (wheel && events.Count > 0 && events[^1] is var previous &&
                        previous.Input.Kind == GuiInputKind.Wheel && previous.Input.X == input.X && previous.Input.Y == input.Y &&
                        Stopwatch.GetElapsedTime(previous.Timestamp, timestamp) <= TimeSpan.FromMilliseconds(250))
                        target = previous.Target;
                    else
                        target = Task.Run(() => CaptureTarget(input.X, input.Y, wheel, input.Kind == GuiInputKind.MouseDown));
                }
                else if (input.Kind == GuiInputKind.KeyDown && !recordedInteraction)
                    target = initialFocus;

                recordedInteraction |= input.Kind is GuiInputKind.MouseDown or GuiInputKind.KeyDown;
                events.Add((input, target, timestamp, nativeTime));
            }

            hook.MouseMoved += (_, e) => Capture(e, new GuiInput(GuiInputKind.Move, 0, e.Data.X, e.Data.Y));
            hook.MouseDragged += (_, e) => Capture(e, new GuiInput(GuiInputKind.Move, 0, e.Data.X, e.Data.Y), dragging: true);
            hook.MouseMovedRelative += (_, e) => Capture(e, new GuiInput(GuiInputKind.MoveRelative, 0, e.Data.X, e.Data.Y));
            hook.MouseDraggedRelative += (_, e) => Capture(e, new GuiInput(GuiInputKind.MoveRelative, 0, e.Data.X, e.Data.Y), dragging: true);
            hook.MousePressed += (_, e) => Capture(e, new GuiInput(GuiInputKind.MouseDown, 0, e.Data.X, e.Data.Y,
                Button: (ushort)e.Data.Button, HasPointerPosition: hasPointerPosition, Clicks: e.Data.Clicks));
            hook.MouseReleased += (_, e) => Capture(e, new GuiInput(GuiInputKind.MouseUp, 0, e.Data.X, e.Data.Y,
                Button: (ushort)e.Data.Button, HasPointerPosition: hasPointerPosition, Clicks: e.Data.Clicks));
            hook.MouseWheel += (_, e) =>
            {
                // Linux capture scales rotation by three lines. Playback expects motion in wheel units.
                short rotation = linuxBackend switch
                {
                    LinuxBackend.XRecord => (short)(Math.Sign(e.Data.Rotation) * e.Data.Delta),
                    LinuxBackend.X11 or LinuxBackend.Wayland => (short)Math.Round(e.Data.Rotation / 3d),
                    _ => e.Data.Rotation
                };
                bool pageScroll = e.Data.Type == MouseWheelScrollType.BlockScroll;
                if (OperatingSystem.IsMacOS())
                {
                    rotation = GetMacScrollPixels(e.Data);
                    pageScroll = false;
                }
                Capture(e, new GuiInput(GuiInputKind.Wheel, 0, e.Data.X, e.Data.Y, Scroll: rotation,
                    Horizontal: e.Data.Direction == MouseWheelScrollDirection.Horizontal, HasPointerPosition: hasPointerPosition,
                    PageScroll: pageScroll));
            };
            hook.KeyPressed += (_, e) =>
            {
                if (e.Data.KeyCode == KeyCode.VcF12)
                {
                    stopKeyPressed |= !e.IsEventSimulated || usesLibinput;
                    if (stopKeyPressed && waylandMotion != null)
                    {
                        long observedAt = Stopwatch.GetTimestamp();
                        waylandMotion.Read(motionStartedAt, observedAt);
                        nativeStopKeyAt = waylandMotion.TakeActionTime(GuiInputKind.KeyDown, e.Data.RawCode, observedAt)?.Timestamp ?? observedAt;
                        StopMotion();
                    }
                }
                else
                    Capture(e, new GuiInput(GuiInputKind.KeyDown, 0, Key: (ushort)e.Data.KeyCode));
            };
            hook.KeyReleased += (_, e) =>
            {
                if (e.Data.KeyCode != KeyCode.VcF12)
                    Capture(e, new GuiInput(GuiInputKind.KeyUp, 0, Key: (ushort)e.Data.KeyCode));
            };

            var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hook.HookEnabled += (_, _) =>
            {
                motionStartedAt = Stopwatch.GetTimestamp();
                waylandMotion?.Read(motionStartedAt, Interlocked.Read(ref motionStoppedAt));
                if (hookProvider == null)
                    initialFocus = Task.Run(CaptureFocusedTarget);
                enabled.TrySetResult();
                inputReady?.TrySetResult();
            };
            Task running = run();
            if (await Task.WhenAny(running, enabled.Task).ConfigureAwait(false) == enabled.Task)
            {
                await Task.WhenAny(running, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
                if (!running.IsCompleted)
                    hook.Stop();
            }
            await running.ConfigureAwait(false);
            if (!token.IsCancellationRequested && !stopKeyPressed)
            {
                throw new InvalidOperationException(enabled.Task.IsCompleted
                    ? "The desktop input hook stopped before recording was finished."
                    : "The desktop input hook stopped before recording began.");
            }
            StopMotion();
            long motionCutoff = Math.Min(Interlocked.Read(ref motionStoppedAt), nativeStopKeyAt);
            waylandMotion?.Read(motionStartedAt, motionCutoff);

            if (getStopPress?.Invoke() is { } stopPress)
            {
                WaylandPointerMotion.EventTime? waylandStop = null;
                if (waylandMotion is { IsHealthy: true, LastLeftButtonPress: { } latest } && stopPress.IsNear(latest.Timestamp))
                {
                    // The compositor can deliver Stop before the hook captures it.
                    waylandStop = latest;
                    motionCutoff = Math.Min(motionCutoff, latest.Timestamp);
                }

                int press = events.FindLastIndex(entry => stopPress.Matches(entry.Input, entry.Timestamp, entry.NativeTime, waylandStop));
                // A fast click can reach the native hook in full before GTK dispatches its press event.
                if (press >= 0)
                {
                    motionCutoff = Math.Min(motionCutoff, events[press].NativeTime?.Timestamp ?? events[press].Timestamp);
                    events.RemoveRange(press, events.Count - press);
                }
            }

            var timeline = events.Select(entry => (entry.Input, entry.Target, entry.Timestamp, Sequence: long.MaxValue));
            if (waylandMotion is { IsHealthy: true } && waylandMotion.Samples.Any(sample => sample.Time.Timestamp < motionCutoff))
            {
                timeline = events.Where(entry => entry.Input.Kind != GuiInputKind.MoveRelative)
                    .Select(entry => (entry.Input, entry.Target, Timestamp: entry.NativeTime?.Timestamp ?? entry.Timestamp,
                        Sequence: entry.NativeTime?.Sequence ?? long.MaxValue))
                    .Concat(waylandMotion.Samples.Where(sample => sample.Time.Timestamp < motionCutoff)
                        .Select(sample => (sample.Input, Target: (Task<GuiElementTarget?>?)null, sample.Time.Timestamp, sample.Time.Sequence)))
                    .OrderBy(entry => entry.Timestamp)
                    .ThenBy(entry => entry.Sequence);
            }

            var captured = new List<GuiInput>(events.Count);
            long? start = null;
            foreach (var entry in timeline)
            {
                start ??= entry.Timestamp;
                long milliseconds = (long)Stopwatch.GetElapsedTime(start.Value, entry.Timestamp).TotalMilliseconds;
                var target = entry.Target == null ? null : await entry.Target.ConfigureAwait(false);
                captured.Add(entry.Input with { Milliseconds = milliseconds, Target = target });
            }
            return new GuiRecording(captured);
        }, stopToken, promptUserIfDisabled, cancelOnHookExit: false);

        internal sealed record StopPress(long Timestamp, int X, int Y, int Width, int Height, int Scale)
        {
            internal bool Matches(GuiInput input, long observedAt, WaylandPointerMotion.EventTime? nativeTime,
                WaylandPointerMotion.EventTime? waylandStop)
            {
                if (input is not { Kind: GuiInputKind.MouseDown, Button: (ushort)MouseButton.Button1 } || !IsNear(observedAt))
                    return false;
                if (input.HasPointerPosition)
                    return Contains(input.X, input.Y);
                if (waylandStop is not { } stop)
                    return true;
                return nativeTime is { } time ? time == stop : observedAt >= stop.Timestamp;
            }

            internal bool IsNear(long observedAt) =>
                Stopwatch.GetElapsedTime(observedAt, Timestamp).Duration() <= TimeSpan.FromMilliseconds(250);

            internal bool Contains(short x, short y) => InBounds(x, y, 1) || InBounds(x, y, Scale);

            private bool InBounds(short x, short y, int scale) =>
                x >= X * scale && x < (X + Width) * scale && y >= Y * scale && y < (Y + Height) * scale;
        }

        public Task ReplayAsync(GuiRecording recording, TimeSpan preparationTime = default) =>
            ReplayAsync(recording, preparationTime, promptUserIfDisabled: false);

        internal async Task ReplayAsync(GuiRecording recording, TimeSpan preparationTime, bool promptUserIfDisabled)
        {
            ArgumentNullException.ThrowIfNull(recording);
            var unsupported = recording.Events.FirstOrDefault(input =>
                input.Target != null && !CanResolveTarget(input.Target.Backend, input.Kind));
            if (unsupported?.Target is { } unsupportedTarget)
            {
                string backend = BackendName(unsupportedTarget.Backend);
                if (unsupportedTarget.Backend == GuiElementBackend.LinuxAtSpi &&
                    unsupported.Kind != GuiInputKind.KeyDown &&
                    OperatingSystem.IsLinux())
                    throw new PlatformNotSupportedException($"This recording needs an X11 session to replay its {backend} pointer targets.");
                throw new PlatformNotSupportedException($"This recording contains {backend} targets.");
            }

            await WithHookAsync(async (hook, run, token) =>
            {
                var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hook.HookEnabled += (_, _) => enabled.TrySetResult();
                Task running = run();
                if (await Task.WhenAny(running, enabled.Task).ConfigureAwait(false) == running)
                {
                    await running.ConfigureAwait(false);
                    throw new InvalidOperationException("The desktop input hook stopped before replay began.");
                }

                using var simulator = createSimulator();
                await Task.Delay(preparationTime, token).ConfigureAwait(false);
                var clock = Stopwatch.StartNew();
                long lookupMilliseconds = 0;
                var keys = new HashSet<KeyCode>();
                var buttons = new HashSet<MouseButton>();
                int offsetX = 0;
                int offsetY = 0;
                try
                {
                    for (int i = 0; i < recording.Events.Count; i++)
                    {
                        var input = recording.Events[i];
                        // Earlier recordings may include releases for presses that were never captured.
                        if ((input.Kind == GuiInputKind.KeyUp && !keys.Contains((KeyCode)input.Key)) ||
                            (input.Kind == GuiInputKind.MouseUp && !buttons.Contains((MouseButton)input.Button)))
                            continue;

                        long remaining = input.Milliseconds - (clock.ElapsedMilliseconds - lookupMilliseconds);
                        while (remaining > 0)
                        {
                            await Task.Delay((int)Math.Min(int.MaxValue, remaining), token).ConfigureAwait(false);
                            remaining = input.Milliseconds - (clock.ElapsedMilliseconds - lookupMilliseconds);
                        }
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (input.Target is { } target)
                            {
                                // Accessibility providers may need to call the app's own GTK thread.
                                long lookupStart = clock.ElapsedMilliseconds;
                                await WaitForTargetAsync(() =>
                                {
                                    if (input.Kind == GuiInputKind.KeyDown)
                                        RestoreFocus(target);
                                    else
                                    {
                                        var point = ResolveTarget(target, input.Kind == GuiInputKind.Wheel);
                                        offsetX = point.X - input.X;
                                        offsetY = point.Y - input.Y;
                                    }
                                }, token).ConfigureAwait(false);
                                lookupMilliseconds += clock.ElapsedMilliseconds - lookupStart;
                                token.ThrowIfCancellationRequested();
                            }
                            else if (input.Kind == GuiInputKind.MouseDown)
                            {
                                offsetX = 0;
                                offsetY = 0;
                            }
                            Simulate(simulator, input, offsetX, offsetY, keys, buttons);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new InvalidOperationException($"GUI event {i + 1} could not replay. {ex.Message}", ex);
                        }
                    }
                }
                finally
                {
                    foreach (var key in keys)
                        simulator.SimulateKeyRelease(key);
                    foreach (var button in buttons)
                        simulator.SimulateMouseRelease(button);
                }
                return true;
            }, promptUserIfDisabled: promptUserIfDisabled).ConfigureAwait(false);
        }

        private static async Task WaitForTargetAsync(Action resolve, CancellationToken token)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    await Task.Run(resolve, token).ConfigureAwait(false);
                    return;
                }
                catch (GuiTargetNotReadyException) when (elapsed.Elapsed < TargetReadyTimeout)
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
            }
        }

        private static bool CanResolveTarget(GuiElementBackend backend, GuiInputKind kind) => backend switch
        {
            GuiElementBackend.WindowsUiAutomation => OperatingSystem.IsWindows(),
            GuiElementBackend.MacAccessibility => OperatingSystem.IsMacOS(),
            GuiElementBackend.LinuxAtSpi => OperatingSystem.IsLinux() &&
                (kind == GuiInputKind.KeyDown || LinuxGuiElements.HasX11Display),
            _ => false
        };

        private static string BackendName(GuiElementBackend backend) => backend switch
        {
            GuiElementBackend.MacAccessibility => "macOS Accessibility",
            GuiElementBackend.LinuxAtSpi => "Linux AT-SPI",
            _ => "Windows UI Automation"
        };

        private static GuiElementTarget? CaptureFocusedTarget()
        {
            if (OperatingSystem.IsWindows())
                return WindowsGuiElements.CaptureFocus();
            if (OperatingSystem.IsMacOS())
                return MacGuiElements.CaptureFocus();
            if (OperatingSystem.IsLinux())
                return LinuxGuiElements.CaptureFocus();
            return null;
        }

        private static void RestoreFocus(GuiElementTarget target)
        {
            if (target.Backend == GuiElementBackend.WindowsUiAutomation && OperatingSystem.IsWindows())
                WindowsGuiElements.Focus(target);
            else if (target.Backend == GuiElementBackend.MacAccessibility && OperatingSystem.IsMacOS())
                MacGuiElements.Focus(target);
            else if (target.Backend == GuiElementBackend.LinuxAtSpi && OperatingSystem.IsLinux())
                LinuxGuiElements.Focus(target);
            else
                throw new PlatformNotSupportedException($"{BackendName(target.Backend)} focus is unavailable on this system.");
        }

        private static GuiElementTarget? CaptureTarget(short x, short y, bool wheel, bool retryNewWindow)
        {
            if (OperatingSystem.IsWindows())
                return WindowsGuiElements.Capture(x, y, wheel);
            if (OperatingSystem.IsMacOS())
                return MacGuiElements.Capture(x, y, wheel);
            if (OperatingSystem.IsLinux() && LinuxGuiElements.HasX11Display)
                return LinuxGuiElements.Capture(x, y, wheel, retryNewWindow);
            return null;
        }

        private static (int X, int Y) ResolveTarget(GuiElementTarget target, bool wheel)
        {
            if (target.Backend == GuiElementBackend.WindowsUiAutomation && OperatingSystem.IsWindows())
                return WindowsGuiElements.Resolve(target, wheel);
            if (target.Backend == GuiElementBackend.MacAccessibility && OperatingSystem.IsMacOS())
                return MacGuiElements.Resolve(target, wheel);
            if (target.Backend == GuiElementBackend.LinuxAtSpi && OperatingSystem.IsLinux() && LinuxGuiElements.HasX11Display)
                return LinuxGuiElements.Resolve(target, wheel);
            throw new PlatformNotSupportedException($"{BackendName(target.Backend)} is unavailable on this system.");
        }

        private LinuxBackend GetLinuxBackend() => OperatingSystem.IsLinux() && hookProvider == null
            ? UioHookProvider.Instance.GetLoadedLinuxBackend()
            : LinuxBackend.None;

        private static bool UsesLibinput(LinuxBackend backend) => backend is LinuxBackend.X11 or LinuxBackend.Wayland;

        internal static short GetMacScrollPixels(MouseWheelEventData wheel)
        {
            // SharpHook 8.0.3 encodes trackpad pixels multiplied by the source's pixels per line.
            // For a wheel mouse it encodes fixed-point lines times pixels per line and an extra factor of 100.
            double scale = wheel.Type == MouseWheelScrollType.BlockScroll ? Math.Max(1, (int)wheel.Delta) : 100d;
            return (short)Math.Round(wheel.Rotation / scale, MidpointRounding.AwayFromZero);
        }

        private async Task<T> WithHookAsync<T>(Func<SimpleGlobalHook, Func<Task>, CancellationToken, Task<T>> operation,
            CancellationToken stopToken = default, bool promptUserIfDisabled = false, bool cancelOnHookExit = true)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            lock (sync)
            {
                if (active != null)
                    throw new InvalidOperationException("Finish the current GUI recording or replay first.");
                active = lifetime;
            }

            try
            {
                if (OperatingSystem.IsMacOS() && hookProvider == null)
                    MacGuiElements.EnsureAccess(promptUserIfDisabled);

                if (OperatingSystem.IsLinux() && hookProvider == null)
                {
                    var provider = UioHookProvider.Instance;
                    if (provider.GetLoadedLinuxBackend() == LinuxBackend.None)
                    {
                        if (LinuxGuiElements.SessionType == "x11")
                            Check(provider.SetLinuxMode(LinuxMode.XRecord));
                        else if (LinuxGuiElements.SessionType == "wayland")
                            Check(provider.SetLinuxMode(LinuxMode.Wayland));
                    }
                }

                var providerLifetime = new HookProviderLifetime(hookProvider ?? UioHookProvider.Instance);
                using var hook = new SimpleGlobalHook(providerLifetime);
                hook.KeyPressed += (_, e) =>
                {
                    if (e.Data.KeyCode != KeyCode.VcF12 || (e.IsEventSimulated && !UsesLibinput(GetLinuxBackend())))
                        return;
                    e.SuppressEvent = true;
                    RequestStop();
                };
                hook.KeyReleased += (_, e) =>
                {
                    if (e.Data.KeyCode == KeyCode.VcF12)
                        e.SuppressEvent = true;
                };
                void RequestStop() => ThreadPool.QueueUserWorkItem(_ =>
                {
                    lock (sync)
                        if (ReferenceEquals(active, lifetime))
                            lifetime.Cancel();
                });

                Task? running = null;
                Task Run()
                {
                    var started = hook.RunAsync(GlobalHookType.All, true);
                    running = started;
                    if (cancelOnHookExit)
                        _ = started.ContinueWith(_ => RequestStop(), CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return started;
                }

                try
                {
                    return await operation(hook, Run, lifetime.Token).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (running != null)
                        {
                            if (!running.IsCompleted)
                                hook.Stop();
                            // Replay may observe cancellation before it observes the native failure.
                            await running.ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        // SharpHook completes its run task before unregistering the shared native callback.
                        if (running is { IsCompleted: true })
                            await providerLifetime.Detached.ConfigureAwait(false);
                    }
                }
            }
            catch (HookException ex) when (GetMacInputError(ex.Result) is { } detail)
            {
                if (OperatingSystem.IsMacOS() && hookProvider == null && promptUserIfDisabled &&
                    ex.Result == UioHookResult.ErrorCreateEventPort)
                    MacGuiElements.RequestInputMonitoringIfNeeded();
                throw new InvalidOperationException(detail, ex);
            }
            catch (HookException ex) when (OperatingSystem.IsLinux() && hookProvider == null)
            {
                string? detail = ex.Result switch
                {
                    UioHookResult.ErrorLinuxLoadBackend when LinuxGuiElements.HasX11Display =>
                        "The X11 input hook could not load. Check that the X11 runtime libraries are installed, including libXt and libXtst.",
                    UioHookResult.ErrorLinuxLoadBackend =>
                        "The Wayland input hook could not load. Check that the libinput and Wayland client runtime libraries are installed.",
                    UioHookResult.ErrorXRecordNotFound => "The current X11 display does not provide the XRecord extension.",
                    UioHookResult.ErrorLinuxOpenWaylandDisplay =>
                        "BioGTK could not connect to Wayland. Open BioGTK from your desktop session to record or play GUI input.",
                    UioHookResult.ErrorLinuxNoInputDevices when !LinuxGuiElements.HasX11Display =>
                        "Wayland recording needs read access to a keyboard or mouse in /dev/input. If your desktop offers an X11 session, you can sign in to it and record there.",
                    UioHookResult.ErrorLinuxNoInputDevices =>
                        "The input hook could not read a keyboard or mouse in /dev/input.",
                    UioHookResult.ErrorLinuxOpenUinput =>
                        "GUI playback needs write access to /dev/uinput to send mouse and keyboard events.",
                    UioHookResult.ErrorLinuxCreateUinputDevice =>
                        "Linux could not create the virtual mouse and keyboard for playback.",
                    _ => null
                };
                if (detail == null)
                    throw;
                throw new InvalidOperationException(detail, ex);
            }
            finally
            {
                lock (sync)
                    active = null;
            }
        }

        private sealed class HookProviderLifetime(IGlobalHookProvider provider) : IGlobalHookProvider
        {
            private readonly TaskCompletionSource detached = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Detached => detached.Task;

            public bool KeyTypedEnabled { get => provider.KeyTypedEnabled; set => provider.KeyTypedEnabled = value; }
            public UioHookResult Run() => provider.Run();
            public UioHookResult RunKeyboard() => provider.RunKeyboard();
            public UioHookResult RunMouse() => provider.RunMouse();
            public UioHookResult Stop() => provider.Stop();

            public void SetDispatchProc(DispatchProc? dispatch, nint data)
            {
                provider.SetDispatchProc(dispatch, data);
                if (dispatch == null)
                    detached.TrySetResult();
            }
        }

        private static void Simulate(IEventSimulator simulator, GuiInput input, int offsetX, int offsetY,
            HashSet<KeyCode> keys, HashSet<MouseButton> buttons)
        {
            var key = (KeyCode)input.Key;
            var button = (MouseButton)input.Button;
            switch (input.Kind)
            {
                case GuiInputKind.Move:
                    Move();
                    break;
                case GuiInputKind.MoveRelative:
                    Check(simulator.SimulateMouseMovementRelative(input.X, input.Y));
                    break;
                case GuiInputKind.MouseDown:
                    if (input.HasPointerPosition)
                        Move();
                    Check(simulator.SimulateMousePress(button, Math.Max((ushort)1, input.Clicks)));
                    buttons.Add(button);
                    break;
                case GuiInputKind.MouseUp:
                    if (input.HasPointerPosition)
                        Move();
                    Check(simulator.SimulateMouseRelease(button, Math.Max((ushort)1, input.Clicks)));
                    buttons.Remove(button);
                    break;
                case GuiInputKind.Wheel:
                    if (input.HasPointerPosition)
                        Move();
                    Check(simulator.SimulateMouseWheel(input.Scroll,
                        input.Horizontal ? MouseWheelScrollDirection.Horizontal : MouseWheelScrollDirection.Vertical,
                        input.PageScroll ? MouseWheelScrollType.BlockScroll : MouseWheelScrollType.UnitScroll));
                    break;
                case GuiInputKind.KeyDown:
                    Check(simulator.SimulateKeyPress(key));
                    keys.Add(key);
                    break;
                case GuiInputKind.KeyUp:
                    Check(simulator.SimulateKeyRelease(key));
                    keys.Remove(key);
                    break;
            }

            void Move() => Check(simulator.SimulateMouseMovement(
                checked((short)(input.X + offsetX)), checked((short)(input.Y + offsetY))));
        }

        private static void Check(UioHookResult result)
        {
            if (result != UioHookResult.Success)
                throw new InvalidOperationException(GetMacInputError(result) ?? $"The desktop input backend returned {result}.");
        }

        private static string? GetMacInputError(UioHookResult result) => result switch
        {
            UioHookResult.ErrorAxApiDisabled => MacAccessibilityAccessMessage,
            UioHookResult.ErrorAxApiRevoked => "BioGTK lost Accessibility access. " + MacAccessibilityAccessMessage,
            UioHookResult.ErrorCreateEventPort =>
                "macOS could not start the desktop input hook. Open BioGTK from Finder and check Accessibility and Input Monitoring under System Settings → Privacy & Security.",
            _ => null
        };
    }

    internal sealed class GuiTargetNotReadyException(string message) : InvalidOperationException(message);
}
