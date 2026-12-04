#nullable enable

using System.Globalization;
using Gtk;
using SharpHook.Data;
using GuiInput = global::Automation.NET.GuiInput;
using GuiInputKind = global::Automation.NET.GuiInputKind;
using GuiRecording = global::Automation.NET.GuiRecording;

namespace BioGTK
{
    internal sealed class GuiRecordingEditor : Dialog
    {
        private readonly GuiRecordingEdits edits;
        private readonly ListStore rows = new(typeof(string), typeof(string), typeof(string), typeof(string));
        private readonly TreeView actions;
        private readonly Button up = new("Move up");
        private readonly Button down = new("Move down");
        private readonly Button remove = new("Remove");
        private readonly Button reduce = new("Reduce pointer movements");
        private readonly Widget apply;
        private readonly Label status = new() { Xalign = 0 };

        internal GuiRecordingEditor(Window owner, GuiRecording recording)
            : base("Edit GUI recording", owner, DialogFlags.Modal | DialogFlags.DestroyWithParent)
        {
            edits = new GuiRecordingEdits(recording);
            SetDefaultSize(660, 420);
            ContentArea.BorderWidth = 12;
            ContentArea.Spacing = 8;

            var controls = new Box(Orientation.Horizontal, 6);
            up.TooltipText = down.TooltipText = "Move the selected action to another position in the existing timeline.";
            foreach (var button in new[] { up, down, remove, reduce })
                controls.PackStart(button, false, false, 0);
            ContentArea.PackStart(controls, false, false, 0);

            actions = new TreeView(rows) { TooltipText = "Double-click a delay to edit it. Select multiple actions to remove them together." };
            actions.Selection.Mode = SelectionMode.Multiple;
            var delay = new CellRendererText { Editable = true };
            delay.Edited += (_, args) => EditDelay(args.Path, args.NewText);
            actions.AppendColumn("Delay (ms)", delay, "text", 0);
            actions.AppendColumn("Action", new CellRendererText(), "text", 1);
            actions.AppendColumn("Details", new CellRendererText(), "text", 2);
            var target = actions.AppendColumn("Target", new CellRendererText { Ellipsize = Pango.EllipsizeMode.End }, "text", 3);
            target.Expand = true;
            target.Resizable = true;

            var scroll = new ScrolledWindow { ShadowType = ShadowType.In };
            scroll.Add(actions);
            ContentArea.PackStart(scroll, true, true, 0);
            ContentArea.PackStart(status, false, false, 0);
            AddButton("_Cancel", ResponseType.Cancel);
            apply = AddButton("_Apply", ResponseType.Apply);
            DefaultResponse = ResponseType.Apply;

            actions.Selection.Changed += (_, _) => UpdateButtons();
            up.Clicked += (_, _) => MoveSelected(-1);
            down.Clicked += (_, _) => MoveSelected(1);
            remove.Clicked += (_, _) => RemoveSelected();
            reduce.Clicked += (_, _) => ReduceMovements();
            RefreshRows();
            ContentArea.ShowAll();
        }

        internal GuiRecording GetRecording() => edits.GetRecording();

        private void RefreshRows(int? selectedIndex = null)
        {
            rows.Clear();
            for (int i = 0; i < edits.Events.Count; i++)
            {
                var input = edits.Events[i];
                var (action, details) = Describe(input);
                var target = input.Target;
                string targetName = target == null ? "" : string.IsNullOrEmpty(target.Name) ? target.WindowName : target.Name;
                rows.AppendValues(edits.DelayAt(i).ToString(CultureInfo.CurrentCulture), action, details, targetName);
            }

            if (selectedIndex is int index)
            {
                using var path = new TreePath(index.ToString(CultureInfo.InvariantCulture));
                actions.Selection.SelectPath(path);
                actions.ScrollToCell(path, null, false, 0, 0);
            }

            status.Text = edits.Events.Count == 1 ? "1 action" : $"{edits.Events.Count} actions";
            UpdateButtons();
        }

        private int[] SelectedIndices()
        {
            var paths = actions.Selection.GetSelectedRows();
            var indices = new int[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                using var path = paths[i];
                indices[i] = path.Indices[0];
            }
            return indices;
        }

        private void UpdateButtons()
        {
            var selected = SelectedIndices();
            up.Sensitive = selected.Length == 1 && selected[0] > 0;
            down.Sensitive = selected.Length == 1 && selected[0] < edits.Events.Count - 1;
            remove.Sensitive = selected.Length > 0;
            reduce.Sensitive = edits.Events.Count > 1;
            apply.Sensitive = edits.Changed;
        }

        private void MoveSelected(int direction)
        {
            var selected = SelectedIndices();
            if (selected.Length != 1)
                return;
            int destination = selected[0] + direction;
            if (destination >= 0 && destination < edits.Events.Count)
            {
                edits.Swap(selected[0], destination);
                RefreshRows(destination);
            }
        }

        private void RemoveSelected()
        {
            var selected = SelectedIndices();
            if (selected.Length == 0)
                return;

            edits.Remove(selected);
            RefreshRows(edits.Events.Count == 0 ? null : Math.Min(selected.Min(), edits.Events.Count - 1));
        }

        private void ReduceMovements()
        {
            int removed = edits.ReduceMovements();
            if (removed > 0)
                RefreshRows();
            status.Text = removed == 0 ? "No pointer movements could be combined."
                : $"Removed {removed} pointer movements. {edits.Events.Count} actions remain.";
        }

        private void EditDelay(string path, string value)
        {
            if (!int.TryParse(path, out int index) || index < 0 || index >= edits.Events.Count)
                return;

            if (long.TryParse(value, out long delay) && edits.TrySetDelay(index, delay))
                RefreshRows(index);
            else
                status.Text = $"Enter a whole number from 0 to {edits.MaximumDelayAt(index)} milliseconds.";
        }

        private static (string Action, string Details) Describe(GuiInput input)
        {
            string position = $"{input.X}, {input.Y}";
            string pointerSuffix = input.HasPointerPosition ? $" at {position}" : "";

            return input.Kind switch
            {
                GuiInputKind.Move => ("Move pointer", position),
                GuiInputKind.MoveRelative => ("Move pointer (relative)", position),
                GuiInputKind.MouseDown => ("Press mouse button", DescribeButton()),
                GuiInputKind.MouseUp => ("Release mouse button", DescribeButton()),
                GuiInputKind.Wheel => ("Scroll", $"{input.Scroll} {(input.Horizontal ? "horizontal" : "vertical")}{pointerSuffix}"),
                GuiInputKind.KeyDown => ("Press key", KeyName(input.Key)),
                GuiInputKind.KeyUp => ("Release key", KeyName(input.Key)),
                _ => (input.Kind.ToString(), "")
            };

            string DescribeButton() => $"Button {input.Button}{pointerSuffix}" + (input.Clicks > 1 ? $" ({input.Clicks} clicks)" : "");
        }

        private static string KeyName(ushort key)
        {
            string name = ((KeyCode)key).ToString();
            return name.StartsWith("Vc", StringComparison.Ordinal) ? name[2..] : name;
        }
    }

    internal sealed class GuiRecordingEdits(GuiRecording recording)
    {
        private List<GuiInput> events = recording.Events.ToList();
        internal IReadOnlyList<GuiInput> Events => events;
        internal bool Changed { get; private set; }

        internal GuiRecording GetRecording() => new(events);

        internal long DelayAt(int index) => events[index].Milliseconds - (index == 0 ? 0 : events[index - 1].Milliseconds);

        internal long MaximumDelayAt(int index) => (long)TimeSpan.MaxValue.TotalMilliseconds - events[^1].Milliseconds + DelayAt(index);

        internal bool TrySetDelay(int index, long delay)
        {
            if (delay < 0 || delay > MaximumDelayAt(index))
                return false;

            long change = delay - DelayAt(index);
            if (change == 0)
                return true;

            for (int i = index; i < events.Count; i++)
                events[i] = events[i] with { Milliseconds = events[i].Milliseconds + change };
            Changed = true;
            return true;
        }

        internal void Swap(int first, int second)
        {
            // Move the actions between existing timeline positions.
            var firstAction = events[first];
            var secondAction = events[second];
            events[first] = secondAction with { Milliseconds = firstAction.Milliseconds };
            events[second] = firstAction with { Milliseconds = secondAction.Milliseconds };
            Changed = true;
        }

        internal void Remove(IEnumerable<int> indices)
        {
            foreach (int index in indices.OrderDescending())
                events.RemoveAt(index);
            Changed = true;
        }

        internal int ReduceMovements()
        {
            var compacted = GetRecording().CompactPointerMotion();
            int removed = events.Count - compacted.Events.Count;
            if (removed > 0)
            {
                events = compacted.Events.ToList();
                Changed = true;
            }
            return removed;
        }
    }
}
