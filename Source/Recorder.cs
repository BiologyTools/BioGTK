#nullable enable annotations

using Gtk;
using Gdk;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.IO;
using IOPath = System.IO.Path;

namespace BioGTK
{
    
    public class Recorder : Gtk.Window
    {
        #region Properties
        private Builder _builder;
        private readonly Button recordActionsButton = new Button("Start recording");
        private readonly Button replayActionsButton = new Button("Replay");
        private readonly Button openRecordingButton = new Button("Open…");
        private readonly Button saveRecordingButton = new Button("Save…");
        private readonly Label automationStatus = new Label
        {
            Xalign = 0,
            LineWrap = true
        };
        private Automation.Recording? recording;
#pragma warning disable 649

        [Builder.Object]
        private Gtk.Button clearBut;
        [Builder.Object]
        private Gtk.Button copyBut;
        [Builder.Object]
        private Gtk.CheckButton internalBox;
        [Builder.Object]
        private Gtk.TextView textBox;
        public bool Internal
        {
            get
            {
                return internalBox.Active;
            }
        }
#pragma warning restore 649

        #endregion

        #region Constructors / Destructors

        /// > Create a new instance of the Recorder class
        /// 
        /// @return A new instance of the Recorder class.
        public static Recorder Create()
        {
            using var gladeStream = File.OpenRead(IOPath.Combine(AppContext.BaseDirectory, "Glade", "Recorder.glade"));
            Builder builder = new Builder(gladeStream);
            return new Recorder(builder, builder.GetObject("recorderWindow").Handle);
        }

        internal static void ShowRecorder()
        {
            App.recorder.Show();
            App.recorder.Present();
        }

        /* The constructor for the class. */
        protected Recorder(Builder builder, IntPtr handle) : base(handle)
        {
            _builder = builder;
            builder.Autoconnect(this);
            var layout = (Box)Child;
            AddAutomationControls(layout);
            var guiControls = new GuiRecorderControls(this);
            layout.PackStart(guiControls, false, false, 0);
            layout.ReorderChild(guiControls, 0);
            guiControls.ShowAll();
            SetupHandlers();
            App.ApplyStyles(this);
        }

     
        #endregion

        #region Handlers

        private void AddAutomationControls(Box layout)
        {
            var controls = new Box(Orientation.Horizontal, 6);
            controls.PackStart(recordActionsButton, false, false, 0);
            controls.PackStart(replayActionsButton, false, false, 0);
            controls.PackStart(openRecordingButton, false, false, 0);
            controls.PackStart(saveRecordingButton, false, false, 0);

            var panel = new Box(Orientation.Vertical, 6) { BorderWidth = 6 };
            panel.PackStart(controls, false, false, 0);
            panel.PackStart(automationStatus, false, false, 0);
            var viewerControls = new Expander("Viewer workflow");
            viewerControls.Add(panel);
            layout.PackStart(viewerControls, false, false, 0);
            layout.ReorderChild(viewerControls, 0);
            viewerControls.ShowAll();

            recordActionsButton.Clicked += (_, _) => ToggleAutomationRecording();
            replayActionsButton.Clicked += async (_, _) => await ReplayAutomationAsync();
            openRecordingButton.Clicked += (_, _) => ChooseRecordingFile(saving: false);
            saveRecordingButton.Clicked += (_, _) => ChooseRecordingFile(saving: true);
            UpdateAutomationControls("Record zoom, pan, display mode, and Z, C, and T changes.");
        }

        private void UpdateAutomationControls(string? status = null)
        {
            bool isRecording = App.Automation.IsRecording;
            recordActionsButton.Label = isRecording ? "Stop recording" : "Start recording";
            replayActionsButton.Sensitive = !isRecording && recording?.Actions.Count > 0;
            openRecordingButton.Sensitive = !isRecording;
            saveRecordingButton.Sensitive = replayActionsButton.Sensitive;
            if (status != null)
                automationStatus.Text = status;
        }

        private void ToggleAutomationRecording()
        {
            try
            {
                if (App.Automation.IsRecording)
                {
                    var completed = App.Automation.StopRecording();
                    if (completed.Actions.Count > 0)
                        recording = completed;
                    UpdateAutomationControls(completed.Actions.Count > 0
                        ? $"Recorded {DescribeRecording(completed)}."
                        : "No viewer actions recorded.");
                }
                else
                {
                    App.Automation.StartRecording();
                    UpdateAutomationControls("Recording changes to open images.");
                }
            }
            catch (InvalidOperationException ex)
            {
                UpdateAutomationControls(ex.Message);
            }
        }

        private async Task ReplayAutomationAsync()
        {
            if (recording is not { } selected)
                return;

            recordActionsButton.Sensitive = replayActionsButton.Sensitive =
                openRecordingButton.Sensitive = saveRecordingButton.Sensitive = false;
            try
            {
                await App.Automation.RunRecordingAsync(selected);
                UpdateAutomationControls($"Replayed {DescribeRecording(selected)}.");
            }
            catch (Exception ex)
            {
                UpdateAutomationControls(ex.Message);
            }
            finally
            {
                recordActionsButton.Sensitive = true;
            }
        }

        private void ChooseRecordingFile(bool saving)
        {
            using var chooser = new FileChooserDialog(
                saving ? "Save automation recording" : "Open automation recording", this,
                saving ? FileChooserAction.Save : FileChooserAction.Open,
                "_Cancel", ResponseType.Cancel, saving ? "_Save" : "_Open", ResponseType.Accept);
            var filter = new FileFilter { Name = "Automation recordings (*.json)" };
            filter.AddPattern("*.json");
            chooser.AddFilter(filter);
            try
            {
                string recordingsDirectory = App.Automation.Recordings.DirectoryPath;
                if (saving)
                {
                    try
                    {
                        Directory.CreateDirectory(recordingsDirectory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"Unable to create the recordings folder: {ex.Message}");
                    }
                }
                if (Directory.Exists(recordingsDirectory))
                    chooser.SetCurrentFolder(recordingsDirectory);
                if (saving)
                    chooser.CurrentName = "recording.json";

                if (chooser.Run() != (int)ResponseType.Accept)
                    return;
                string path = chooser.Filename;
                chooser.Hide();
                if (saving)
                {
                    if (!RecordingLibrary.HasJsonExtension(path))
                        path += ".json";
                    bool replace = File.Exists(path);
                    if (replace && !ConfirmRecordingReplacement(this, path))
                        return;
                    recording?.Save(path, overwrite: replace);
                    UpdateAutomationControls($"Saved {IOPath.GetFileName(path)}.");
                }
                else
                {
                    recording = Automation.Recording.Load(path);
                    UpdateAutomationControls($"Loaded {IOPath.GetFileName(path)} with {DescribeRecording(recording)}.");
                }
            }
            catch (Exception ex)
            {
                UpdateAutomationControls(ex.Message);
            }
            finally
            {
                chooser.Destroy();
            }
        }

        internal static bool ConfirmRecordingReplacement(Gtk.Window owner, string path)
        {
            using var confirm = new MessageDialog(owner, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                MessageType.Question, ButtonsType.YesNo, "{0}", $"Replace the existing recording “{IOPath.GetFileName(path)}”?");
            confirm.DefaultResponse = ResponseType.No;
            return confirm.Run() == (int)ResponseType.Yes;
        }

        private static string DescribeRecording(Automation.Recording recording) =>
            recording.Actions.Count == 1 ? "1 action" : $"{recording.Actions.Count} actions";

        /// It sets up the event handlers for the delete event and the clear button.
        protected void SetupHandlers()
        {
            clearBut.Clicked += ClearBut_Clicked;
            copyBut.Clicked += CopyBut_Clicked;
            internalBox.Activated += InternalBox_Activated;
            this.FocusInEvent += Recorder_FocusActivated;
            this.DeleteEvent += Recorder_DeleteEvent;
        }

        private void InternalBox_Activated(object sender, EventArgs e)
        {
            if (internalBox.Active)
                BioLib.Recorder.Internal = true;
            else
                BioLib.Recorder.Internal = false;
        }

        private void CopyBut_Clicked(object sender, EventArgs e)
        {
            // Get the default clipboard
            Clipboard clipboard = Clipboard.Get(Gdk.Selection.Clipboard);
            string s = "";
            for (int i = 0; i < BioLib.Recorder.Lines.Length; i++)
            {
                s += BioLib.Recorder.Lines[i] + Environment.NewLine;
            }
            clipboard.Text = s;
        }

        /// The function is called when the user clicks the close button on the recorder window. It
        /// hides the recorder window instead of closing it
        /// 
        /// @param o The object that raised the event.
        /// @param DeleteEventArgs The event arguments.
        private void Recorder_DeleteEvent(object o, DeleteEventArgs args)
        {
            args.RetVal = true;
            Hide();
        }

       /// When the user clicks on the textbox, the textbox is populated with the log
       /// 
       /// @param sender The object that raised the event.
       /// @param EventArgs The event arguments.
        private void Recorder_FocusActivated(object sender, EventArgs e)
        {
            UpdateAutomationControls();
            textBox.Buffer.Text = "";
            for (int i = 0; i < BioLib.Recorder.Lines.Length; i++)
            {
                textBox.Buffer.Text += BioLib.Recorder.Lines[i] + Environment.NewLine;
            }
        }

        /// This function clears the textbox when the clear button is clicked
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void ClearBut_Clicked(object? sender, EventArgs e)
        {
            textBox.Buffer.Text = "";
            BioLib.Recorder.Clear();
        }
        #endregion

    }
}
