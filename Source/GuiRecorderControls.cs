#nullable enable

using Gtk;
using GuiRecording = global::Automation.NET.GuiRecording;
using IOPath = System.IO.Path;

namespace BioGTK
{
    internal sealed class GuiRecorderControls : Box
    {
        internal static readonly TimeSpan PlaybackDelay = TimeSpan.FromSeconds(2);
        internal static string StopShortcut => OperatingSystem.IsMacOS() ? "F12 (hold Fn or Globe if needed)" : "F12";

        private readonly Window owner;
        private readonly Button start = new Button("Record GUI");
        private readonly Button play = new Button("Play");
        private readonly Button open = new Button("Open…");
        private readonly Button edit = new Button("Edit…");
        private readonly Button save = new Button("Save…");
        private readonly CheckButton keepMotion = new("Keep all pointer movements");
        private readonly Label status = new Label($"Record desktop mouse and keyboard input. Use Stop or press {StopShortcut} to finish.") { Xalign = 0, LineWrap = true };
        private GuiRecording? recording;
        private bool hasUnsavedRecording;

        internal GuiRecorderControls(Window owner) : base(Orientation.Vertical, 6)
        {
            this.owner = owner;
            BorderWidth = 6;
            var buttons = new Box(Orientation.Horizontal, 6);
            foreach (var button in new[] { start, play, open, edit, save })
                buttons.PackStart(button, false, false, 0);
            PackStart(buttons, false, false, 0);
            keepMotion.TooltipText = "Keep every pointer sample for workflows that depend on the exact movement path.";
            PackStart(keepMotion, false, false, 0);
            PackStart(status, false, false, 0);
            start.Clicked += async (_, _) => await RunAsync(capture: true);
            play.Clicked += async (_, _) => await RunAsync(capture: false);
            open.Clicked += (_, _) => ChooseFile(saving: false);
            edit.Clicked += (_, _) => EditRecording();
            save.Clicked += (_, _) => ChooseFile(saving: true);
            UpdateButtons();
        }

        private async Task RunAsync(bool capture)
        {
            var selected = recording;
            if (capture && !ConfirmReplacingUnsavedRecording())
                return;
            if (!capture && (selected == null || !ConfirmPlayback(owner, selected)))
                return;

            bool keepAllMovements = keepMotion.Active;
            UpdateButtons(busy: true);
            owner.Hide();
            GuiRecordingStopWindow? stopWindow = null;
            GuiRecording? captured = null;
            bool failed = false;
            string message;
            try
            {
                if (capture)
                {
                    stopWindow = new GuiRecordingStopWindow();
                    var inputReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var pending = App.GuiAutomation.RecordAsync(stopWindow.Token, () => stopWindow.PointerPress,
                        promptUserIfDisabled: true, inputReady: inputReady);
                    if (await Task.WhenAny(inputReady.Task, pending).ConfigureAwait(false) == inputReady.Task)
                    {
                        Application.Invoke((_, _) =>
                        {
                            if (!pending.IsCompleted)
                                stopWindow.ShowAll();
                        });
                    }
                    captured = await pending.ConfigureAwait(false);
                    if (!keepAllMovements)
                        captured = captured.CompactPointerMotion();
                    message = captured.Events.Count > 0 ? $"Recorded {captured.Events.Count} input events." : "No GUI input recorded.";
                }
                else
                {
                    await App.GuiAutomation.ReplayAsync(selected!, PlaybackDelay, promptUserIfDisabled: true)
                        .ConfigureAwait(false);
                    message = "GUI playback finished.";
                }
            }
            catch (OperationCanceledException)
            {
                message = "GUI playback stopped.";
            }
            catch (Exception ex)
            {
                failed = true;
                message = ex.Message;
                Console.Error.WriteLine(ex);
            }

            Application.Invoke((_, _) =>
            {
                if (stopWindow == null)
                    RestoreRecorder();
                else
                    stopWindow.Finish(RestoreRecorder);
            });

            void RestoreRecorder()
            {
                if (captured?.Events.Count > 0)
                {
                    recording = captured;
                    hasUnsavedRecording = true;
                    message = WithPointerInstructions(message, captured);
                }
                status.Text = message;
                UpdateButtons();
                owner.Show();
                owner.Present();
                if (failed)
                {
                    using var dialog = new MessageDialog(owner, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                        MessageType.Error, ButtonsType.Close, "{0}", message);
                    dialog.Title = capture ? "GUI Recording Failed" : "GUI Playback Failed";
                    dialog.Run();
                }
            }
        }

        internal static bool ConfirmPlayback(Window owner, GuiRecording selected)
        {
            if (!selected.NeedsPointerStart)
                return true;

            using var dialog = new MessageDialog(owner, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                MessageType.Info, ButtonsType.None,
                "After choosing Play, you have two seconds to place the pointer at the recording’s starting point. Press F12 to stop playback.");
            dialog.Title = "Play GUI recording";
            dialog.AddButton("_Cancel", ResponseType.Cancel);
            dialog.AddButton("_Play", ResponseType.Accept);
            dialog.DefaultResponse = ResponseType.Accept;
            return dialog.Run() == (int)ResponseType.Accept;
        }

        private void UpdateButtons(bool busy = false)
        {
            start.Sensitive = open.Sensitive = keepMotion.Sensitive = !busy;
            play.Sensitive = edit.Sensitive = !busy && recording?.Events.Count > 0;
            save.Sensitive = !busy && recording != null;
            play.TooltipText = recording?.NeedsPointerStart == true
                ? $"During the two-second countdown, place the pointer at the recording’s starting point. Press {StopShortcut} to stop."
                : $"Playback begins after two seconds. Press {StopShortcut} to stop.";
        }

        private void EditRecording()
        {
            if (recording is not { } selected)
                return;

            using var editor = new GuiRecordingEditor(owner, selected);
            if (editor.Run() != (int)ResponseType.Apply)
                return;

            recording = editor.GetRecording();
            hasUnsavedRecording = true;
            status.Text = WithPointerInstructions($"Edited recording. {recording.Events.Count} actions.", recording);
            UpdateButtons();
        }

        private static string WithPointerInstructions(string message, GuiRecording? selected) =>
            selected?.NeedsPointerStart == true
                ? $"{message}\nPlace the pointer at the recording’s starting point before playback. Pointer acceleration can change how far it moves."
                : message;

        private bool ConfirmReplacingUnsavedRecording()
        {
            if (!hasUnsavedRecording)
                return true;

            ResponseType response;
            using (var dialog = new MessageDialog(owner, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                MessageType.Question, ButtonsType.None, "Save the current GUI recording before replacing it?"))
            {
                dialog.Title = "Unsaved GUI recording";
                dialog.AddButton("_Cancel", ResponseType.Cancel);
                dialog.AddButton("_Discard", ResponseType.Reject);
                dialog.AddButton("_Save…", ResponseType.Accept);
                dialog.DefaultResponse = ResponseType.Cancel;
                response = (ResponseType)dialog.Run();
            }

            return response == ResponseType.Reject || (response == ResponseType.Accept && ChooseFile(saving: true));
        }

        private bool ChooseFile(bool saving)
        {
            if (saving && recording == null)
                return false;

            try
            {
                string? filename = SelectRecordingFile(saving);
                if (filename == null)
                    return false;

                if (saving)
                {
                    if (!RecordingLibrary.HasJsonExtension(filename))
                        filename += ".json";
                    bool replace = File.Exists(filename);
                    if (replace && !Recorder.ConfirmRecordingReplacement(owner, filename))
                        return false;
                    recording!.Save(filename, overwrite: replace);
                }
                else
                {
                    if (!ConfirmReplacingUnsavedRecording())
                        return false;
                    recording = GuiRecording.Load(filename);
                }
                hasUnsavedRecording = false;
                string message = saving ? $"Saved {IOPath.GetFileName(filename)}." : $"Loaded {IOPath.GetFileName(filename)}.";
                status.Text = WithPointerInstructions(message, recording);
                UpdateButtons();
                return true;
            }
            catch (Exception ex)
            {
                status.Text = ex.Message;
                return false;
            }
        }

        private string? SelectRecordingFile(bool saving)
        {
            using var chooser = new FileChooserDialog(saving ? "Save GUI recording" : "Open GUI recording", owner,
                saving ? FileChooserAction.Save : FileChooserAction.Open,
                "_Cancel", ResponseType.Cancel, saving ? "_Save" : "_Open", ResponseType.Accept);
            var filter = new FileFilter { Name = "GUI recordings (*.json)" };
            filter.AddPattern("*.json");
            chooser.AddFilter(filter);

            string directory = GuiAutomation.RecordingsDirectory;
            if (saving)
            {
                try
                {
                    Directory.CreateDirectory(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Unable to create the GUI recordings folder: {ex.Message}");
                    directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    chooser.ExtraWidget = new Label("The default recordings folder is unavailable. Choose where to save this recording.")
                    {
                        Xalign = 0,
                        LineWrap = true,
                        Visible = true
                    };
                }
            }
            if (Directory.Exists(directory))
                chooser.SetCurrentFolder(directory);
            if (saving)
                chooser.CurrentName = "gui-recording.json";

            return chooser.Run() == (int)ResponseType.Accept ? chooser.Filename : null;
        }
    }
}
