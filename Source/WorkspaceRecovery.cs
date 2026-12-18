#nullable enable

using AForge;
using Gtk;
using System.Runtime.CompilerServices;

namespace BioGTK;

/// <summary>GTK-thread capture, background atomic checkpoints, and coordinated document closing.</summary>
internal static class WorkspaceRecovery
{
    private sealed class Entry
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal string Source = "";
        internal int Series;
        internal AnnotationArchive.Source? SourceStamp;
        internal string? SavedAnnotations;
        internal string? AnnotationFile, PixelFile;
        internal DocumentChanges.Revision? Written;
        internal bool Discarded;
        internal bool Generated;
    }
    private sealed record Pending(BioImage Image, Entry Entry, DocumentChanges.Revision Revision,
        WorkspaceImage Record, AnnotationArchive.Document? Annotations, BioImage? Pixels, string? CopySource);
    private static readonly Dictionary<BioImage, Entry> entries = new(ReferenceEqualityComparer.Instance);
    private static readonly SemaphoreSlim writes = new(1, 1);
    private static readonly string root = Path.Combine(AppStorage.UserDataDirectory, "Workspace");
    private static WorkspaceStore? store;
    private static bool initialized, shuttingDown, restoring;
    private static bool reportedFailure;
    private static readonly HashSet<ImageView> closing = new();
    private static readonly HashSet<TabsView> closingTabs = new();
    private static bool closingApplication;

    internal static void Initialize()
    {
        if (initialized) return;
        initialized = true;
        try { store = new WorkspaceStore(root); }
        catch (Exception error) { ReportFailure(error); }
        DocumentChanges.Changed += _ => Application.Invoke((_, _) => RefreshIndicators());
        GLib.Timeout.Add(30000, () => { if (!shuttingDown && !restoring) _ = CheckpointAsync(); return true; });
        AppDomain.CurrentDomain.ProcessExit += (_, _) => store?.Dispose();
    }

    internal static void Register(BioImage image, string? source = null)
    {
        if (!entries.TryGetValue(image, out var entry))
        {
            string path = image.IsZarrSource ? image.SourceFile : source ?? image.SourceFile;
            if (!AnnotationArchive.IsRemote(path) && !string.IsNullOrWhiteSpace(path)) path = Path.GetFullPath(path);
            entry = new Entry { Source = path, Series = image.series };
            try { entry.SourceStamp = AnnotationArchive.Source.Capture(image, path); }
            catch (Exception error) { Console.Error.WriteLine($"Unable to inspect image source for recovery: {error.Message}"); }
            entries.Add(image, entry);
            entry.Generated = TemporaryZarrStorage.IsTemporarySource(path);
            if (!File.Exists(entry.Source) && !Directory.Exists(entry.Source) &&
                !AnnotationArchive.IsRemote(entry.Source))
            {
                entry.Generated = true;
                DocumentChanges.Change(image, DocumentChange.All);
            }
        }
        RefreshIndicators();
    }
    internal static void MarkSaved(BioImage image, DocumentChanges.Revision written, string path,
        DocumentChange kind = DocumentChange.All, int series = 0, string? annotationPath = null)
    {
        Register(image);
        var entry = entries[image];
        if (kind == DocumentChange.Annotations) entry.SavedAnnotations = path;
        else
        {
            entry.Source = path; entry.Series = series; entry.SavedAnnotations = annotationPath;
            entry.Generated = false;
            entry.SourceStamp = AnnotationArchive.Source.Capture(image, path) with { Series = series };
        }
        DocumentChanges.MarkSaved(image, written, kind);
        _ = CheckpointAsync();
    }
    internal static void Forget(BioImage image) => entries.Remove(image);
    internal static void MarkGenerated(BioImage image) { Register(image); entries[image].Generated = true; }
    internal static async Task<string[]> WriteTiffAnnotationsAsync(AnnotationArchive.Document[] annotations, string destination)
    {
        var paths = Enumerable.Range(0, annotations.Length).Select(i => destination +
            (annotations.Length == 1 ? "" : $".series-{i}") + ".bgannotations").ToArray();
        await Task.Run(() =>
        {
            for (int i = 0; i < annotations.Length; i++) AnnotationArchive.Write(paths[i], annotations[i]);
        });
        return paths;
    }
    internal static string Decorate(BioImage image) => image.Filename + (DocumentChanges.IsDirty(image) ? " *" : "");
    internal static void RefreshIndicators()
    {
        foreach (var viewer in ImageView.GetOpenViewers())
            if (viewer.Images.Count > 0)
            {
                viewer.Title = string.Join(", ", viewer.Images.Select(Decorate));
                viewer.Sensitive = !viewer.Images.Any(DocumentChanges.IsSaving);
                viewer.OwnerTabs?.RefreshDirtyLabels();
            }
        if (App.roiManager != null) App.roiManager.Sensitive = ImageView.SelectedImage is not { } image || !DocumentChanges.IsSaving(image);
    }

    internal static void AddMenu(MenuBar menuBar, Window owner, bool includeDocumentActions = true)
    {
        if (menuBar.Children.FirstOrDefault() is not MenuItem { Submenu: Menu menu }) return;
        menu.Append(new SeparatorMenuItem());
        if (includeDocumentActions)
        {
            var save = new MenuItem("Save changes…");
            var annotations = new MenuItem("Save annotations…");
            var open = new MenuItem("Open annotations…");
            save.Activated += async (_, _) => { if (ImageView.SelectedImage is { } image) await SaveAsync(image, owner); };
            annotations.Activated += async (_, _) => { if (ImageView.SelectedImage is { } image) await SaveAnnotationsAsync(image, owner); };
            open.Activated += async (_, _) => await OpenAnnotationsAsync(owner);
            foreach (var item in new[] { save, annotations, open }) menu.Append(item);
        }
        var restore = new MenuItem("Restore previous session…");
        restore.Activated += async (_, _) => await OfferRestoreAsync(owner, showWhenUnavailable: true);
        menu.Append(restore);
        menu.ShowAll();
    }

    private static async Task OpenAnnotationsAsync(Window owner)
    {
        var image = ImageView.SelectedImage;
        if (image == null || DocumentChanges.IsSaving(image)) return;
        using var chooser = new FileChooserDialog("Open annotations", owner, FileChooserAction.Open,
            "Cancel", ResponseType.Cancel, "Open", ResponseType.Accept);
        if (chooser.Run() != (int)ResponseType.Accept) return;
        string path = chooser.Filename;
        chooser.Hide();
        try
        {
            var data = await Task.Run(() => AnnotationArchive.Read(path));
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                App.tools?.FinishAnnotationGesture();
                using (AnnotationHistory.Begin(image, "open annotations")) data.Apply(image);
                ImageView.RefreshAnnotationHistory(image);
                App.roiManager?.RefreshAfterHistory();
            });
        }
        catch (Exception error) { ShowError(owner, error); }
    }

    internal static async Task<bool> SaveAnnotationsAsync(BioImage image, Window owner)
    {
        await GtkThread();
        if (DocumentChanges.IsSaving(image)) return false;
        App.tools?.FinishAnnotationGesture();
        Register(image);
        using var chooser = new FileChooserDialog("Save annotations", owner, FileChooserAction.Save,
            "Cancel", ResponseType.Cancel, "Save", ResponseType.Accept) { DoOverwriteConfirmation = true };
        chooser.CurrentName = Path.GetFileName(image.Filename) + ".bgannotations";
        if (chooser.Run() != (int)ResponseType.Accept) return false;
        string path = chooser.Filename;
        chooser.Hide();
        try
        {
            var revision = DocumentChanges.Current(image);
            using var saveLock = DocumentChanges.LockSaving([image]);
            var archive = AnnotationArchive.Capture(image, entries[image].Source);
            await Task.Run(() => AnnotationArchive.Write(path, archive));
            await TabsView.InvokeOnGtkThreadAsync(() => MarkSaved(image, revision, path, DocumentChange.Annotations));
            return true;
        }
        catch (Exception error) { ShowError(owner, error); return false; }
    }

    internal static async Task<bool> SaveAsync(BioImage image, Window owner)
    {
        await GtkThread();
        if (DocumentChanges.IsSaving(image)) return false;
        if (!DocumentChanges.PixelsDirty(image)) return await SaveAnnotationsAsync(image, owner);
        using var chooser = new FileChooserDialog("Save image and annotations", owner, FileChooserAction.Save,
            "Cancel", ResponseType.Cancel, "Save", ResponseType.Accept) { DoOverwriteConfirmation = true };
        chooser.CurrentName = Path.GetFileNameWithoutExtension(image.Filename) + ".ome.tif";
        if (chooser.Run() != (int)ResponseType.Accept) return false;
        chooser.Hide();
        var viewer = ImageView.GetOpenViewers().FirstOrDefault(v => v.Images.Contains(image));
        return viewer?.OwnerTabs is { } tabs && await tabs.SaveOmeImagesAsync(viewer, [image], chooser.Filename, true);
    }

    private static async Task<bool> PrepareCloseAsync(IEnumerable<BioImage> images, Window owner,
        bool confirmUnsavedChanges = true)
    {
        await GtkThread();
        App.tools?.FinishAnnotationGesture();
        var documents = images.Distinct().ToArray();
        if (documents.Any(image => AnnotationHistory.For(image).IsBusy || DocumentChanges.IsSaving(image)))
        { ShowError(owner, new IOException("Wait for the current image operation to finish before closing.")); return false; }
        foreach (var image in documents) Register(image);
        return await DocumentClosePolicy.PrepareAsync(documents, async image =>
        {
            CloseChoice choice = CloseChoice.Cancel;
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                using var dialog = new MessageDialog(owner, DialogFlags.Modal, MessageType.Question, ButtonsType.None,
                    "Save changes to “{0}” before closing?", image.Filename);
                dialog.Title = "Unsaved changes";
                dialog.AddButton("_Cancel", ResponseType.Cancel);
                dialog.AddButton("_Discard", ResponseType.Reject);
                dialog.AddButton("_Save…", ResponseType.Accept);
                dialog.DefaultResponse = ResponseType.Accept;
                int response = dialog.Run();
                dialog.Hide();
                choice = response == (int)ResponseType.Reject ? CloseChoice.Discard :
                    response == (int)ResponseType.Accept ? CloseChoice.Save : CloseChoice.Cancel;
            });
            return choice;
        }, image => SaveOnGtkAsync(image, owner), image => entries[image].Discarded = true, confirmUnsavedChanges);
    }

    private static async Task<bool> SaveOnGtkAsync(BioImage image, Window owner)
    {
        Task<bool>? save = null;
        await TabsView.InvokeOnGtkThreadAsync(() => save = SaveAsync(image, owner));
        return await save!;
    }

    internal static async Task CloseViewerAsync(ImageView viewer)
    {
        await GtkThread();
        if (closingApplication) return;
        if (!closing.Add(viewer)) return;
        var tabs = viewer.OwnerTabs;
        try
        {
            if (!await PrepareCloseAsync(viewer.Images, viewer, SettingsDialog.ConfirmImageViewClose)) return;
            await GtkThread();
            using var closeLock = DocumentChanges.LockSaving(viewer.Images);
            if (tabs != null) tabs.Sensitive = false;
            await CheckpointAsync(); // Finish background reads before disposing image buffers.
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                foreach (var image in viewer.Images) entries.Remove(image);
                viewer.CloseApproved();
            });
            await CheckpointAsync();
        }
        finally
        {
            await GtkThread();
            closing.Remove(viewer);
            if (tabs != null && !closing.Any(v => v.OwnerTabs == tabs) && !closingTabs.Contains(tabs)) tabs.Sensitive = true;
        }
    }
    internal static async Task CloseTabsAsync(TabsView tabs)
    {
        await GtkThread();
        if (closingApplication || closing.Any(v => v.OwnerTabs == tabs) || !closingTabs.Add(tabs)) return;
        try
        {
            var viewers = ImageView.GetOpenViewers().Where(v => v.OwnerTabs == tabs).ToArray();
            if (!await PrepareCloseAsync(viewers.SelectMany(v => v.Images), tabs)) return;
            await GtkThread();
            using var closeLock = DocumentChanges.LockSaving(viewers.SelectMany(v => v.Images));
            tabs.Sensitive = false;
            await CheckpointAsync();
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                foreach (var viewer in viewers)
                {
                    foreach (var image in viewer.Images) entries.Remove(image);
                    viewer.CloseApproved();
                }
                tabs.Hide();
            });
            await CheckpointAsync();
        }
        finally { await GtkThread(); tabs.Sensitive = true; closingTabs.Remove(tabs); }
    }
    internal static async Task QuitAsync(Window owner)
    {
        await GtkThread();
        if (closingApplication || closing.Count > 0 || closingTabs.Count > 0) return;
        closingApplication = true;
        TabsView[] tabsWindows = [];
        try
        {
            var viewers = ImageView.GetOpenViewers().Where(v => v.OwnerTabs != null).ToArray();
            if (!await PrepareCloseAsync(viewers.SelectMany(v => v.Images), owner)) return;
            await GtkThread();
            using var closeLock = DocumentChanges.LockSaving(viewers.SelectMany(v => v.Images));
            tabsWindows = viewers.Select(v => v.OwnerTabs).Distinct().ToArray();
            foreach (var tabs in tabsWindows) tabs.Sensitive = false;
            owner.Sensitive = false;
            shuttingDown = true;
            if (!await CheckpointAsync(cleanExit: true))
            {
                await GtkThread();
                shuttingDown = false;
                foreach (var entry in entries.Values) entry.Discarded = false;
                return;
            }
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                foreach (var viewer in viewers) viewer.CloseApproved();
                store?.Dispose();
                Application.Quit();
            });
        }
        finally
        {
            if (!shuttingDown)
            {
                await GtkThread();
                owner.Sensitive = true;
                foreach (var tabs in tabsWindows) tabs.Sensitive = true;
                RefreshIndicators();
            }
            closingApplication = false;
        }
    }

    internal static async Task<bool> CheckpointAsync(bool cleanExit = false)
    {
        if (store == null || (shuttingDown && !cleanExit)) return store == null;
        await writes.WaitAsync();
        if (shuttingDown && !cleanExit) { writes.Release(); return false; }
        var pending = new List<Pending>();
        var liveSources = new List<string>();
        string? active = null;
        try
        {
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                var viewers = ImageView.GetOpenViewers().Where(v => v.OwnerTabs != null).ToArray();
                for (int group = 0; group < viewers.Length; group++)
                {
                    var viewer = viewers[group];
                    for (int index = 0; index < viewer.Images.Count; index++)
                    {
                        var image = viewer.Images[index];
                        liveSources.Add(image.SourceFile);
                        Register(image);
                        var entry = entries[image];
                        if (entry.Discarded && entry.Generated) continue;
                        var revision = DocumentChanges.Current(image);
                        bool discard = entry.Discarded;
                        string? ann = discard ? null : entry.AnnotationFile;
                        string? pixels = discard ? null : entry.PixelFile;
                        AnnotationArchive.Document? archive = null;
                        BioImage? pixelCopy = null;
                        string? copySource = null;
                        if (!discard && (entry.Written?.Annotations != revision.Annotations || ann == null || !File.Exists(store.Resolve(ann))))
                        {
                            ann = $"annotations-{entry.Id}-{Guid.NewGuid():N}.bgannotations";
                            archive = AnnotationArchive.Capture(image, entry.Source);
                        }
                        bool needsPixels = DocumentChanges.PixelsDirty(image) || TemporaryZarrStorage.IsTemporarySource(entry.Source) ||
                            (!File.Exists(entry.Source) && !Directory.Exists(entry.Source) && !AnnotationArchive.IsRemote(entry.Source));
                        if (!discard && needsPixels && !image.isPyramidal &&
                            (entry.Written?.Pixels != revision.Pixels || pixels == null || !Exists(store.Resolve(pixels))))
                        {
                            pixels = $"pixels-{entry.Id}-{Guid.NewGuid():N}.ome.tif";
                            pixelCopy = CopyPixels(image);
                        }
                        if (!discard && needsPixels && image.isPyramidal &&
                            (TemporaryZarrStorage.IsTemporarySource(entry.Source) || !Exists(entry.Source)) && Exists(image.SourceFile) &&
                            (entry.Written?.Pixels != revision.Pixels || pixels == null || !Exists(store.Resolve(pixels))))
                        {
                            copySource = image.SourceFile;
                            pixels = $"pixels-{entry.Id}-{Guid.NewGuid():N}" + (Directory.Exists(copySource) ? ".zarr" : Path.GetExtension(copySource));
                        }
                        if (!needsPixels) pixels = null;
                        var source = (entry.SourceStamp ?? AnnotationArchive.Source.Capture(image, entry.Source)) with
                        { Series = entry.Series, Width = image.SizeX, Height = image.SizeY, Z = image.SizeZ, C = image.SizeC, T = image.SizeT };
                        var record = new WorkspaceImage(entry.Id, source, ann, pixels,
                            !discard && DocumentChanges.AnnotationsDirty(image), !discard && DocumentChanges.PixelsDirty(image),
                            viewer.CaptureWorkspaceView(image), group, index, viewer.SelectedIndex == index, entry.SavedAnnotations, image.Filename, entry.Generated);
                        pending.Add(new(image, entry, revision, record, archive, pixelCopy, copySource));
                        if (ReferenceEquals(App.viewer, viewer) && viewer.SelectedIndex == index) active = entry.Id;
                    }
                }
            });
            var session = new WorkspaceSession(1, DateTime.UtcNow, cleanExit, pending.Select(p => p.Record).ToArray(), active);
            await Task.Run(() =>
            {
                foreach (var item in pending)
                {
                    if (item.Annotations != null) AnnotationArchive.Write(store.Resolve(item.Record.AnnotationFile!), item.Annotations);
                    if (item.Pixels != null) BioImage.SaveOME(item.Pixels, store.Resolve(item.Record.PixelFile!));
                    if (item.CopySource != null) WorkspaceStore.CopyDataset(item.CopySource, store.Resolve(item.Record.PixelFile!));
                }
                store.Write(session); // The manifest is committed only after every referenced file exists.
                store.Prune(session, liveSources);
            });
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                foreach (var item in pending)
                {
                    item.Entry.Written = item.Revision;
                    item.Entry.AnnotationFile = item.Record.AnnotationFile;
                    item.Entry.PixelFile = item.Record.PixelFile;
                }
            });
            reportedFailure = false;
            return true;
        }
        catch (Exception error) { ReportFailure(error); return false; }
        finally
        {
            foreach (var item in pending) item.Pixels?.Dispose();
            writes.Release();
        }
    }

    private static BioImage CopyPixels(BioImage image)
    {
        var copy = new BioImage($"recovery-{Guid.NewGuid():N}.ome.tif");
        try
        {
            foreach (var buffer in image.Buffers) copy.Buffers.Add(buffer.Copy());
            copy.Channels = image.Channels.Select(c => { var clone = c.Copy(); clone.range = c.range.ToArray(); return clone; }).ToList();
            copy.Resolutions = image.Resolutions.Select(r => r.Copy()).ToList();
            copy.UpdateCoords(image.SizeZ, image.SizeC, image.SizeT);
            copy.Coords = (int[,,])image.Coords.Clone();
            copy.StackOrder = image.StackOrder;
            copy.Volume = image.Volume;
            copy.littleEndian = image.littleEndian;
            copy.frameInterval = image.frameInterval;
            copy.Coordinate = image.Coordinate;
            copy.rgbChannels = (int[])image.rgbChannels.Clone();
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    internal static async Task OfferRestoreAsync(Window owner, bool showWhenUnavailable = false)
    {
        await GtkThread();
        if (restoring) return;
        restoring = true;
        try
        {
            var candidates = new List<(string Path, WorkspaceSession Session)>();
            foreach (string path in WorkspaceStore.Candidates(root))
                try { candidates.Add((path, WorkspaceStore.Read(path))); }
                catch (Exception error) { Console.Error.WriteLine($"Unable to read session: {error.Message}"); }
            var candidate = WorkspaceStore.SelectCandidate(candidates);
            if (candidate.Session == null || candidate.Session.Images.Length == 0)
            {
                if (showWhenUnavailable)
                {
                    using var unavailable = new MessageDialog(owner, DialogFlags.Modal, MessageType.Info,
                        ButtonsType.Close, "There is no previous session available to restore.");
                    unavailable.Title = "Restore session";
                    unavailable.Run();
                }
                return;
            }
            using var dialog = new MessageDialog(owner, DialogFlags.Modal, MessageType.Question, ButtonsType.None,
                candidate.Session.CleanExit ? "Restore the previous session ({0} images)?" : "Recover the interrupted session ({0} images)?",
                candidate.Session.Images.Length);
            dialog.Title = candidate.Session.CleanExit ? "Restore session" : "Recover work";
            dialog.AddButton("_Discard session", ResponseType.Reject);
            dialog.AddButton("_Not now", ResponseType.Cancel);
            dialog.AddButton("_Restore", ResponseType.Accept);
            dialog.DefaultResponse = ResponseType.Accept;
            int response = dialog.Run();
            dialog.Hide();
            if (response == (int)ResponseType.Cancel || response == (int)ResponseType.DeleteEvent)
            { AtomicFile.Write(candidate.Path + ".pending", _ => { }); return; }
            string directory = Path.GetDirectoryName(candidate.Path)!;
            using var lease = File.Open(Path.Combine(directory, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (response == (int)ResponseType.Reject)
            { File.Move(candidate.Path, candidate.Path + ".dismissed", overwrite: true); return; }
            var errors = new List<string>();
            ImageView? activeViewer = null;
            var openTabs = Window.ListToplevels().OfType<TabsView>().ToArray();
            var targetTabs = openTabs.FirstOrDefault(tabs => ReferenceEquals(tabs, owner))
                ?? openTabs.FirstOrDefault(tabs => ReferenceEquals(tabs, App.tabsView))
                ?? openTabs.FirstOrDefault(tabs => tabs.Visible)
                ?? TabsView.Create();
            App.tabsView = targetTabs;
            targetTabs.Present();
            var groups = new Dictionary<int, ImageView>();
            var restoredViews = new List<Task>();
            foreach (var item in candidate.Session.Images.OrderBy(i => i.Group).ThenBy(i => i.Index))
            {
                try
                {
                    string source = item.PixelFile == null ? item.Source.Path : WorkspaceStore.ResolveUnder(directory, item.PixelFile);
                    if (item.PixelFile == null) item.Source.ValidateFile();
                    var image = await targetTabs.OpenWorkspaceImageAsync(source,
                        item.PixelFile == null ? item.Source.Series : 0, groups.GetValueOrDefault(item.Group), item.Name);
                    ImageView? restoredViewer = null;
                    await TabsView.InvokeOnGtkThreadAsync(() =>
                    {
                        Register(image, item.Source.Path);
                        var entry = entries[image];
                        entry.Source = item.Source.Path;
                        entry.Series = item.Source.Series;
                        entry.SourceStamp = item.Source;
                        entry.Generated = item.Generated;
                        entry.SavedAnnotations = item.SavedAnnotations;
                        if (item.DirtyAnnotations) DocumentChanges.Change(image, DocumentChange.Annotations);
                        if (item.DirtyPixels) DocumentChanges.Change(image, DocumentChange.Pixels);
                        restoredViewer = ImageView.GetOpenViewers().First(v => v.Images.Contains(image));
                    });
                    if (restoredViewer != null) await restoredViewer.EnsureZarrLabelOverlaysAsync(image);
                    string? annotationPath = item.AnnotationFile == null ? item.SavedAnnotations : WorkspaceStore.ResolveUnder(directory, item.AnnotationFile);
                    if (annotationPath != null)
                    {
                        var annotations = await Task.Run(() => AnnotationArchive.Read(annotationPath));
                        await TabsView.InvokeOnGtkThreadAsync(() =>
                        {
                            annotations.Apply(image);
                            ImageView.RefreshAnnotationHistory(image);
                        });
                    }
                    await TabsView.InvokeOnGtkThreadAsync(() =>
                    {
                        var viewer = ImageView.GetOpenViewers().First(v => v.Images.Contains(image));
                        groups[item.Group] = viewer;
                        ImageView.RestoreWorkspaceData(image, item.View);
                        if (item.Selected) restoredViews.Add(viewer.RestoreWorkspaceView(image, item.View));
                        if (item.Id == candidate.Session.ActiveImage) activeViewer = viewer;
                    });
                }
                catch (Exception error) { errors.Add($"{item.Source.Path}: {error.Message}"); }
            }
            await Task.WhenAll(restoredViews);
            await TabsView.InvokeOnGtkThreadAsync(() =>
            {
                var selectedViewer = activeViewer ?? groups.Values.FirstOrDefault();
                if (selectedViewer?.OwnerTabs is { } selectedTabs)
                {
                    selectedTabs.Show();
                    selectedTabs.SelectAutomationViewer(selectedViewer);
                }
                App.nodeView?.UpdateItems();
                RefreshIndicators();
                App.roiManager?.RefreshAfterHistory();
            });
            if (await CheckpointAsync() && errors.Count == 0)
                File.Move(candidate.Path, candidate.Path + ".restored", overwrite: true);
            if (errors.Count > 0)
            {
                AtomicFile.Write(candidate.Path + ".pending", _ => { });
                ShowError(owner, new IOException("Some images could not be restored. Their recovery files were kept.\n\n" + string.Join("\n", errors)));
            }
        }
        catch (Exception error) { ShowError(owner, error); }
        finally { restoring = false; }
    }

    private static void ReportFailure(Exception error)
    {
        Console.Error.WriteLine($"Workspace autosave failed: {error}");
        if (!reportedFailure)
        {
            reportedFailure = true;
            Application.Invoke((_, _) => ShowError(App.nodeView, new IOException("Workspace autosave is unavailable. Save your changes manually.\n\n" + error.Message)));
        }
    }
    private static void ShowError(Window? owner, Exception error)
    {
        Application.Invoke((_, _) =>
        {
            using var dialog = new MessageDialog(owner, DialogFlags.Modal, MessageType.Error, ButtonsType.Close, "{0}", error.Message);
            dialog.Title = "Workspace recovery";
            dialog.Run();
        });
    }

    private static GtkAwaiter GtkThread() => new();
    private readonly struct GtkAwaiter : INotifyCompletion
    {
        public GtkAwaiter GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(System.Action continuation) => Application.Invoke((_, _) => continuation());
    }
}
