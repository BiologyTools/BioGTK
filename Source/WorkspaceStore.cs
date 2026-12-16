#nullable enable

using System.Text.Json;

namespace BioGTK;

internal sealed record WorkspaceView(int Z, int C, int T, double OriginX, double OriginY,
    double ScaleX, double ScaleY, double PyramidX, double PyramidY, double Resolution,
    int Mode, bool Masks, bool Red, bool Green, bool Blue, int[] Rgb, WorkspaceChannel[] Channels);
internal sealed record WorkspaceChannel(int[] Min, int[] Max);
internal sealed record WorkspaceImage(string Id, AnnotationArchive.Source Source, string? AnnotationFile,
    string? PixelFile, bool DirtyAnnotations, bool DirtyPixels, WorkspaceView View,
    int Group = 0, int Index = 0, bool Selected = true, string? SavedAnnotations = null);
internal sealed record WorkspaceSession(int Version, DateTime SavedUtc, bool CleanExit,
    WorkspaceImage[] Images, string? ActiveImage);

/// <summary>One lease and manifest per process. Other running processes are never recovered.</summary>
internal sealed class WorkspaceStore : IDisposable
{
    internal string DirectoryPath { get; }
    private readonly FileStream lease;
    internal WorkspaceStore(string root)
    {
        DirectoryPath = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        lease = File.Open(Path.Combine(DirectoryPath, ".lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }
    internal void Write(WorkspaceSession session) => AtomicFile.Write(Path.Combine(DirectoryPath, "session.json"),
        stream => JsonSerializer.Serialize(stream, session));
    internal static WorkspaceSession Read(string path)
    {
        using var stream = File.OpenRead(path);
        var session = JsonSerializer.Deserialize<WorkspaceSession>(stream);
        return session is { Version: 1, Images: not null } ? session
            : throw new InvalidDataException("Unsupported workspace session.");
    }
    internal string Resolve(string relative) => ResolveUnder(DirectoryPath, relative);
    internal static string ResolveUnder(string directory, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(directory, relative));
        if (!full.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Invalid recovery file path.");
        return full;
    }
    internal void Prune(WorkspaceSession session)
    {
        var keep = session.Images.SelectMany(i => new[] { i.AnnotationFile, i.PixelFile })
            .Where(p => p != null).Select(p => Resolve(p!)).ToHashSet(StringComparer.Ordinal);
        // Only files created by this store, never arbitrary paths from the manifest.
        foreach (var file in Directory.EnumerateFiles(DirectoryPath))
            if ((Path.GetFileName(file).StartsWith("annotations-") || Path.GetFileName(file).StartsWith("pixels-")) && !keep.Contains(file))
                File.Delete(file);
    }
    internal static IEnumerable<string> Candidates(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            string path = Path.Combine(directory, "session.json");
            if (!File.Exists(path) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            FileStream? check = null;
            try { check = File.Open(Path.Combine(directory, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (check == null) continue;
            check.Dispose();
            yield return path;
        }
    }
    public void Dispose() => lease.Dispose();
}
