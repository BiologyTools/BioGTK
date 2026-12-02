#nullable enable

using System.Text.Json;
using SharpHook.Data;

namespace BioGTK
{
    public enum GuiInputKind { Move, MoveRelative, MouseDown, MouseUp, Wheel, KeyDown, KeyUp }

    public enum GuiElementBackend { WindowsUiAutomation, MacAccessibility, LinuxAtSpi }

    public sealed record GuiElementPathSegment(string Role, string Identifier, string Name, int Index);

    public sealed record GuiElementTarget(string ProcessName, string WindowName, string AutomationId,
        string Name, string ClassName, int ControlType, int Index, int OffsetX, int OffsetY,
        GuiElementBackend Backend = GuiElementBackend.WindowsUiAutomation,
        IReadOnlyList<GuiElementPathSegment>? AccessibilityPath = null)
    {
        internal const int MaximumPathLength = 64;

        internal bool IsValid =>
            !string.IsNullOrWhiteSpace(ProcessName) && WindowName != null &&
            AutomationId != null && Name != null && ClassName != null && Index >= 0 &&
            (Backend switch
            {
                GuiElementBackend.WindowsUiAutomation => ControlType > 0 && AccessibilityPath == null,
                GuiElementBackend.MacAccessibility => HasValidPath && (AccessibilityPath![0].Role is "AXWindow" or "AXMenuBar"),
                GuiElementBackend.LinuxAtSpi => HasValidPath,
                _ => false
            });

        private bool HasValidPath =>
            AccessibilityPath is { Count: > 0 and <= MaximumPathLength } &&
            AccessibilityPath.All(segment => segment != null && !string.IsNullOrWhiteSpace(segment.Role) &&
                segment.Identifier != null && segment.Name != null && segment.Index >= 0);
    }

    public sealed record GuiInput(GuiInputKind Kind, long Milliseconds, short X = 0, short Y = 0,
        ushort Key = 0, ushort Button = 0, short Scroll = 0, bool Horizontal = false,
        bool HasPointerPosition = true, bool PageScroll = false, GuiElementTarget? Target = null, ushort Clicks = 1);

    public sealed class GuiRecording
    {
        private sealed record FileFormat(int Version, IReadOnlyList<GuiInput> Events);

        public IReadOnlyList<GuiInput> Events { get; }

        internal bool NeedsPointerStart => Events.Any(input => input.Kind == GuiInputKind.MoveRelative ||
            ((input.Kind is GuiInputKind.MouseDown or GuiInputKind.MouseUp or GuiInputKind.Wheel) && !input.HasPointerPosition));

        public GuiRecording(IEnumerable<GuiInput> events)
        {
            ArgumentNullException.ThrowIfNull(events);
            var snapshot = events.ToArray();
            long previous = 0;
            for (int i = 0; i < snapshot.Length; i++)
            {
                var input = snapshot[i];
                if (input == null || !Enum.IsDefined(input.Kind) || input.Milliseconds < previous ||
                    input.Milliseconds > (long)TimeSpan.MaxValue.TotalMilliseconds ||
                    ((input.Kind is GuiInputKind.KeyDown or GuiInputKind.KeyUp) && input.Key == (ushort)KeyCode.VcF12) ||
                    (input.Target != null && !HasValidTarget(input)))
                    throw new InvalidDataException("The file contains an invalid GUI input event.");
                if (input.Target is { AccessibilityPath: { } path } target)
                    snapshot[i] = input with { Target = target with { AccessibilityPath = Array.AsReadOnly(path.ToArray()) } };
                previous = input.Milliseconds;
            }
            Events = Array.AsReadOnly(snapshot);
        }

        private static bool HasValidTarget(GuiInput input) => input.Target is { IsValid: true } &&
            ((input.Kind is GuiInputKind.MouseDown or GuiInputKind.MouseUp or GuiInputKind.Wheel) && input.HasPointerPosition ||
             input.Kind == GuiInputKind.KeyDown);

        public static GuiRecording Load(string path)
        {
            using var stream = File.OpenRead(path);
            var file = JsonSerializer.Deserialize<FileFormat>(stream);
            if (file is not { Version: 1, Events: not null })
                throw new InvalidDataException("The file is not a supported GUI recording.");
            return new GuiRecording(file.Events);
        }

        public void Save(string path) => Save(path, overwrite: true);

        internal void Save(string path, bool overwrite)
        {
            path = Path.GetFullPath(path);
            string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    JsonSerializer.Serialize(stream, new FileFormat(1, Events),
                        new JsonSerializerOptions { WriteIndented = true });
                File.Move(temporary, path, overwrite);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
