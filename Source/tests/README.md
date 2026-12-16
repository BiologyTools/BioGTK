Run the focused history checks from the Source folder:

```powershell
dotnet run --project tests/HistoryTests.csproj -p:NuGetAudit=false
```

The checks compile the production history classes with minimal application stubs, so they do not open GTK windows or require a running BioGTK instance. They exercise annotation identity, drag grouping, masks, deletion, segmentation replacement, per-image isolation, redo branching, image pixels and metadata, command failure rollback, combined command/annotation histories, result history sharing, keyboard shortcuts, capacity, and temporary-file cleanup. Build outputs go into the system temporary directory.

The GTK menus, drawing gestures, and command result windows still need interactive verification on each supported platform.
