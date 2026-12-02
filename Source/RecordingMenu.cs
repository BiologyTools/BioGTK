#nullable enable

using Gtk;

namespace BioGTK
{
    internal static class RecordingMenu
    {
        internal static void AddGuiTo(MenuItem run, Window parent)
        {
            AddTo(run, parent, "GUI Recordings", App.GuiAutomation.GetSavedRecordingNames, async name =>
            {
                var recording = App.GuiAutomation.LoadSavedRecording(name);
                if (GuiRecorderControls.ConfirmPlayback(parent, recording))
                    await App.GuiAutomation.ReplayAsync(recording, GuiRecorderControls.PlaybackDelay, promptUserIfDisabled: true);
            }, Recorder.ShowRecorder);
        }

        internal static void AddTo(MenuItem run, Window parent, string label,
            Func<IReadOnlyList<string>> getNames, Func<string, Task> play, System.Action? openRecorder = null)
        {
            var runMenu = run.Submenu as Menu ?? new Menu();
            run.Submenu = runMenu;
            var recordings = new MenuItem(label);
            var menu = new Menu();
            recordings.Submenu = menu;
            runMenu.Append(recordings);
            if (openRecorder != null)
            {
                var open = new MenuItem("Open GUI Recorder…");
                open.Activated += (_, _) => openRecorder();
                menu.Append(open);
                menu.Append(new SeparatorMenuItem());
            }

            int savedItemsStart = menu.Children.Length;
            IReadOnlyList<string>? displayedNames = null;
            string? displayedEmptyText = null;
            recordings.Selected += (_, _) => Refresh();
            Refresh();
            runMenu.ShowAll();

            void Refresh()
            {
                IReadOnlyList<string> names;
                string emptyText = "No saved recordings";
                try
                {
                    names = getNames();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    names = Array.Empty<string>();
                    emptyText = "Recordings folder unavailable";
                    Console.Error.WriteLine(ex.Message);
                }

                if (displayedNames != null && displayedNames.SequenceEqual(names) && displayedEmptyText == emptyText)
                    return;

                foreach (Widget child in menu.Children.Skip(savedItemsStart))
                    child.Destroy();
                displayedNames = names;
                displayedEmptyText = emptyText;

                if (names.Count == 0)
                    menu.Append(new MenuItem(emptyText) { Sensitive = false });

                foreach (string name in names)
                {
                    var item = new MenuItem(name);
                    item.Activated += async (_, _) =>
                    {
                        try
                        {
                            await play(name);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (Exception ex)
                        {
                            Application.Invoke((_, _) =>
                            {
                                using var dialog = new MessageDialog(parent, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                                    MessageType.Error, ButtonsType.Close, "{0}", ex.Message);
                                dialog.Run();
                            });
                        }
                    };
                    menu.Append(item);
                }
                menu.ShowAll();
            }
        }
    }
}
