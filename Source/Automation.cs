#nullable enable

using System.Text.Json;

namespace BioGTK
{
    /// <summary>Records and replays changes to named application properties.</summary>
    public sealed class Automation
    {
        public sealed record Action(string Property, string Value);

        public sealed class Recording
        {
            public IReadOnlyList<Action> Actions { get; }

            public Recording(IEnumerable<Action> actions)
            {
                ArgumentNullException.ThrowIfNull(actions);
                var snapshot = actions.ToArray();
                if (snapshot.Any(action => action == null ||
                    string.IsNullOrWhiteSpace(action.Property) || action.Value == null))
                {
                    throw new ArgumentException("Each action needs a property name and a value.", nameof(actions));
                }

                Actions = Array.AsReadOnly(snapshot);
            }

            public static Recording Load(string path)
            {
                using var stream = File.OpenRead(path);
                var actions = JsonSerializer.Deserialize<Action[]>(stream)
                    ?? throw new InvalidDataException("The file contains no automation recording.");
                return new Recording(actions);
            }

            public void Save(string path) => Save(path, overwrite: true);

            internal void Save(string path, bool overwrite)
            {
                path = Path.GetFullPath(path);
                string temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
                        JsonSerializer.Serialize(stream, Actions, new JsonSerializerOptions { WriteIndented = true });
                    File.Move(temporaryPath, path, overwrite);
                }
                finally
                {
                    File.Delete(temporaryPath);
                }
            }
        }

        internal sealed record Property(Func<string> Get, System.Action<string> Set,
            System.Action<string>? Validate = null);
        internal sealed record Target(object Identity, Action Select);

        private readonly IReadOnlyDictionary<string, Property> properties;
        private readonly System.Action<System.Action> dispatch;
        private readonly object sync = new object();
        private List<Action>? actions;
        private Target? recordingTarget;
        private bool hasTargetSelections;
        private bool replaying;

        internal Automation(IReadOnlyDictionary<string, Property> properties, System.Action<System.Action> dispatch,
            string recordingsDirectory)
        {
            this.properties = properties;
            this.dispatch = dispatch;
            Recordings = new RecordingLibrary(recordingsDirectory);
        }

        public bool IsRecording
        {
            get
            {
                lock (sync)
                    return actions != null;
            }
        }

        public IEnumerable<string> PropertyNames => properties.Keys;
        public RecordingLibrary Recordings { get; }

        public void StartRecording()
        {
            lock (sync)
            {
                if (actions != null || replaying)
                    throw new InvalidOperationException("Finish the current recording or replay first.");
                actions = new List<Action>();
            }
        }

        public Recording StopRecording()
        {
            lock (sync)
            {
                var completed = actions ?? throw new InvalidOperationException("No recording is in progress.");
                var recording = new Recording(completed);
                actions = null;
                recordingTarget = null;
                hasTargetSelections = false;
                return recording;
            }
        }

        internal void Capture(string property, string value, Target? target = null, bool replacePrevious = false)
        {
            lock (sync)
            {
                if (actions == null)
                    return;

                if (target != null && !ReferenceEquals(recordingTarget?.Identity, target.Identity))
                {
                    if (recordingTarget != null)
                    {
                        // Keep a single-image recording reusable on any active image.
                        // Once it spans multiple images, use an explicit selection for every group.
                        if (!hasTargetSelections)
                        {
                            actions.Insert(0, recordingTarget.Select);
                            hasTargetSelections = true;
                        }
                        actions.Add(target.Select);
                    }
                    recordingTarget = target;
                }

                var action = new Action(property, value);
                if (replacePrevious && actions.Count > 0 && actions[^1].Property == property)
                    actions[^1] = action;
                else
                    actions.Add(action);
            }
        }

        public Task<string> GetPropertyAsync(string property) =>
            DispatchAsync(() => FindProperty(property).Get());

        public Task SetPropertyAsync(string property, string value) =>
            DispatchAsync(() =>
            {
                ArgumentNullException.ThrowIfNull(value);
                FindProperty(property).Set(value);
                return true;
            });

        public async Task RunSavedRecordingAsync(string name) =>
            await RunRecordingAsync(Recordings.Load(name)).ConfigureAwait(false);

        public Task RunRecordingAsync(Recording recording)
        {
            ArgumentNullException.ThrowIfNull(recording);
            return DispatchAsync(() =>
            {
                lock (sync)
                {
                    if (actions != null || replaying)
                        throw new InvalidOperationException("Finish the current recording or replay first.");
                    replaying = true;
                }

                try
                {
                    // Resolve all property names before changing the active image.
                    var targets = recording.Actions.Select(action => FindProperty(action.Property)).ToArray();
                    for (int i = 0; i < targets.Length; i++)
                        ApplyStep(i, targets[i].Validate);
                    for (int i = 0; i < targets.Length; i++)
                        ApplyStep(i, targets[i].Set);

                    return true;

                    void ApplyStep(int i, System.Action<string>? apply)
                    {
                        var action = recording.Actions[i];
                        try
                        {
                            apply?.Invoke(action.Value);
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException($"Step {i + 1} ({action.Property}): {ex.Message}", ex);
                        }
                    }
                }
                finally
                {
                    lock (sync)
                        replaying = false;
                }
            });
        }

        private Property FindProperty(string name) =>
            properties.TryGetValue(name, out var property)
                ? property
                : throw new ArgumentException($"Unknown automation property '{name}'.", nameof(name));

        private Task<T> DispatchAsync<T>(Func<T> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                dispatch(() =>
                {
                    try
                    {
                        completion.SetResult(operation());
                    }
                    catch (Exception ex)
                    {
                        completion.SetException(ex);
                    }
                });
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }

            return completion.Task;
        }
    }
}
