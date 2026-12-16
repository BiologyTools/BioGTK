#nullable enable

using Gtk;

namespace BioGTK;

internal static class AnnotationHistoryUi
{
    internal static void AddMenu(MenuBar menuBar)
    {
        var menu = new Menu();
        AddItems(menu);
        var edit = new MenuItem("_Edit") { Submenu = menu };
        menuBar.Insert(edit, 1);
        edit.ShowAll();
    }

    internal static void AddItems(Menu menu)
    {
        var undo = new MenuItem("Undo");
        var redo = new MenuItem("Redo");
        undo.Activated += (_, _) => Apply(redo: false);
        redo.Activated += (_, _) => Apply(redo: true);
        var separator = new SeparatorMenuItem();
        menu.Prepend(separator);
        menu.Prepend(redo);
        menu.Prepend(undo);
        menu.Mapped += (_, _) =>
        {
            App.tools?.FinishAnnotationGesture();
            var image = ImageView.SelectedImage;
            var history = image == null ? null : AnnotationHistory.For(image);
            undo.Sensitive = history?.CanUndo == true;
            redo.Sensitive = history?.CanRedo == true;
            string primary = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl+";
            undo.Label = $"Undo {history?.UndoDescription ?? ""} ({primary}Z)";
            redo.Label = $"Redo {history?.RedoDescription ?? ""} ({primary}Shift+Z)";
        };
        undo.Show();
        redo.Show();
        separator.Show();
    }

    internal static bool HandleShortcut(Window window, KeyPressEventArgs args)
    {
        // Let text entries and numeric editors keep their own editing shortcuts.
        for (Widget? focus = window.Focus; focus != null; focus = focus.Parent)
            if (focus is Entry or TextView)
                return false;

        if (!TryGetAction(args.Event.Key, args.Event.State, OperatingSystem.IsMacOS(), out bool redo))
            return false;
        Apply(redo);
        args.RetVal = true;
        return true;
    }

    internal static bool TryGetAction(Gdk.Key key, Gdk.ModifierType state, bool macOS, out bool redo)
    {
        redo = false;
        var primary = macOS
            ? Gdk.ModifierType.MetaMask | Gdk.ModifierType.SuperMask
            : Gdk.ModifierType.ControlMask;
        if ((state & primary) == 0 || (state & Gdk.ModifierType.Mod1Mask) != 0)
            return false;
        bool z = key is Gdk.Key.z or Gdk.Key.Z;
        bool y = key is Gdk.Key.y or Gdk.Key.Y;
        if (!z && !y)
            return false;
        redo = y || (state & Gdk.ModifierType.ShiftMask) != 0;
        return true;
    }

    private static void Apply(bool redo)
    {
        App.tools?.FinishAnnotationGesture();
        var image = ImageView.SelectedImage;
        if (image == null)
            return;
        var history = AnnotationHistory.For(image);
        try
        {
            if (!(redo ? history.Redo() : history.Undo()))
                return;
        }
        catch (Exception error) { ImageCommandHistory.ReportError(error); return; }
        App.tools?.ResetAnnotationGesture();
        ImageView.RefreshAnnotationHistory(ImageView.SelectedImage ?? image);
        App.roiManager?.RefreshAfterHistory();
    }
}
