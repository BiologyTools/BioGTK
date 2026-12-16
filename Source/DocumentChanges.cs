#nullable enable

using System.Runtime.CompilerServices;

namespace BioGTK;

[Flags]
internal enum DocumentChange { Annotations = 1, Pixels = 2, All = Annotations | Pixels }

/// <summary>Saved points are independent of history capacity and shared command timelines.</summary>
internal static class DocumentChanges
{
    internal readonly record struct Revision(Guid Annotations, Guid Pixels);
    private sealed class State
    {
        internal Revision Current;
        internal Revision Saved;
    }
    private static readonly ConditionalWeakTable<BioImage, State> states = new();
    internal static event Action<BioImage>? Changed;
    internal static Revision Current(BioImage image) => states.GetOrCreateValue(image).Current;
    internal static bool IsDirty(BioImage image) => Current(image) != states.GetOrCreateValue(image).Saved;
    internal static bool PixelsDirty(BioImage image) => Current(image).Pixels != states.GetOrCreateValue(image).Saved.Pixels;
    internal static bool AnnotationsDirty(BioImage image) => Current(image).Annotations != states.GetOrCreateValue(image).Saved.Annotations;
    internal static Revision Change(BioImage image, DocumentChange kind)
    {
        var state = states.GetOrCreateValue(image);
        state.Current = new((kind & DocumentChange.Annotations) != 0 ? Guid.NewGuid() : state.Current.Annotations,
            (kind & DocumentChange.Pixels) != 0 ? Guid.NewGuid() : state.Current.Pixels);
        Changed?.Invoke(image);
        return state.Current;
    }
    internal static void Restore(BioImage image, Revision revision)
    {
        states.GetOrCreateValue(image).Current = revision;
        Changed?.Invoke(image);
    }
    internal static void MarkSaved(BioImage image, Revision written, DocumentChange kind = DocumentChange.All)
    {
        var state = states.GetOrCreateValue(image);
        state.Saved = new((kind & DocumentChange.Annotations) != 0 ? written.Annotations : state.Saved.Annotations,
            (kind & DocumentChange.Pixels) != 0 ? written.Pixels : state.Saved.Pixels);
        Changed?.Invoke(image);
    }
}
