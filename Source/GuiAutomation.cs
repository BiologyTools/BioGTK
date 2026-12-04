#nullable enable

using DesktopAutomation = global::Automation.NET.GuiAutomation;
using GuiRecording = global::Automation.NET.GuiRecording;
using StopPress = global::Automation.NET.GuiAutomation.StopPress;

namespace BioGTK
{
    /// <summary>Provides GUI automation and the saved recordings in BioGTK's user data folder.</summary>
    public sealed class GuiAutomation
    {
        private readonly DesktopAutomation desktop = new();

        internal static string RecordingsDirectory => Path.Combine(AppStorage.UserDataDirectory, "GUI Recordings");

        public IReadOnlyList<string> GetSavedRecordingNames() => RecordingLibrary.GetNames(RecordingsDirectory);

        internal GuiRecording LoadSavedRecording(string name) =>
            GuiRecording.Load(RecordingLibrary.FindFile(RecordingsDirectory, name));

        public async Task RunSavedRecordingAsync(string name, TimeSpan preparationTime = default) =>
            await ReplayAsync(LoadSavedRecording(name), preparationTime).ConfigureAwait(false);

        public void Stop() => desktop.Stop();

        public Task<GuiRecording> RecordAsync() => desktop.RecordAsync();

        internal Task<GuiRecording> RecordAsync(CancellationToken stopToken, Func<StopPress?>? getStopPress,
            bool promptUserIfDisabled, TaskCompletionSource? inputReady) =>
            desktop.RecordAsync(stopToken, getStopPress, inputReady, promptUserIfDisabled);

        public Task ReplayAsync(GuiRecording recording, TimeSpan preparationTime = default) =>
            desktop.ReplayAsync(recording, preparationTime);

        internal Task ReplayAsync(GuiRecording recording, TimeSpan preparationTime, bool promptUserIfDisabled) =>
            desktop.ReplayAsync(recording, preparationTime, promptUserIfDisabled: promptUserIfDisabled);
    }
}
