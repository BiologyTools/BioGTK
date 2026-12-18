using System;
using System.IO;
using Gtk;

namespace BioGTK;

internal static class SettingsDialog
{
    private const string ConfirmImageCloseKey = "ConfirmImageViewClose";

    internal static bool ConfirmImageViewClose =>
        !bool.TryParse(BioLib.Settings.GetSettings(ConfirmImageCloseKey), out bool confirm) || confirm;

    internal static void AddMenuItem(MenuBar menuBar, Window owner)
    {
        if (menuBar.Children.FirstOrDefault() is not MenuItem { Submenu: Menu fileMenu })
            return;

        var item = new MenuItem("Settings…");
        item.Activated += (_, _) => Show(owner);
        fileMenu.Append(new SeparatorMenuItem());
        fileMenu.Append(item);
        fileMenu.ShowAll();
    }

    private static void Show(Window owner)
    {
        using var dialog = new Dialog("Settings", owner, DialogFlags.Modal | DialogFlags.DestroyWithParent,
            "_Cancel", ResponseType.Cancel, "_Save", ResponseType.Accept);
        dialog.Resizable = false;
        dialog.DefaultResponse = ResponseType.Accept;
        var confirm = new CheckButton("Ask before closing an image window with unsaved changes")
        {
            Active = ConfirmImageViewClose
        };
        var help = new Label("If unchecked, closing an image window discards its unsaved changes. Closing the workspace or quitting BioGTK still prompts you to save.")
        {
            Xalign = 0,
            Wrap = true,
            MaxWidthChars = 60
        };
        dialog.ContentArea.BorderWidth = 12;
        dialog.ContentArea.Spacing = 8;
        dialog.ContentArea.PackStart(confirm, false, false, 0);
        dialog.ContentArea.PackStart(help, false, false, 0);
        dialog.ShowAll();

        try
        {
            while (dialog.Run() == (int)ResponseType.Accept)
            {
                if (confirm.Active == ConfirmImageViewClose)
                    return;

                string previous = BioLib.Settings.GetSettings(ConfirmImageCloseKey);
                BioLib.Settings.AddSettings(ConfirmImageCloseKey, confirm.Active.ToString());
                try
                {
                    BioLib.Settings.Save();
                    return;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    BioLib.Settings.AddSettings(ConfirmImageCloseKey, previous);
                    using var message = new MessageDialog(dialog, DialogFlags.Modal, MessageType.Error, ButtonsType.Ok,
                        "{0}", error.Message);
                    message.Title = "Could not save settings";
                    try { message.Run(); }
                    finally { message.Destroy(); }
                }
            }
        }
        finally { dialog.Destroy(); }
    }
}
