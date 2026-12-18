using System;
using System.Threading;
using System.Threading.Tasks;
using Gtk;
using java.awt;
using java.awt.@event;

namespace BioGTK
{
    internal static class ImageJCommands
    {
        private static readonly SemaphoreSlim commandGate = new(1);

        internal static Task<BioImage> RunAsync(BioImage image, string macro, bool headless,
            bool onTab, bool useBioformats, bool newTab, string argument = "")
        {
            if (image == null)
                throw new InvalidOperationException("Open an image before running an ImageJ macro.");

            // ImageJ runs inside the application. Keep its blocking macro execution
            // off the GTK thread so dialogs and the main window remain responsive.
            return RunInBackgroundAsync(() => image.isPyramidal
                ? ImageJ.RunOnAllPyramidLevels(image, macro, headless, onTab, useBioformats, newTab)
                // BioImage allocates the result name when Fiji converts the pixels.
                // The viewer registers the result when it opens the tab.
                : Task.FromResult(Fiji.RunOnImageInProcess(image, macro, headless, useBioformats, newTab,
                    registerWithImages: false)));
        }

        internal static Task<BioImage> RunPyramidLevelAsync(BioImage image, string macro, int level,
            bool headless, bool onTab, bool useBioformats, bool newTab, bool currentViewOnly) =>
            RunInBackgroundAsync(() => ImageJ.RunOnPyramidalImage(image, macro, level,
                headless, onTab, useBioformats, newTab, currentViewOnly));

        private static Task<BioImage> RunInBackgroundAsync(Func<Task<BioImage>> run) => Task.Run(async () =>
        {
            await commandGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool interactive = !GraphicsEnvironment.isHeadless();
                if (interactive && OperatingSystem.IsMacOS() && App.nodeView != null)
                    await TabsView.InvokeOnGtkThreadAsync(MacImageJStartup.Initialize).ConfigureAwait(false);
                using var dialogs = interactive ? new ImageJDialogFocus() : null;
                return await run().ConfigureAwait(false);
            }
            finally
            {
                commandGate.Release();
            }
        });

        private sealed class ImageJDialogFocus : AWTEventListener, IDisposable
        {
            private readonly Toolkit toolkit = Toolkit.getDefaultToolkit();
            private readonly List<java.awt.Dialog> promoted = new();
            private readonly object sync = new();
            private bool disposed;

            internal ImageJDialogFocus() => toolkit.addAWTEventListener(this, AWTEvent.WINDOW_EVENT_MASK);

            public void eventDispatched(AWTEvent ev)
            {
                if (ev.getID() != WindowEvent.WINDOW_OPENED || ev.getSource() is not java.awt.Dialog dialog || !dialog.isModal())
                    return;

                lock (sync)
                {
                    if (disposed || !dialog.isShowing() || dialog.isAlwaysOnTop())
                        return;
                    // ImageJ's AWT owner isn't one of the visible GTK windows.
                    promoted.Add(dialog);
                    BioImage.Status = $"Waiting for ImageJ dialog: {dialog.getTitle()}";
                    dialog.setAlwaysOnTop(true);
                    dialog.toFront();
                    dialog.requestFocus();
                }
            }

            public void Dispose()
            {
                toolkit.removeAWTEventListener(this);
                lock (sync)
                {
                    disposed = true;
                    foreach (var dialog in promoted)
                        if (dialog.isDisplayable())
                            dialog.setAlwaysOnTop(false);
                }
            }
        }

        internal static async Task RunFromToolAsync(BioImage image, string macro, bool headless,
            bool onTab, bool useBioformats, bool newTab)
        {
            if (image == null)
                return;
            App.tools?.FinishAnnotationGesture();
            using var commandLock = AnnotationHistory.For(image).LockCommand();
            try
            {
                BioImage result = await RunAsync(image, macro, headless, onTab, useBioformats, newTab);
                if (App.tabsView != null)
                    await App.tabsView.PresentCommandResultAsync(image, result);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Application.Invoke((_, _) =>
                {
                    using var dialog = new MessageDialog(App.tabsView, DialogFlags.Modal,
                        MessageType.Error, ButtonsType.Ok, "{0}", ex.Message);
                    dialog.Title = "ImageJ Command Failed";
                    dialog.Run();
                    dialog.Destroy();
                });
            }
        }
    }
}
