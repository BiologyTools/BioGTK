#nullable enable

namespace BioGTK;

internal enum CloseChoice { Cancel, Save, Discard }

internal static class DocumentClosePolicy
{
    internal static async Task<bool> PrepareAsync(IEnumerable<BioImage> images,
        Func<BioImage, Task<CloseChoice>> ask, Func<BioImage, Task<bool>> save, Action<BioImage> discard,
        bool confirmUnsavedChanges = true)
    {
        var discarded = new List<BioImage>();
        foreach (var image in images.Distinct())
            while (DocumentChanges.IsDirty(image))
            {
                var choice = confirmUnsavedChanges ? await ask(image) : CloseChoice.Discard;
                if (choice == CloseChoice.Cancel) return false;
                if (choice == CloseChoice.Discard) { discarded.Add(image); break; }
                if (!await save(image)) return false;
            }
        // A later Cancel or failed Save must not discard an earlier document's recovery data.
        foreach (var image in discarded) discard(image);
        return true;
    }
}
