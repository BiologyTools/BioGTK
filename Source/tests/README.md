Run the focused history checks from the Source folder:

```powershell
dotnet run --project tests/HistoryTests.csproj -p:NuGetAudit=false
```

The checks compile production history, document state, annotation archive, close policy, and workspace storage code with minimal application stubs. They do not open GTK windows or require a running BioGTK instance. Build outputs go into the system temporary directory.

Coverage includes Undo/Redo, saved points and branching, partial and concurrent saves, lossless masks and Unicode annotations, multi-document cancellation and failed saves, atomic checkpoints, active-instance leases, path isolation, changed source validation, dataset copies, postponed sessions, channel settings, and temporary-file cleanup.

GTK menus, save/close dialogs, startup recovery, and viewport restoration still need interactive verification on each supported platform.

After restoring BioGTK, run `./tests/TiledOnnxRegression.ps1` to exercise fixed and dynamic ONNX models. The check covers mask alignment across tiles, thresholding, output channels, progress, and cancellation.
