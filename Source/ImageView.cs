using AForge;
using AForge.Imaging.Filters;
using Bio;
using BruTile;
using Gdk;
using Gtk;
using OpenSlideGTK;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using SkiaSharp;
using SkiaSharp.Views.Gtk;
using System.Linq;
using System.Threading;
using ZarrNET.Core.Nodes;
using Color = AForge.Color;
using PointD = AForge.PointD;
using PointF = AForge.PointF;
using Rectangle = AForge.Rectangle;
using SizeF = AForge.SizeF;
using ZCT = AForge.ZCT;

namespace BioGTK
{
    public class ImageView : Gtk.Window
    {
        #region Properties

        /// <summary> Used to load in the glade file resource as a window. </summary>
        private Builder _builder;
        private static readonly HashSet<ImageView> openViewers = new HashSet<ImageView>(ReferenceEqualityComparer.Instance);
        private const byte maskOverlayAlpha = 96;
        private (BioImage Image, ROI Roi, SKImage Raster)? onnxPreview;

        internal void SetOnnxPreview(BioImage image, ROI mask = null)
        {
            onnxPreview?.Raster.Dispose();
            onnxPreview = null;
            if (_destroyRequested || _viewerCleanupDone || !Images.Contains(image))
                return;
            if (mask != null)
                onnxPreview = (image, mask, MaskToSKImage(mask.roiMask, mask.fillColor, maskOverlayAlpha));
            View?.QueueDraw();
            glArea?.RequestRedraw();
        }

        internal void ShowOnnxMaskAnnotations(int channel)
        {
            ShowROIs = true;
            ShowMasks = true;
            if (channel == 0) showRROIs = true;
            if (channel == 1) showGROIs = true;
            if (channel == 2) showBROIs = true;
            UpdateRoiMenuState();
        }

        internal static void RefreshAnnotationHistory(BioImage image, bool pixelsChanged = false)
        {
            var active = App.viewer;
            try
            {
                foreach (var viewer in openViewers)
                {
                    if (!viewer.Images.Contains(image))
                        continue;
                    App.viewer = viewer;
                    string key = GetOverlayKey(image);
                    if (viewer.zarrLabelOverlays.ContainsKey(key))
                        viewer.zarrLabelOverlays[key] = image.Annotations.Where(IsZarrLabelRoi).ToList();
                    if (pixelsChanged)
                    {
                        viewer.UpdateGUI();
                        image.InvalidateTileCache();
                        viewer.sKSlideRenderer?.ClearCache();
                    }
                    viewer.UpdateView();
                    viewer.UpdateStatus();
                }
            }
            finally { App.viewer = active; }
        }

        internal void ReleaseCommandViewer()
        {
            CleanupViewerResources();
            Images.Clear();
            Destroy();
        }
        public List<BioImage> Images = new List<BioImage>();
        internal TabsView OwnerTabs { get; set; }
        internal WorkspaceView CaptureWorkspaceView(BioImage image) => new(image.Coordinate.Z, image.Coordinate.C,
            image.Coordinate.T, origin.X, origin.Y, scale.Width, scale.Height,
            image.PyramidalOrigin.X, image.PyramidalOrigin.Y, image.Resolution, (int)Mode,
            ShowMasks, showRROIs, showGROIs, showBROIs, (int[])image.rgbChannels.Clone(),
            image.Channels.Select(WorkspaceViewSettings.CaptureChannel).ToArray());

        internal Task RestoreWorkspaceView(BioImage image, WorkspaceView state)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            // Wait until the initial fit-to-window pass has a usable viewport.
            GLib.Timeout.Add(30, () =>
            {
                if (_destroyRequested || !Images.Contains(image)) { completed.TrySetResult(); return false; }
                if (++attempts > 1000) { completed.TrySetException(new IOException("The image viewport did not become ready for restoration.")); return false; }
                if (View == null || !View.IsRealized || View.AllocatedWidth <= 1 || View.AllocatedHeight <= 1) return true;
                try
                {
                    App.viewer = this;
                    GoToImage(Images.IndexOf(image));
                    RestoreWorkspaceData(image, state);
                    if (double.IsFinite(state.OriginX) && double.IsFinite(state.OriginY)) origin = new PointD(state.OriginX, state.OriginY);
                    if (state.ScaleX > 0 && state.ScaleY > 0 && double.IsFinite(state.ScaleX) && double.IsFinite(state.ScaleY))
                        scale = new SizeF((float)Math.Clamp(state.ScaleX, MinimumStackScale, MaximumStackScale),
                            (float)Math.Clamp(state.ScaleY, MinimumStackScale, MaximumStackScale));
                    if (state.Resolution > 0 && double.IsFinite(state.Resolution)) image.Resolution = state.Resolution;
                    if (double.IsFinite(state.PyramidX) && double.IsFinite(state.PyramidY)) image.PyramidalOrigin = new PointD(state.PyramidX, state.PyramidY);
                    ShowMasks = state.Masks;
                    showRROIs = state.Red; showGROIs = state.Green; showBROIs = state.Blue;
                    if (Enum.IsDefined(typeof(ViewMode), state.Mode)) Mode = (ViewMode)state.Mode;
                    if (image.isPyramidal) PreparePyramidalCoordinateRender(channelChanged: true);
                    UpdateGUI();
                    UpdateView();
                    completed.TrySetResult();
                }
                catch (Exception error) { completed.TrySetException(error); }
                return false;
            });
            return completed.Task;
        }
        internal static void RestoreWorkspaceData(BioImage image, WorkspaceView state) => WorkspaceViewSettings.Apply(image, state);
        private bool _updatingCoordinate = false;
        private bool _maximizeOnFirstShow;
        //public List<SKImage> SKImages = new List<SKImage>();

        /// <summary>
        /// Applies a user/script-visible coordinate action. Public actions are
        /// written to the recorder and can be replayed.
        /// </summary>
        public void SetCoordinate(int z, int c, int t)
        {
            if (Images.Count == 0)
                return;

            App.viewer = this;
            if (SetCoordinateCore(z, c, t))
            {
                if (!_updatingGui && !_isApplyingGoToImage && SelectedImage is { } image)
                    GtkAutomation.CaptureViewerAction(image, GtkAutomation.Coordinate, GtkAutomation.FormatCoordinate(image.Coordinate));
                RecordCoordinateAction(z, c, t, isInternal: false);
            }
        }

        /// <summary>
        /// Applies an application-generated coordinate update, such as stack
        /// playback. Internal actions are hidden unless internal recording is enabled.
        /// </summary>
        internal void SetCoordinateInternal(int z, int c, int t)
        {
            if (SetCoordinateCore(z, c, t))
                RecordCoordinateAction(z, c, t, isInternal: true);
        }

        private bool SetCoordinateCore(int z, int c, int t)
        {
            if (SelectedImage == null)
                return false;
            if (_updatingCoordinate)
                return false;

            ZCT previousCoordinate = SelectedImage.Coordinate;
            _updatingCoordinate = true;
            try
            {
                if (z > SelectedImage.SizeZ - 1 && SelectedImage.Type == BioImage.ImageType.well)
                    zBar.Value = zBar.Adjustment.Upper;
                else
                    zBar.Value = z;
                if (c > SelectedImage.SizeC - 1)
                    cBar.Value = cBar.Adjustment.Upper;
                else
                    cBar.Value = c;
                if (t > SelectedImage.SizeT - 1)
                    tBar.Value = tBar.Adjustment.Upper;
                else
                    tBar.Value = t;

                if (SelectedImage.Type == BioImage.ImageType.well)
                    SelectedImage.Coordinate = new ZCT(0, (int)cBar.Value, (int)tBar.Value);
                else
                    SelectedImage.Coordinate = new ZCT((int)zBar.Value, (int)cBar.Value, (int)tBar.Value);
            }
            finally
            {
                _updatingCoordinate = false;
            }

            bool coordinateChanged = SelectedImage.Coordinate != previousCoordinate;
            if (coordinateChanged)
            {
                App.channelsTool?.RefreshStatisticsForCoordinate(SelectedImage, SelectedImage.Coordinate);
                UpdateStatus();
                if (!advancingTimePlayback && timePlaybackTimer != 0 && ReferenceEquals(timePlaybackImage, SelectedImage))
                    RestartTimePlaybackTimer();
            }
            if (SelectedImage.isPyramidal && coordinateChanged)
            {
                PreparePyramidalCoordinateRender(SelectedImage.Coordinate.C != previousCoordinate.C);
                ForceNavigationRefresh();
                return true;
            }

            UpdateImages();
            if (SelectedImage?.isPyramidal != true && View != null)
            {
                RequestViewportRefresh();
            }
            return coordinateChanged;
        }

        private static void RecordCoordinateAction(int z, int c, int t, bool isInternal)
        {
            var publicMethod = typeof(ImageView).GetMethod(
                nameof(SetCoordinate),
                new[] { typeof(int), typeof(int), typeof(int) });
            if (publicMethod != null)
                BioLib.Recorder.Record(publicMethod, isInternal, z, c, t);
        }

        private void PreparePyramidalCoordinateRender(bool channelChanged)
        {
            var image = CurrentImage;
            if (image?.isPyramidal != true)
                return;

            slideRenderer?.InvalidateCoordinate(channelChanged);
            sKSlideRenderer?.InvalidateRenderState();
            image.InvalidateTileCache();
            sKSlideRenderer?.ClearCache();
            if (channelChanged)
                image.ZarrDisplayMax = 0;
        }

        private void RequestViewportRefresh(bool scheduleIdleRetry = true)
        {
            if (View == null)
                return;

            View.QueueDraw();
            if (!MacOS)
            {
                glArea?.RequestRedraw();
                glArea?.QueueDraw();
            }

            if (!scheduleIdleRetry)
                return;

            GLib.Idle.Add(() =>
            {
                if (_viewerCleanupDone || View == null)
                    return false;

                View.QueueDraw();
                if (!MacOS)
                {
                    glArea?.RequestRedraw();
                    glArea?.QueueDraw();
                }

                return false;
            });
        }
        /// It returns the coordinate of the selected image
        /// 
        /// @return The Coordinate property of the SelectedImage object.
        public ZCT GetCoordinate()
        {
            return CurrentImage?.Coordinate ?? new ZCT();
        }

        private bool TrySelectVisibleMaskAt(double worldX, double worldY, bool ctrlHeld)
        {
            if (SelectedImage?.Annotations == null)
                return false;

            PointD worldPoint = new PointD(worldX, worldY);
            ZCT coord = GetCoordinate();
            ROI hit = null;

            var candidates = new List<ROI>();
            candidates.AddRange(SelectedImage.Annotations);
            candidates.AddRange(GetZarrLabelOverlays(SelectedImage));

            // Match render order: selected masks are drawn last, so they must win
            // hit-testing before any non-selected mask underneath them.
            for (int pass = 0; pass < 2 && hit == null; pass++)
            {
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    ROI an = candidates[i];
                    if (an == null || an.type != ROI.Type.Mask || an.roiMask == null || an.coord != coord)
                        continue;

                    if (pass == 0 && !an.Selected)
                        continue;
                    if (pass == 1 && an.Selected)
                        continue;

                    if (Tools.HitTestMask(an, worldPoint, SelectedImage))
                    {
                        hit = an;
                        break;
                    }
                }
            }

            if (hit == null)
                return false;

            if (!ctrlHeld)
            {
                foreach (ROI other in candidates)
                {
                    if (other != hit)
                    {
                        other.Selected = false;
                        other.selectedPoints?.Clear();
                    }
                }
            }

            hit.Selected = true;
            hit.selectedPoints?.Clear();
            Tools.selectedROI = hit;
            UpdateView();
            return true;
        }

        /// It adds an image to the list of images, and then updates the GUI and the images
        /// 
        /// @param BioImage a class that contains the image data and metadata
        public void AddImage(BioImage im)
        {
            Images.Add(im);
            WorkspaceRecovery.Register(im);
            selectedIndex = Images.Count - 1;

            Initialize();
            UpdateImages(true);
            UpdateGUI();
            App.roiManager?.UpdateAnnotationList();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, im?.file ?? string.Empty);
        }

        public void SetZarrLabelOverlays(BioImage image, List<ROI> overlays, string? keyOverride = null)
        {
            if (image == null)
                return;

            string key = string.IsNullOrWhiteSpace(keyOverride) ? GetOverlayKey(image) : keyOverride;
            if (string.IsNullOrWhiteSpace(key))
                return;

            zarrLabelLoads.Cancel(image);
            zarrLabelLoadAttempted.Add(key);
            zarrLabelOverlays[key] = overlays ?? new List<ROI>();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, image?.file ?? string.Empty, overlays?.Count ?? 0, keyOverride ?? string.Empty);
        }

        public void RefreshZarrLabelOverlays(string? sourceOverride = null)
        {
            RefreshZarrLabelOverlays(SelectedImage, sourceOverride);
        }

        public void RefreshZarrLabelOverlays(BioImage image, string? sourceOverride = null)
        {
            if (Thread.CurrentThread != _gtkMainThread)
            {
                _ = ObserveZarrLabelLoadAsync(TabsView.InvokeOnGtkThreadAsync(() =>
                {
                    _ = QueueZarrLabelOverlays(image, sourceOverride, refresh: true);
                }));
                return;
            }

            _ = QueueZarrLabelOverlays(image, sourceOverride, refresh: true);
        }

        internal Task EnsureZarrLabelOverlaysAsync(BioImage image) => QueueZarrLabelOverlays(image);

        private Task QueueZarrLabelOverlays(BioImage image, string? sourceOverride = null, bool refresh = false)
        {
            if (image == null || _destroyRequested || _viewerCleanupDone || !Images.Contains(image))
                return Task.CompletedTask;

            string key = GetOverlayKey(image);
            if (string.IsNullOrWhiteSpace(key))
                return Task.CompletedTask;
            var pending = zarrLabelLoads.GetPending(image);
            if (!refresh)
            {
                if (pending != null)
                    return pending;
                if (zarrLabelLoads.GetFailure(image) is { } failure)
                    return failure.Completion;
                if (zarrLabelOverlays.ContainsKey(key) || zarrLabelLoadAttempted.Contains(key))
                    return Task.CompletedTask;
            }

            var source = BioLib.Zarr.CaptureLabelOverlaySource(image, sourceOverride);
            zarrLabelLoadAttempted.Add(key);
            var pendingLoad = zarrLabelLoads.Start(image, source.Path,
                token => BioLib.Zarr.LoadLabelOverlaysAsync(source, token),
                overlays => PublishZarrLabelOverlays(image, key, source.Path, overlays));
            if (!ReferenceEquals(pending, pendingLoad))
            {
                GLib.Timeout.Add(ZarrLabelLoadQueue.StatusDelayMilliseconds, () =>
                {
                    if (ReferenceEquals(zarrLabelLoads.GetPending(image), pendingLoad))
                        UpdateZarrLabelStatus(image);
                    return false;
                });
                _ = ObserveZarrLabelLoadAsync(pendingLoad, image);
            }
            return pendingLoad;
        }

        private bool PublishZarrLabelOverlays(BioImage image, string key, string source, List<ROI> overlays)
        {
            if (_destroyRequested || _viewerCleanupDone || !Images.Contains(image) || GetOverlayKey(image) != key)
                return false;

            if (overlays.Count == 0 && image.Annotations != null)
                overlays.AddRange(image.Annotations.Where(IsZarrLabelRoi));

            zarrLabelOverlays[key] = overlays;
            if (!string.IsNullOrEmpty(source))
                zarrLabelOverlays[source] = overlays;
            SyncZarrLabelAnnotations(image, overlays);
            try
            {
                if (ReferenceEquals(App.viewer, this))
                    App.roiManager?.UpdateAnnotationList();
                RequestDeferredRender();
                BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, source);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Refresh Zarr label display failed: {ex.Message}");
            }
            return true;
        }

        private async Task ObserveZarrLabelLoadAsync(Task pending, BioImage? image = null)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Load Zarr labels failed: {ex.Message}");
            }

            if (image == null)
                return;

            try
            {
                await TabsView.InvokeOnGtkThreadAsync(() => UpdateZarrLabelStatus(image)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Refresh Zarr label status failed: {ex.Message}");
            }
        }

        private void UpdateZarrLabelStatus(BioImage image)
        {
            if (!_destroyRequested && !_viewerCleanupDone && ReferenceEquals(App.viewer, this) &&
                ReferenceEquals(SelectedImage, image))
                UpdateStatus();
        }

        private List<ROI> GetZarrLabelOverlays(BioImage image)
        {
            _ = EnsureZarrLabelOverlaysAsync(image);
            string key = GetOverlayKey(image);
            if (zarrLabelOverlays.TryGetValue(key, out var overlays))
                return overlays;

            return image?.Annotations?.Where(IsZarrLabelRoi).ToList() ?? new List<ROI>();
        }

        public List<ROI> GetZarrLabelOverlaysForImage(BioImage image) => new(GetZarrLabelOverlays(image));
        private static bool IsZarrLabelRoi(ROI roi)
        {
            return roi != null &&
                   !string.IsNullOrWhiteSpace(roi.roiID) &&
                   roi.roiID.StartsWith("zarr-label:", StringComparison.OrdinalIgnoreCase);
        }

        private void SyncZarrLabelAnnotations(BioImage image, List<ROI> overlays)
        {
            if (image == null)
                return;

            image.Annotations.RemoveAll(IsZarrLabelRoi);

            if (overlays == null || overlays.Count == 0)
                return;

            foreach (var overlay in overlays)
            {
                if (!IsZarrLabelRoi(overlay))
                    continue;

                image.Annotations.Add(overlay);
            }
        }

        private static string GetOverlayKey(BioImage image)
        {
            if (image == null)
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(image.file))
                return image.file;

            return image.Filename ?? string.Empty;
        }

        double pxWmicron = 5;
        double pxHmicron = 5;
        /* A property of the class. */
        public double PxWmicron
        {
            get
            {
                var image = CurrentImage;
                if (image == null)
                    return 1;
                if (image.Type == BioImage.ImageType.pyramidal)
                    if (openSlide)
                    {
                        if (_openSlideBase?.Schema?.Resolutions != null && _openSlideBase.Schema.Resolutions.Count > 0)
                        {
                            int lev = OpenSlideGTK.TileUtil.GetLevel(_openSlideBase.Schema.Resolutions, Resolution);
                            lev = Math.Clamp(lev, 0, _openSlideBase.Schema.Resolutions.Count - 1);
                            return _openSlideBase.Schema.Resolutions[lev].UnitsPerPixel * pxWmicron;
                        }
                    }
                    else
                    {
                        if (_slideBase?.Schema?.Resolutions != null && _slideBase.Schema.Resolutions.Count > 0)
                        {
                            int lev = OpenSlideGTK.TileUtil.GetLevel(_slideBase.Schema.Resolutions, Resolution);
                            lev = Math.Clamp(lev, 0, _slideBase.Schema.Resolutions.Count - 1);
                            return _slideBase.Schema.Resolutions[lev].UnitsPerPixel * pxWmicron;
                        }
                    }

                return pxWmicron;
            }
            set
            {
                pxWmicron = value;
            }
        }
        public double PxHmicron
        {
            get
            {
                var image = CurrentImage;
                if (image == null)
                    return 1;
                if (image.Type == BioImage.ImageType.pyramidal)
                    if (openSlide)
                    {
                        if (_openSlideBase?.Schema?.Resolutions != null && _openSlideBase.Schema.Resolutions.Count > 0)
                        {
                            int lev = OpenSlideGTK.TileUtil.GetLevel(_openSlideBase.Schema.Resolutions, Resolution);
                            lev = Math.Clamp(lev, 0, _openSlideBase.Schema.Resolutions.Count - 1);
                            return _openSlideBase.Schema.Resolutions[lev].UnitsPerPixel * pxHmicron;
                        }
                    }
                    else
                    {
                        if (_slideBase?.Schema?.Resolutions != null && _slideBase.Schema.Resolutions.Count > 0)
                        {
                            int lev = OpenSlideGTK.TileUtil.GetLevel(_slideBase.Schema.Resolutions, Resolution);
                            lev = Math.Clamp(lev, 0, _slideBase.Schema.Resolutions.Count - 1);
                            return _slideBase.Schema.Resolutions[lev].UnitsPerPixel * pxHmicron;
                        }
                    }
                return pxHmicron;
            }
            set
            {
                pxHmicron = value;
            }
        }
        bool allowNavigation = true;
        public bool AllowNavigation
        {
            get { return allowNavigation; }
            set { allowNavigation = value; }
        }

        public bool ShowMasks { get; set; } = true;
        public bool ShowOverview { get; set; } = true;
        private readonly Dictionary<string, List<ROI>> zarrLabelOverlays = new Dictionary<string, List<ROI>>();
        private readonly HashSet<string> zarrLabelLoadAttempted = new HashSet<string>();
        private readonly ZarrLabelLoadQueue zarrLabelLoads = new(TabsView.InvokeOnGtkThreadAsync);
        /* Getting the selected buffer from the selected image. */
        public static AForge.Bitmap SelectedBuffer
        {
            get
            {
                int ind = SelectedImage.GetFrameIndex(SelectedImage.Coordinate.Z, SelectedImage.Coordinate.C, SelectedImage.Coordinate.T);
                return SelectedImage.Buffers[ind];
            }
        }
        int selectedIndex = 0;
        public int SelectedIndex
        {
            get 
            { 
                if(selectedIndex >= Images.Count)
                    selectedIndex = Images.Count - 1;  
                return selectedIndex;
            }
            set
            {
                if (value >= 0 && value < Images.Count)
                    selectedIndex = value;
            }
        }
        // Paint and loader callbacks can run while a different viewer has focus.
        private BioImage CurrentImage => Images.Count > 0 && SelectedIndex >= 0 ? Images[SelectedIndex] : null;
        Menu imagesMenu;
        public static List<ROI> selectedAnnotations
        {
            get
            {
                List<ROI> rois = new List<ROI>();
                foreach (var item in SelectedImage.Annotations)
                {
                    if (item != null && item.Selected)
                        rois.Add(item);
                }
                if (App.viewer != null)
                {
                    foreach (var item in App.viewer.GetZarrLabelOverlaysForImage(SelectedImage))
                    {
                        if (item != null && item.Selected)
                            rois.Add(item);
                    }
                }
                return rois;
            }
        }
#pragma warning disable 649
        [Builder.Object]
        private Gtk.Scale zBar;
        [Builder.Object]
        private Gtk.Scale tBar;
        [Builder.Object]
        private Gtk.Scale cBar;
        [Builder.Object]
        private Gtk.Label statusLabel;
        [Builder.Object]
        private Gtk.Stack rgbStack;
        [Builder.Object]
        private Gtk.Grid grid;
        [Builder.Object]
        private Gtk.Box rgbBox;
        [Builder.Object]
        private Gtk.Box controlsBox;
        [Builder.Object]
        public Gtk.Box mainBox;
        [Builder.Object]
        private Gtk.ComboBox rBox;
        [Builder.Object]
        private Gtk.ComboBox gBox;
        [Builder.Object]
        private Gtk.ComboBox bBox;
        [Builder.Object]
        private Gtk.Scrollbar hScroll;
        [Builder.Object]
        private Gtk.Scrollbar vScroll;
        [Builder.Object]
        public Menu contextMenu;
        private MenuItem retryZarrLabels = null!;
        [Builder.Object]
        private MenuItem goToOriginMenu;
        [Builder.Object]
        private MenuItem goToImageMenu;
        [Builder.Object]
        private MenuItem overView;
        [Builder.Object]
        private MenuItem roi;
        [Builder.Object]
        private Menu roiMenu;
        [Builder.Object]
        private MenuItem roiShow;
        [Builder.Object]
        private MenuItem roiHide;
        [Builder.Object]
        private MenuItem roiDelete;
        [Builder.Object]
        private MenuItem roiID;
        [Builder.Object]
        private MenuItem copy;
        [Builder.Object]
        private MenuItem paste;
        [Builder.Object]
        private MenuItem draw;
        [Builder.Object]
        private MenuItem fill;
        [Builder.Object]
        private Menu barMenu;
        [Builder.Object]
        private MenuItem play;
        [Builder.Object]
        private MenuItem stop;
        [Builder.Object]
        private MenuItem playSpeed;
        [Builder.Object]
        private MenuItem setValueRange;
        [Builder.Object]
        private MenuItem loop;
#pragma warning restore 649
        #endregion


        private SKDrawingArea sk = new SKDrawingArea();
        private Widget currentView;

        public SlideGLArea glArea;
        public SlideRenderer slideRenderer;
        public SKSlideRenderer sKSlideRenderer;
        public GLWindow window;
        public static bool MacOS = false;

        #region Constructors / Destructors

        /// The function creates an ImageView object using a BioImage object and returns it.
        /// 
        /// @param BioImage The BioImage parameter is an object that represents an image in a biological
        /// context. It likely contains information about the image file, such as the filename, and
        /// possibly additional metadata related to the image.
        /// 
        /// @return The method is returning an instance of the ImageView class.
        public static ImageView Create(BioImage bm)
        {
            string gladePath = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Environment.ProcessPath)!,
                "Glade",
                "ImageView.glade");
            if (App.tools == null)
                App.tools = Tools.Create();
            Builder builder = new Builder();
            builder.AddFromFile(gladePath);

            var imageViewObj = builder.GetObject("imageView");
            ImageView v = new ImageView(builder, imageViewObj.Handle, bm);
            v.Title = bm.Filename;
            lock (openViewers)
                openViewers.Add(v);
            WorkspaceRecovery.Register(bm);

            return v;
        }

        internal static ImageView[] GetOpenViewers()
        {
            lock (openViewers)
                return openViewers.ToArray();
        }

        /* The above code is a constructor for the ImageView class in C#. It takes in a Builder object,
        a handle, and a BioImage object as parameters. */
        protected ImageView(Builder builder, IntPtr handle, BioImage im) : base(handle)
        {
            _builder = builder;
            App.viewer = this;
            builder.Autoconnect(this);
            var gameWindowSettings = new GameWindowSettings()
            {
                UpdateFrequency = 60,
            };
            NativeWindowSettings nativeSettings;

            if (OperatingSystem.IsMacOS())
            {
                MacOS = true;
                // Create the renderer bridge
                View = new SKDrawingArea();
                sKSlideRenderer = new SKSlideRenderer((SKDrawingArea)View);
            }
            else if (OperatingSystem.IsLinux())
            {
                // Install the application callback before GLFW creates its hidden
                // context. Otherwise Wayland platform messages are handled by
                // OpenTK's default callback, which throws GLFWException.
                GLFWProvider.SetErrorCallback((error, description) =>
                {
                });
                nativeSettings = new NativeWindowSettings()
                {
                    ClientSize = new Vector2i(600, 400),
                    Title = "OpenGL Context",
                    StartVisible = false,  // Window starts hidden
                    API = ContextAPI.OpenGL,
                    Profile = ContextProfile.Core,
                    APIVersion = new Version(3, 3)
                };
                //tileCopy = new TileCopyGL(gameWindowSettings, nativeSettings);
                Environment.SetEnvironmentVariable("GDK_BACKEND", "x11");
                Environment.SetEnvironmentVariable("GTK_BACKEND", "x11");
                if (im.isPyramidal)
                {
                    window = new GLWindow(gameWindowSettings, nativeSettings);
                    View = new SlideGLArea();
                    ((SlideGLArea)View).OnSkiaRender += RenderSkia;
                    slideRenderer = new SlideRenderer((SlideGLArea)View);
                }
                else
                {
                    View = new SlideArea();
                    ((SlideArea)View).OnSkiaRender += RenderSkia;
                }

            }
            else if (OperatingSystem.IsWindows())
            {
                nativeSettings = new NativeWindowSettings()
                {
                    ClientSize = new Vector2i(600, 400),
                    Location = new Vector2i(0, 0),
                    Title = "OpenGL Context",
                    StartVisible = false,  // Window starts hidden
                    API = ContextAPI.OpenGL,
                    Profile = ContextProfile.Core,
                    APIVersion = new Version(3, 3)
                };
                if (im.isPyramidal)
                {
                    window = new GLWindow(gameWindowSettings, nativeSettings);
                    View = new SlideGLArea();
                    ((SlideGLArea)View).OnSkiaRender += RenderSkia;
                    slideRenderer = new SlideRenderer((SlideGLArea)View);
                }
                else
                {
                    View = new SlideArea();
                    ((SlideArea)View).OnSkiaRender += RenderSkia;
                }
                GLFWProvider.SetErrorCallback((error, description) =>
                {
                });
            }

            if (MacOS)
            {
                if (im.isPyramidal)
                {
                    // Set the source based on image type
                    if (im.OpenSlideBase != null)
                    {
                        sKSlideRenderer.SetSource(im.OpenSlideBase);
                    }
                    else if (im.SlideBase != null)
                    {
                        sKSlideRenderer.SetSource(im.SlideBase);
                    }
                }
            }
            else
            {
                if (View is SlideGLArea slideGlArea)
                {
                    slideGlArea.GetPyramidPreview = GetPyramidPreview;
                    slideGlArea.RequestViewportRender = RequestDeferredRender;
                }

                // Set the source based on image type
                if (slideRenderer != null && im.OpenSlideBase != null)
                {
                    slideRenderer.SetSource(im.OpenSlideBase);
                }
                else if (slideRenderer != null && im.SlideBase != null)
                {
                    slideRenderer.SetSource(im.SlideBase);
                }
                if (!im.isPyramidal)
                    View.Name = "View";
            }
            View.Expand = true;
            grid.Attach(View, 0, 0, 1, 1);
            View.Show();
            roi.Submenu = roiMenu;
            UpdateRoiMenuState();
            roi.ShowAll();
            AddImage(im);
            ShowMasks = true;
            pxWmicron = SelectedImage.PhysicalSizeX;
            pxHmicron = SelectedImage.PhysicalSizeY;
            SetupHandlers();
            EnsureInitialPyramidalRender();
            Function.InitializeContextMenu();
            this.Scale = new SizeF(1, 1);
            // Set the text column to display for comboboxs.
            var rendererr = new CellRendererText { Ellipsize = Pango.EllipsizeMode.End };
            rBox.PackStart(rendererr, false);
            rBox.AddAttribute(rendererr, "text", 0);
            var rendererg = new CellRendererText { Ellipsize = Pango.EllipsizeMode.End };
            gBox.PackStart(rendererg, false);
            gBox.AddAttribute(rendererg, "text", 0);
            var rendererb = new CellRendererText { Ellipsize = Pango.EllipsizeMode.End };
            bBox.PackStart(rendererb, false);
            bBox.AddAttribute(rendererb, "text", 0);
            UpdateScrollBars();
            SetInitialWindowSize(im);

            Gtk.Application.Invoke((s, e) =>
            {
                if (_maximizeOnFirstShow)
                {
                    Maximize();
                    _maximizeOnFirstShow = false;
                }
                if (CurrentImage != null)
                    GoToImage(SelectedIndex);
            });

            //App.ApplyStyles(this);
        }

        private void SetInitialWindowSize(BioImage image)
        {
            int width = image.Resolutions.Count > 0 ? Math.Max(1, image.Resolutions[0].SizeX) : 600;
            int height = image.Resolutions.Count > 0 ? Math.Max(1, image.Resolutions[0].SizeY) : 400;
            Display display = Display.Default;
            Gdk.Monitor monitor = display?.PrimaryMonitor;
            if (monitor == null && display?.NMonitors > 0)
                monitor = display.GetMonitor(0);

            if (monitor != null)
            {
                Gdk.Rectangle workarea = monitor.Workarea;
                int maxWidth = Math.Max(1, workarea.Width - 64);
                int maxHeight = Math.Max(1, workarea.Height - 144);
                _maximizeOnFirstShow = width > maxWidth || height > maxHeight;
                width = Math.Min(width, maxWidth);
                height = Math.Min(height, maxHeight);
            }

            // Include the controls in the opening size while leaving the canvas free to shrink.
            vScroll.GetPreferredWidth(out _, out int scrollbarWidth);
            hScroll.GetPreferredHeight(out _, out int scrollbarHeight);
            statusLabel.GetPreferredHeight(out _, out int statusHeight);
            controlsBox.GetPreferredHeight(out _, out int controlsHeight);
            SetDefaultSize(width + scrollbarWidth, height + scrollbarHeight + statusHeight + controlsHeight);
        }
        /*
        GRBackendRenderTarget _renderTarget;
        GRContext _grContext;
        SKSurface _skSurface;
        private void InitializeSkia()
        {
            // 1. Get the High-DPI scaling factor for the laptop screen
            int scale = ScaleFactor;
            int width = AllocatedWidth * scale;
            int height = AllocatedHeight * scale;

            if (width <= 0 || height <= 0) return;

            // 2. Query the current GL state for the framebuffer configuration
            GL.GetInteger(GetPName.FramebufferBinding, out int framebufferId);
            GL.GetInteger(GetPName.Samples, out int samples); // <--- This fills your 'samples'
                                                              // Get Stencil Bits with a fallback
            int stencil;
            try
            {
                // 0x0D57 is the GL constant for STENCIL_BITS
                GL.GetInteger((GetPName)0x0D57, out stencil);
            }
            catch
            {
                stencil = 8; // Standard fallback for Skia
            }

            var glInfo = new GRGlFramebufferInfo(
            fboId: (uint)framebufferId,
            format: 0x8058); // GL_RGBA8

            // 4. Create the render target with physical pixel dimensions
            _renderTarget = new GRBackendRenderTarget(
                width,
                height,
                samples,
                stencil,
                glInfo);

            // 5. Create the context and surface
            _grContext = GRContext.CreateGl();
            _skSurface = SKSurface.Create(_grContext, _renderTarget, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888);
        }
        */
        /// <summary>
        /// Called by SlideGLArea during the Skia rendering phase.
        /// Draws annotations on top of the GL-rendered tiles.
        /// </summary>
        private void RenderSkia(SKCanvas canvas, int width, int height)
        {
            try
            {
                using (new SKAutoCanvasRestore(canvas, true))
                {
                    // SlideGLArea renders to a physical-pixel framebuffer, while
                    // SKDrawingArea creates a logical-size surface.
                    if (View is SlideGLArea)
                        canvas.Scale(Math.Max(1, View.ScaleFactor));

                    using var paint = new SKPaint
                    {
                        Color = SKColors.Gray,
                        BlendMode = SKBlendMode.SrcOver,
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill
                    };
                    int i = 0;
                    foreach (BioImage im in Images)
                    {
                        using (new SKAutoCanvasRestore(canvas, true))
                        {
                            List<ROI> rois = BuildRenderableRois(im);
                            if (!im.isPyramidal)
                            {
                                var rp = ToScreenRectForImage(im, im.StageSizeX * im.PhysicalSizeX,
                                    im.StageSizeX * im.PhysicalSizeY, im.SizeX * im.PhysicalSizeX, im.SizeY * im.PhysicalSizeY);
                                canvas.DrawImage(SKImages[i], ToRectangle((float)rp.X, (float)rp.Y, (float)rp.W, (float)rp.H), paint);
                            }
                            if (rois.Count > 0 || ReferenceEquals(onnxPreview?.Image, im))
                                RenderSkiaAnnotations(canvas, width, height, im);
                        }
                        i++;
                    }
                }

                SKImageInfo inf = new SKImageInfo(width, height);
                Plugins.Render(this, new SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs(canvas.Surface, inf));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Annotation render error: {ex.Message}");
            }

            // Keep the overview independent of annotation/plugin failures and
            // always draw it last. Its bounds are expressed in logical pixels.
            try
            {
                using (new SKAutoCanvasRestore(canvas, true))
                {
                    if (View is SlideGLArea)
                        canvas.Scale(Math.Max(1, View.ScaleFactor));
                    DrawOverview(canvas);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Overview render error: {ex.Message}");
            }
        }
        private PointD ToScreenSpaceForImage(BioImage image, PointD p)
        {
            if (image != null && image.isPyramidal)
            {
                double resolution = image.Resolution > 0 ? image.Resolution : 1;
                PointD origin = image.PyramidalOrigin;
                return new PointD((p.X - origin.X) / resolution, (p.Y - origin.Y) / resolution);
            }

            double dx = (pxWmicron * (Origin.X)) * Scale.Width;
            double dy = (pxHmicron * (Origin.Y)) * Scale.Height;
            return new PointD((PxWmicron * p.X * Scale.Width + dx), (PxHmicron * p.Y * Scale.Height + dy));
        }

        private RectangleD ToScreenRectForImage(BioImage image, double x, double y, double w, double h)
        {
            if (image != null && image.isPyramidal)
            {
                double resolution = image.Resolution > 0 ? image.Resolution : 1;
                PointD origin = image.PyramidalOrigin;
                return new RectangleD(
                    (x - origin.X) / resolution,
                    (y - origin.Y) / resolution,
                    w / resolution,
                    h / resolution);
            }

            double dx = (pxWmicron * (Origin.X)) * Scale.Width;
            double dy = (pxHmicron * (Origin.Y)) * Scale.Height;
            return new RectangleD(
                (PxWmicron * x * Scale.Width + dx),
                (PxHmicron * y * Scale.Height + dy),
                (PxWmicron * w * Scale.Width),
                (PxHmicron * h * Scale.Height));
        }

        private void RenderSkiaAnnotations(SKCanvas canvas, int width, int height, BioImage im)
        {
            try
            {
                canvas.Save();

                var paint = new SKPaint
                {
                    Color = SKColors.Gray,
                    BlendMode = SKBlendMode.SrcOver,
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill
                };

                canvas.Save();
                List<ROI> rois = BuildRenderableRois(im);
                int ri = 0;
                ZCT co = im?.Coordinate ?? new ZCT();
                if (rois.Count > 0)
                {
                    List<ROI> selectedMasks = new List<ROI>();
                    foreach (ROI an in rois)
                    {
                            if (an.coord != co)
                                continue;
                            if (Mode == ViewMode.RGBImage)
                            {
                                if (!showRROIs && an.coord.C == 0)
                                    continue;
                                if (!showGROIs && an.coord.C == 1)
                                    continue;
                                if (!showBROIs && an.coord.C == 2)
                                    continue;
                            }
                            if (an.Selected)
                            {
                                paint.Color = SKColors.Magenta;
                            }
                            else
                                paint.Color = new SKColor(an.strokeColor.R, an.strokeColor.G, an.strokeColor.B);
                            paint.StrokeWidth = (float)an.strokeWidth;
                            paint.Style = SKPaintStyle.Stroke;
                            PointF pc = new PointF((float)(an.BoundingBox.X + (an.BoundingBox.W / 2)), (float)(an.BoundingBox.Y + (an.BoundingBox.H / 2)));
                            float widths = ROI.selectBoxSize * (float)Resolution;
                            
                            if (an.type == ROI.Type.Mask && ShowMasks && an.coord == co)
                            {
                                if (an.roiMask == null)
                                    continue;
                                if (an.Selected)
                                {
                                    selectedMasks.Add(an);
                                    continue;
                                }
                                paint.Style = SKPaintStyle.Fill;
                                var maskBounds = ViewerSpatialCalibration.MaskDisplayBounds(im, an);
                                RectangleD p = ToScreenRectForImage(im, maskBounds.X, maskBounds.Y, maskBounds.W, maskBounds.H);
                                if (!IsScreenRectVisible(p, width, height))
                                    continue;
                                using SKImage sim = MaskToSKImage(an.roiMask, Color.FromArgb(maskOverlayAlpha, an.fillColor.R, an.fillColor.G, an.fillColor.B), maskOverlayAlpha);
                                canvas.DrawImage(sim, ToRectangle((float)p.X, (float)p.Y, (float)p.W, (float)p.H), paint);
                                continue;
                            }
                            else
                            if (an.type == ROI.Type.Point)
                            {
                                RectangleD r1 = ToScreenRect(an.Point.X, an.Point.Y, ToViewW(3), ToViewH(3));
                                canvas.DrawCircle((float)r1.X, (float)r1.Y, 3, paint);
                            }
                            else
                            if (an.type == ROI.Type.Line)
                            {
                                for (int p = 0; p < an.Points.Count - 1; p++)
                                {
                                    PointD p1 = ToScreenSpaceForImage(im, an.Points[p]);
                                    PointD p2 = ToScreenSpaceForImage(im, an.Points[p + 1]);
                                    canvas.DrawLine(new SKPoint((float)p1.X, (float)p1.Y), new SKPoint((float)p2.X, (float)p2.Y), paint);
                                }
                            }
                            else
                            if (an.type == ROI.Type.Rectangle)
                            {
                                RectangleD rectt = ToScreenRectForImage(im, an.BoundingBox.X, an.BoundingBox.Y, an.BoundingBox.W, an.BoundingBox.H);
                                canvas.DrawRect((float)rectt.X, (float)rectt.Y, (float)rectt.W, (float)rectt.H, paint);
                            }
                            else
                            if (an.type == ROI.Type.Ellipse)
                            {
                                RectangleD rect = ToScreenRectForImage(im, an.BoundingBox.X, an.BoundingBox.Y, an.BoundingBox.W, an.BoundingBox.H);
                                // RectangleD stores the ellipse's outer bounds. The
                                // float overload takes a center and radii, not a
                                // top-left corner and size, which displaced the oval
                                // by half its width and height on the Skia/macOS path.
                                canvas.DrawOval(ToRectangle((float)rect.X, (float)rect.Y, (float)rect.W, (float)rect.H), paint);
                            }
                            else
                            if ((an.type == ROI.Type.Polygon && an.closed))
                            {
                                for (int p = 0; p < an.Points.Count - 1; p++)
                                {
                                    PointD p1 = ToScreenSpaceForImage(im, an.Points[p]);
                                    PointD p2 = ToScreenSpaceForImage(im, an.Points[p + 1]);
                                    canvas.DrawLine(new SKPoint((float)p1.X, (float)p1.Y), new SKPoint((float)p2.X, (float)p2.Y), paint);
                                }
                                 PointD pp1 = ToScreenSpaceForImage(im, an.Points[0]);
                                 PointD pp2 = ToScreenSpaceForImage(im, an.Points[an.Points.Count - 1]);
                                 canvas.DrawLine(new SKPoint((float)pp1.X, (float)pp1.Y), new SKPoint((float)pp2.X, (float)pp2.Y), paint);
                            }
                            else
                            if ((an.type == ROI.Type.Polygon && !an.closed) || an.type == ROI.Type.Polyline)
                            {
                                for (int p = 0; p < an.Points.Count - 1; p++)
                                {
                                    PointD p1 = ToScreenSpaceForImage(im, an.Points[p]);
                                    PointD p2 = ToScreenSpaceForImage(im, an.Points[p + 1]);
                                    canvas.DrawLine(new SKPoint((float)p1.X, (float)p1.Y), new SKPoint((float)p2.X, (float)p2.Y), paint);
                                }
                            }
                            else
                            if (an.type == ROI.Type.Freeform)
                            {
                                for (int p = 0; p < an.Points.Count - 1; p++)
                                {
                                    PointD p1 = ToScreenSpaceForImage(im, an.Points[p]);
                                    PointD p2 = ToScreenSpaceForImage(im, an.Points[p + 1]);
                                    canvas.DrawLine(new SKPoint((float)p1.X, (float)p1.Y), new SKPoint((float)p2.X, (float)p2.Y), paint);
                                }
                                PointD pp1 = ToScreenSpaceForImage(im, an.Points[0]);
                                PointD pp2 = ToScreenSpaceForImage(im, an.Points[an.Points.Count - 1]);
                                canvas.DrawLine(new SKPoint((float)pp1.X, (float)pp1.Y), new SKPoint((float)pp2.X, (float)pp2.Y), paint);
                            }
                            else
                            if (an.type == ROI.Type.Label)
                            {
                                PointD p = ToScreenSpaceForImage(im, an.Point);
                                canvas.DrawText(an.Text, (float)p.X, (float)p.Y, new SKFont(SKTypeface.Default, an.fontSize, 1, 0), paint);
                            }

                            if (ROIManager.showText)
                            {
                                RectangleD p = ToScreenRectForImage(im, an.Point.X, an.Point.Y, 1, 1);
                                canvas.DrawText(an.Text, (float)p.X, (float)p.Y, new SKFont(SKTypeface.Default, an.fontSize, 1, 0), paint);
                            }
                            if (ROIManager.showBounds && an.type != ROI.Type.Rectangle && an.type != ROI.Type.Mask && an.type != ROI.Type.Label)
                            {
                                RectangleD rrf = ToScreenRectForImage(im, an.BoundingBox.X, an.BoundingBox.Y, an.BoundingBox.W, an.BoundingBox.H);
                                canvas.DrawRect((float)rrf.X, (float)rrf.Y, (float)rrf.W, (float)rrf.H, paint);
                            }
                            paint.Color = SKColors.Red;
                            if (!(an.type == ROI.Type.Freeform && !an.Selected) && an.type != ROI.Type.Mask)
                                foreach (RectangleD re in an.GetSelectBoxes(1))
                                {
                                    RectangleD recd = ToScreenRectForImage(im, re.X, re.Y, re.W, re.H);
                                    canvas.DrawRect((float)recd.X, (float)recd.Y, (float)recd.W, (float)recd.H, paint);
                                }
                            if (an.type != ROI.Type.Mask)
                            {
                                //Lets draw the selection Boxes.
                                List<RectangleD> rects = new List<RectangleD>();
                                RectangleD[] sels = an.GetSelectBoxes(widths);
                                for (int p = 0; p < an.selectedPoints.Count; p++)
                                {
                                    if (an.selectedPoints[p] < an.GetPointCount())
                                    {
                                        rects.Add(sels[an.selectedPoints[p]]);
                                    }
                                }
                                //Lets draw selected selection boxes.
                                paint.Color = SKColors.Blue;
                                if (rects.Count > 0)
                                {
                                    int ind = 0;
                                    foreach (RectangleD re in an.GetSelectBoxes(1))
                                    {
                                        RectangleD recd = ToScreenRectForImage(im, re.X, re.Y, re.W, re.H);
                                        if (an.selectedPoints.Contains(ind))
                                        {
                                            canvas.DrawRect((float)recd.X, (float)recd.Y, (float)recd.W, (float)recd.H, paint);
                                        }
                                        ind++;
                                    }
                                }
                                rects.Clear();
                            }
                            ri++;
                        }
                    foreach (ROI an in selectedMasks)
                    {
                        if (an == null || an.roiMask == null)
                            continue;
                        paint.Style = SKPaintStyle.Fill;
                        var maskBounds = ViewerSpatialCalibration.MaskDisplayBounds(im, an);
                        RectangleD p = ToScreenRectForImage(im, maskBounds.X, maskBounds.Y, maskBounds.W, maskBounds.H);
                        if (!IsScreenRectVisible(p, width, height))
                            continue;
                        using SKImage sim = MaskToSKImage(an.roiMask, Color.FromArgb(220, 0, 120, 255), 220);
                        canvas.DrawImage(sim, ToRectangle((float)p.X, (float)p.Y, (float)p.W, (float)p.H), paint);
                        paint.Style = SKPaintStyle.Stroke;
                        paint.Color = SKColors.Blue;
                        paint.StrokeWidth = 2;
                        canvas.DrawRect(ToRectangle((float)p.X, (float)p.Y, (float)p.W, (float)p.H), paint);
                    }
                }
                if (onnxPreview is { } preview && ReferenceEquals(preview.Image, im) && preview.Roi.coord == co)
                {
                    var bounds = ViewerSpatialCalibration.MaskDisplayBounds(im, preview.Roi);
                    var rect = ToScreenRectForImage(im, bounds.X, bounds.Y, bounds.W, bounds.H);
                    if (IsScreenRectVisible(rect, width, height))
                        canvas.DrawImage(preview.Raster, ToRectangle((float)rect.X, (float)rect.Y, (float)rect.W, (float)rect.H));
                }
                canvas.Restore();
                SKImageInfo inf = new SKImageInfo(width, height);
                // Plugin rendering hook
                Plugins.Render(this, new SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs(canvas.Surface, inf));
                paint.Dispose();
                canvas.Restore();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Annotation render error: {ex.Message}");
            }
        }

        private List<ROI> BuildRenderableRois(BioImage image)
        {
            if (!ShowROIs)
                return new List<ROI>();

            List<ROI> rois = image?.Annotations?.ToList() ?? new List<ROI>();
            List<ROI> overlays = GetZarrLabelOverlays(image);
            if (overlays.Count == 0)
                return rois;

            HashSet<ROI> existing = new HashSet<ROI>(rois.Where(r => r != null));
            foreach (ROI overlay in overlays)
            {
                if (overlay != null && existing.Add(overlay))
                    rois.Add(overlay);
            }
            return rois;
        }

        private static bool IsScreenRectVisible(RectangleD rect, int width, int height)
        {
            if (rect.W <= 0 || rect.H <= 0 || width <= 0 || height <= 0)
                return false;

            return rect.X < width &&
                   rect.Y < height &&
                   rect.X + rect.W > 0 &&
                   rect.Y + rect.H > 0;
        }
        public static SKImage BitmapToSKImage(Bitmap bmp)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);

            var data = bmp.LockBits(
                rect,
                ImageLockMode.ReadOnly,
                AForge.PixelFormat.Format32bppArgb); // This is BGRA in memory

            try
            {
                var info = new SKImageInfo(
                    bmp.Width,
                    bmp.Height,
                    SKColorType.Bgra8888,
                    SKAlphaType.Premul);

                var pixmap = new SKPixmap(info, data.Scan0, data.Stride);

                return SKImage.FromPixels(pixmap);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private static SKImage MaskToSKImage(ROI.Mask mask, Color color, byte alpha)
        {
            if (mask == null || mask.Width <= 0 || mask.Height <= 0)
                return SKImage.FromBitmap(new SKBitmap(1, 1));

            byte[] values = mask.GetBytes();
            int width = mask.Width;
            int height = mask.Height;
            int pixelCount = width * height;
            byte[] bgra = new byte[pixelCount * 4];
            int count = Math.Min(pixelCount, values?.Length ?? 0);

            for (int i = 0; i < count; i++)
            {
                if (values[i] == 0)
                    continue;

                int d = i * 4;
                bgra[d + 0] = color.B;
                bgra[d + 1] = color.G;
                bgra[d + 2] = color.R;
                bgra[d + 3] = alpha;
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var data = SKData.CreateCopy(bgra);
            var pixmap = new SKPixmap(info, data.Data, info.RowBytes);
            return SKImage.FromPixels(pixmap, (address, context) => data.Dispose(), null);
        }
        /*
        /// <summary>
        /// Draw the overview/minimap (extracted helper)
        /// </summary>
        private void DrawOverview(SKCanvas canvas, SKPaint paint)
        {
            var ims = BitmapToSKImage(overviewImage.GetImageRGBA(overviewImage.LittleEndian));
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawImage(ims, 0, 0, paint);

            paint.Style = SKPaintStyle.Stroke;
            paint.Color = SKColors.Gray;
            canvas.DrawRect(overview.X, overview.Y, overview.Width, overview.Height, paint);

            // Draw viewport indicator
            paint.Color = SKColors.Red;
            // ... existing viewport rect calculation ...

            ims.Dispose();
        }
        */
        // Immediate render for interactive operations like panning
        public void RequestImmediateRender()
        {
            UpdateView(true);
        }

        private void CleanupViewerResources()
        {
            if (_viewerCleanupDone)
                return;

            _viewerCleanupDone = true;
            onnxPreview?.Raster.Dispose();
            onnxPreview = null;
            zarrLabelLoads.Close();
            StopTimePlayback();
            cachedTimingImage = null;
            cachedTimingTask = null;

            _tileFetchCancellation?.Cancel();
            _tileFetchCancellation?.Dispose();
            _tileFetchCancellation = null;

            lock (_pendingTileFetches)
            {
                _pendingTileFetches.Clear();
            }

            InvalidateOverview();

            slideRenderer?.ClearCache();
            slideRenderer = null;
            sKSlideRenderer?.Dispose();
            sKSlideRenderer = null;
        }

        private static SkiaSharp.SKRect ToRectangle(float x1, float y1, float x2, float y2)
        {
            return new SkiaSharp.SKRect()
            {
                Location = new SKPoint(x1, y1),
                Size = new SKSize(x2, y2)
            };
        }
        private bool refresh = false;
        SKImage overviewSKImage;
        private bool _viewerCleanupDone = false;
        private bool _destroyRequested = false;
        private async Task PrefetchSurroundingTiles(Extent viewportExtent, int level)
        {
            if (_viewerCleanupDone)
                return;
            // Cancel any pending prefetch operations
            _tileFetchCancellation?.Cancel();
            _tileFetchCancellation = new CancellationTokenSource();
            var token = _tileFetchCancellation.Token;

            // Expand viewport by 1 tile in each direction for prefetching
            var expandedExtent = new Extent(
                viewportExtent.MinX - 256,
                viewportExtent.MinY - 256,
                viewportExtent.MaxX + 256,
                viewportExtent.MaxY + 256
            );
            IEnumerable<TileInfo> tileInfos;
            if (SelectedImage.OpenSlideBase != null)
                tileInfos = SelectedImage.OpenSlideBase.Schema.GetTileInfos(expandedExtent, level);
            else
                tileInfos = SelectedImage.SlideBase.Schema.GetTileInfos(expandedExtent, level);
            // Start fetching tiles asynchronously
            var fetchTasks = new List<Task>();
            foreach (var tileInfo in tileInfos)
            {
                if (token.IsCancellationRequested) break;

                var coord = SelectedImage.Coordinate;
                var info = new Info(coord, tileInfo.Index, tileInfo.Extent, level);
                string pendingKey = $"{coord.Z}:{coord.C}:{coord.T}:{tileInfo.Index.Level}:{tileInfo.Index.Col}:{tileInfo.Index.Row}";

                // Check the active source cache before scheduling another fetch.
                if (SelectedImage.OpenSlideBase != null)
                {
                    if (SelectedImage.OpenSlideBase.cache.GetTile(info) != null)
                        continue;
                }
                else
                {
                    BioLib.TileInformation tf = new TileInformation(tileInfo.Index, tileInfo.Extent, SelectedImage.Coordinate);
                    if (SelectedImage.SlideBase.cache.GetTile(tf) != null)
                        continue;
                }

                // Start async fetch if not already pending
                if (!_pendingTileFetches.ContainsKey(pendingKey))
                {
                    var fetchTask = Task.Run(async () =>
                    {
                        try
                        {
                            if (SelectedImage.OpenSlideBase != null)
                            {
                                Info inf = new Info(coord, tileInfo.Index, tileInfo.Extent, tileInfo.Index.Level);
                                var tile = await SelectedImage.OpenSlideBase.cache.GetTile(inf);
                                return tile;
                            }
                            else
                            {
                                TileInformation tf = new TileInformation(tileInfo.Index, tileInfo.Extent, coord);
                                var tile = await SelectedImage.SlideBase.cache.GetTile(tf);
                                return tile;
                            }
                        }
                        catch (Exception)
                        {
                            return null;
                        }
                    }, token);

                    _pendingTileFetches[pendingKey] = fetchTask;
                    fetchTasks.Add(fetchTask);
                }
            }

            // Don't await - let prefetching happen in background
            _ = Task.WhenAll(fetchTasks).ContinueWith(t =>
            {
                // Clean up completed fetches
                lock (_pendingTileFetches)
                {
                    var completed = _pendingTileFetches
                        .Where(kvp => kvp.Value.IsCompleted)
                        .Select(kvp => kvp.Key)
                        .ToList();

                    foreach (var key in completed)
                        _pendingTileFetches.Remove(key);
                }

                // Request a render update if we prefetched any tiles
                if (fetchTasks.Count > 0 && !token.IsCancellationRequested)
                    RequestDeferredRender();
            }, token);
        }
        public void RequestDeferredRender()
        {
            if (_viewerCleanupDone)
                return;
            if (System.Threading.Interlocked.Exchange(ref _deferredRenderQueued, 1) == 1)
                return;

            GLib.Timeout.Add(16, () =>
            {
                if (_viewerCleanupDone)
                {
                    System.Threading.Interlocked.Exchange(ref _deferredRenderQueued, 0);
                    return false;
                }

                try
                {
                    ExecuteDeferredRender();
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _deferredRenderQueued, 0);
                }
                return false;
            });
        }
        private void ExecuteDeferredRender()
        {
            if (_viewerCleanupDone)
                return;
            // Run directly if already on the GTK main thread so panning and zooming
            // update immediately. Post via Invoke only for background-thread callers.
            if (Thread.CurrentThread == _gtkMainThread)
                DoRender();
            else
                Gtk.Application.Invoke((sender, args) => DoRender());
        }
        private void DoRender()
        {
            var image = CurrentImage;
            if (_viewerCleanupDone || image?.isPyramidal != true)
                return;

            EnsureOverviewCurrent(image);
            if (MacOS)
            {
                AForge.Size s;
                if (View.AllocatedWidth <= 1 || View.AllocatedHeight <= 1)
                    s = new AForge.Size(600, 400);
                else
                    s = new AForge.Size(View.AllocatedWidth, View.AllocatedHeight);

                _ = sKSlideRenderer?.UpdateViewAsync(
                    image.PyramidalOrigin,
                    image.Resolution,
                    image.Coordinate,
                    s.Width,
                    s.Height
                );
            }
            else
            {
                if (View.AllocatedWidth > 1 && View.AllocatedHeight > 1)
                {
                    _ = slideRenderer?.UpdateViewAsync(
                        image.PyramidalOrigin,
                        View.AllocatedWidth,
                        View.AllocatedHeight,
                        image.Resolution,
                        image.Coordinate
                    );
                }
            }
        }
        bool initrend = false;
        #endregion
        private void DrawOverview(SKCanvas canvas)
        {
            var image = CurrentImage;
            if (image?.isPyramidal != true || !ShowOverview)
                return;

            var preview = GetPyramidPreview();
            using var paint = new SKPaint { Color = SKColors.Gray, IsAntialias = true };
            if (preview != null)
                canvas.DrawImage(preview, SKRect.Create(overview.Width, overview.Height), SKSamplingOptions.Default);
            paint.Style = SKPaintStyle.Stroke;
            canvas.DrawRect(0, 0, overview.Width, overview.Height, paint);
            DrawViewportRectangle(canvas, paint, image);
        }

        private void DrawViewportRectangle(SKCanvas canvas, SKPaint paint, BioImage image)
        {
            try
            {
                TryGetPyramidalViewerBounds(image, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);
                double imageWorldW = imageMaxX - imageMinX;
                double imageWorldH = imageMaxY - imageMinY;

                if (imageWorldW <= 0) imageWorldW = 1;
                if (imageWorldH <= 0) imageWorldH = 1;

                // The overview bitmap is a scaled representation of the full image,
                // so the viewport rectangle must be mapped in the same world-space
                // units that GoToImage and the zoom/pan logic use.
                double visibleLeft = image.PyramidalOrigin.X;
                double visibleTop = image.PyramidalOrigin.Y;
                double visibleRight = visibleLeft + (View.AllocatedWidth * image.Resolution);
                double visibleBottom = visibleTop + (View.AllocatedHeight * image.Resolution);

                paint.Color = SKColors.Yellow;
                if (visibleLeft <= imageMinX &&
                    visibleTop <= imageMinY &&
                    visibleRight >= imageMaxX &&
                    visibleBottom >= imageMaxY)
                {
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = 1f;
                    paint.IsAntialias = true;
                    canvas.DrawRect(0, 0, overview.Width, overview.Height, paint);
                    return;
                }

                float ovScaleX = (float)overview.Width / (float)imageWorldW;
                float ovScaleY = (float)overview.Height / (float)imageWorldH;

                float ovX = (float)((visibleLeft - imageMinX) * ovScaleX);
                float ovY = (float)((visibleTop - imageMinY) * ovScaleY);
                float ovW = (float)((visibleRight - visibleLeft) * ovScaleX);
                float ovH = (float)((visibleBottom - visibleTop) * ovScaleY);

                // 4. Clamp to overview bounds
                float rectLeft = Math.Max(0, ovX);
                float rectTop = Math.Max(0, ovY);
                float rectRight = Math.Min((float)overview.Width, ovX + ovW);
                float rectBottom = Math.Min((float)overview.Height, ovY + ovH);

                // 5. Draw
                if (rectRight > rectLeft && rectBottom > rectTop)
                {
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = 1f;
                    paint.IsAntialias = true;

                    canvas.DrawRect(rectLeft, rectTop, rectRight - rectLeft, rectBottom - rectTop, paint);
                }
            }
            catch (Exception)
            {
            }
        }
        private void SetResolution(double newResolution, PointD mouseScreenPos)
        {
            if (newResolution <= 0 || newResolution == Resolution)
                return;

            double oldResolution = Resolution;

            // 1. World-space point currently under the cursor.
            //    PyramidalOrigin and Resolution are both in world (micron) units.
            double worldX = PyramidalOrigin.X + mouseScreenPos.X * oldResolution;
            double worldY = PyramidalOrigin.Y + mouseScreenPos.Y * oldResolution;

            // 2. Apply the new resolution directly on the image to avoid triggering
            //    UpdateView before the origin is also updated.
            _suppressViewUpdates = true;
            try
            {
                if (SelectedImage.isPyramidal)
                    SelectedImage.Resolution = newResolution;
            }
            finally
            {
                _suppressViewUpdates = false;
            }

            double actualResolution = Resolution;
            if (actualResolution == oldResolution)
                return;

            // 3. Reposition origin so the same world point stays under the cursor.
            double newOriginX = worldX - mouseScreenPos.X * actualResolution;
            double newOriginY = worldY - mouseScreenPos.Y * actualResolution;

            // 4. Clamp to translated pyramid bounds in viewer coordinates.
            TryGetPyramidalViewerBounds(SelectedImage, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);
            double viewWorldW = Math.Max(1, View?.AllocatedWidth ?? 1) * actualResolution;
            double viewWorldH = Math.Max(1, View?.AllocatedHeight ?? 1) * actualResolution;

            PyramidalOrigin = new PointD(
                ClampPyramidalOrigin(newOriginX, imageMinX, imageMaxX, viewWorldW),
                ClampPyramidalOrigin(newOriginY, imageMinY, imageMaxY, viewWorldH)
            );
            // The new origin and resolution are both in place before refreshing the readout.
            UpdateStatus();
        }
        public void SetTitle(string s)
        {
            this.Title = s;
        }
        // In your resize handler
        private void OnViewResized(object sender, EventArgs e)
        {
            if (SelectedImage?.isPyramidal == true)
            {
                UpdateView(true);
                UpdateImages();
            }
        }

        // Add these fields to ImageView class
        // Captured at construction time on the GTK main thread so ExecuteDeferredRender
        // can detect whether it's already on the right thread without GLib internals.
        private readonly Thread _gtkMainThread = Thread.CurrentThread;
        private int _deferredRenderQueued = 0;
        // Set to true while GoToImage is applying a batch of origin/resolution changes
        // so that intermediate setter calls don't each fire a separate UpdateView.
        private bool _suppressViewUpdates = false;
        private bool _isApplyingGoToImage = false;
        private int? _pendingGoToImageIndex = null;
        private bool _updatingGui = false;
        private readonly HashSet<BioImage> _initializedRgbChannelDefaults = new HashSet<BioImage>();
        private CancellationTokenSource _tileFetchCancellation;
        private Dictionary<string, Task<byte[]>> _pendingTileFetches = new Dictionary<string, Task<byte[]>>();
        private List<SKImage> SKImages = new List<SKImage>();
        private List<Bitmap> Bitmaps = new List<Bitmap>();
        /// It updates the images.
        public void UpdateImages(bool force = false)
        {
            App.viewer = this;
            if (selectedIndex < 0 || selectedIndex >= Images.Count)
                return;
            BioImage currentImage = Images[selectedIndex];
            if (currentImage == null)
                return;
            EnsureImageChannels(currentImage);
            if (zBar.Adjustment.Upper != currentImage.SizeZ - 1 ||
                tBar.Adjustment.Upper != currentImage.SizeT - 1)
            {
                UpdateGUI();
            }
            if (!MacOS)
            {
                if (currentImage.isPyramidal && glArea.AllocatedWidth > 1 && glArea.AllocatedHeight > 1)
                {
                    // Use the new renderer - no more ReadPixels!
                    _ = slideRenderer.UpdateViewAsync(
                        currentImage.PyramidalOrigin,
                        glArea.AllocatedWidth,
                        glArea.AllocatedHeight,
                        currentImage.Resolution,
                        currentImage.Coordinate
                    );
                }
                else if (!currentImage.isPyramidal)
                {
                    for (int i = 0; i < SKImages.Count; i++)
                    {
                        SKImages[i].Dispose();
                        Bitmaps[i].Dispose();
                    }
                    SKImages.Clear();
                    Bitmaps.Clear();
                    foreach (BioImage b in Images)
                    {
                        ZCT c = b.Coordinate;
                        AForge.Bitmap bitmap = null;
                        int index = b.GetFrameIndex(c.Z, c.C, c.T);
                        if (Mode == ViewMode.Filtered)
                        {
                            bitmap = b.GetFiltered(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        else if (Mode == ViewMode.RGBImage)
                        {
                            bitmap = b.GetRGBBitmap(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        else if (Mode == ViewMode.Raw)
                        {
                            bitmap = b.Buffers[index];
                        }
                        else
                        {
                            bitmap = b.GetEmission(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        if (bitmap == null)
                            return;
                        var bm = bitmap.GetImageRGBA(bitmap.LittleEndian);
                        SKImage skim = BitmapToSKImage(bm);
                        SKImages.Add(skim);
                        Bitmaps.Add(bm);
                    }
                }
            }
            else
            {
                if (currentImage.isPyramidal && sk.AllocatedWidth > 1 && sk.AllocatedHeight > 1)
                {
                    // Use the new renderer - no more ReadPixels!
                    _ = sKSlideRenderer.UpdateViewAsync(
                        currentImage.PyramidalOrigin,
                        currentImage.Resolution,
                        currentImage.Coordinate,
                        sk.AllocatedWidth,
                        sk.AllocatedHeight
                    );
                }
                else if (!currentImage.isPyramidal)
                {
                    for (int i = 0; i < SKImages.Count; i++)
                    {
                        SKImages[i].Dispose();
                        Bitmaps[i].Dispose();
                    }
                    SKImages.Clear();
                    Bitmaps.Clear();
                    foreach (BioImage b in Images)
                    {
                        ZCT c = b.Coordinate;
                        AForge.Bitmap bitmap = null;
                        int index = b.GetFrameIndex(c.Z, c.C, c.T);
                        if (Mode == ViewMode.Filtered)
                        {
                            bitmap = b.GetFiltered(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        else if (Mode == ViewMode.RGBImage)
                        {
                            bitmap = b.GetRGBBitmap(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        else if (Mode == ViewMode.Raw)
                        {
                            bitmap = b.Buffers[index];
                        }
                        else
                        {
                            bitmap = b.GetEmission(c, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                        }
                        if (bitmap == null)
                            return;
                        var bm = bitmap.GetImageRGBA(bitmap.LittleEndian);
                        SKImage skim = BitmapToSKImage(bm);
                        SKImages.Add(skim);
                        Bitmaps.Add(bm);
                    }
                }
            }
        }/*
        /// <summary>
        /// Asynchronously fetches the active well field at the coarsest pyramid level
        /// and places it in SKImages so RenderSkia can draw it.
        /// </summary>
        private async Task UpdateWellImageAsync()
        {
            try
            {
                var bitmap = await SelectedImage.GetWellFieldBitmap().ConfigureAwait(false);
                if (bitmap == null) return;

                var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
                Gtk.Application.Invoke((s, e) =>
                {
                    try
                    {
                        for (int i = 0; i < SKImages.Count; i++) { SKImages[i].Dispose(); Bitmaps[i].Dispose(); }
                        SKImages.Clear();
                        Bitmaps.Clear();

                        SKImage skim = BitmapToSKImage(bitmap);
                        SKImages.Add(skim);
                        Bitmaps.Add(bitmap);

                        View?.QueueDraw();
                        tcs.SetResult(true);
                    }
                    catch (Exception ex) { tcs.SetException(ex); }
                });
                await tcs.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"UpdateWellImageAsync error: {ex.Message}");
            }
        }
        */
        /// It updates the image.
        public void UpdateImage()
        {
            UpdateImages();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false);
        }
        /// <summary>
        /// Clears cached pyramidal tiles so channel/threshold changes take effect
        /// immediately on the tile renderer.
        /// </summary>
        public void RefreshPyramidalTiles()
        {
            var image = CurrentImage;
            if (image?.isPyramidal != true)
                return;

            // Threshold/channel edits invalidate pixels. Let BioLib reads without
            // transport cancellation drain and discard them by render version.
            slideRenderer?.InvalidateRenderState(cancelActiveFetches: false);
            sKSlideRenderer?.InvalidateRenderState();
            image.InvalidateTileCache();
            slideRenderer?.ClearCache(resetLevel: false, cancelActiveFetches: false);
            sKSlideRenderer?.ClearCache();
            image.ZarrDisplayMax = 0;
            InvalidateOverview();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, image.file);
        }

        public Task<bool> PopulateSelectedZarrStatisticsAsync()
        {
            var image = SelectedImage;
            if (image?.IsZarrSource != true || slideRenderer == null)
                return Task.FromResult(false);

            return slideRenderer.PopulateZarrStatisticsAsync(image, image.Coordinate);
        }
        Rectangle overview;
        SKImage overviewImage;
        private readonly record struct OverviewState(
            BioImage Image, ZCT Coordinate, ushort DisplayMin, int DisplayMax, int WellIndex,
            int Size, (int R, int G, int B)? RgbChannels);
        private OverviewState? _overviewState;
        private CancellationTokenSource _overviewCancellation;

        private OverviewState GetOverviewState(BioImage image)
        {
            (int R, int G, int B)? rgbChannels = null;
            if (Mode == ViewMode.RGBImage && SlideRenderer.CanComposeRgbTile(image))
            {
                bool planarRgb = PackedZarrRgb.IsPacked(image) ||
                    (image.IsZarrSource && image.Resolutions[0].PixelFormat == AForge.PixelFormat.Format48bppRgb);
                int lastChannel = planarRgb ? PackedZarrRgb.SamplesPerChannel - 1 : image.Channels.Count - 1;
                rgbChannels = (Math.Clamp(image.rgbChannels[0], 0, lastChannel),
                    Math.Clamp(image.rgbChannels[1], 0, lastChannel),
                    Math.Clamp(image.rgbChannels[2], 0, lastChannel));
            }
            return new OverviewState(image, image.Coordinate, image.ZarrDisplayMin, image.ZarrDisplayMax,
                image.WellIndex, 160, rgbChannels);
        }

        private void InvalidateOverview()
        {
            _overviewCancellation?.Cancel();
            _overviewCancellation?.Dispose();
            _overviewCancellation = null;
            _overviewState = null;
            overview = default;
            (View as SlideGLArea)?.DiscardPyramidPreview();
            overviewImage?.Dispose();
            overviewImage = null;
        }

        private void EnsureOverviewCurrent(BioImage image)
        {
            if (_viewerCleanupDone || image?.isPyramidal != true)
                return;

            var state = GetOverviewState(image);
            if (_overviewState != state)
                LoadOverview(state);
        }

        private SKImage GetPyramidPreview()
        {
            var image = CurrentImage;
            if (_viewerCleanupDone || image?.isPyramidal != true)
                return null;

            EnsureOverviewCurrent(image);
            return overviewImage;
        }
        public int? MacroResolution => CurrentImage?.MacroResolution;
        public int? LabelResolution => CurrentImage?.LabelResolution;

        /// <summary>
        /// Loads a low-resolution image for both the viewport and the overview.
        /// </summary>
        private async void LoadOverview(OverviewState state)
        {
            InvalidateOverview();
            _overviewState = state;
            _overviewCancellation = new CancellationTokenSource();
            var ct = _overviewCancellation.Token;
            var (placeholderWidth, placeholderHeight) = CalcOverviewSize(state.Image.SizeX, state.Image.SizeY, state.Size);
            overview = new Rectangle(0, 0, placeholderWidth, placeholderHeight);
            try
            {
                refresh = false;
                var (sourceBitmap, srcW, srcH) = await Task.Run(() => FetchPreviewBitmap(state, ct), ct)
                    .ConfigureAwait(false);
                Gtk.Application.Invoke((s, e) =>
                {
                    using (sourceBitmap)
                    {
                        if (ct.IsCancellationRequested || _viewerCleanupDone ||
                            !ReferenceEquals(state.Image, CurrentImage))
                            return;
                        if (GetOverviewState(state.Image) != state)
                        {
                            EnsureOverviewCurrent(state.Image);
                            return;
                        }
                        if (sourceBitmap == null)
                            return;
                        try
                        {
                            var (ow, oh) = CalcOverviewSize(srcW, srcH, state.Size);
                            int previewSize = Math.Max(512, state.Size * 2);
                            var preview = CreatePyramidPreview(sourceBitmap, state.DisplayMin, state.DisplayMax, previewSize);
                            overview = new Rectangle(0, 0, ow, oh);
                            overviewImage = preview;
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Overview rendering failed: {ex.Message}");
                        }
                        RequestViewportRefresh(scheduleIdleRetry: false);
                    }
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Console.WriteLine($"Overview loading failed: {ex.Message}");
            }
        }

        // Returns (bitmap, srcW, srcH), or (null, 0, 0) on failure.
        private static async Task<(Bitmap bitmap, int w, int h)> FetchPreviewBitmap(OverviewState state, CancellationToken ct)
        {
            BioImage image = state.Image;
            ZCT coordinate = state.Coordinate;
            if (image.Type == BioImage.ImageType.well)
            {
                var bmp = await image.GetWellFieldBitmap(state.WellIndex, coordinate.Z, coordinate.C, coordinate.T)
                    .ConfigureAwait(false);
                if (bmp == null)
                {
                    return (null, 0, 0);
                }
                return (bmp, bmp.Width, bmp.Height);
            }

            if (image.OpenSlideBase?.SlideImage != null)
                return FetchOpenSlidePreview(image, state.Size, ct);

            int level = FindOverviewLevel(image, state.Size);
            if (level < 0)
                return (null, 0, 0);

            for (int lev = level; lev >= 0; lev--)
            {
                ct.ThrowIfCancellationRequested();
                var res = image.Resolutions[lev];
                int srcW = res.SizeX, srcH = res.SizeY;

                try
                {
                    if (PackedZarrRgb.IsPacked(image))
                    {
                        byte[] pixels = await PackedZarrRgb.ReadRegionAsync(image, lev, coordinate, state.RgbChannels,
                            0, 0, srcW, srcH, srcW, srcH, ct).ConfigureAwait(false);
                        if (pixels != null)
                            return (CreatePreviewBitmap(srcW, srcH, pixels), srcW, srcH);
                        ct.ThrowIfCancellationRequested();
                    }
                    else if (image.IsZarrSource && image.levels?.Count > lev &&
                        res.PixelFormat is AForge.PixelFormat.Format16bppGrayScale or AForge.PixelFormat.Format48bppRgb)
                    {
                        var preview = await FetchZarrOverviewAsync(state, image.levels[lev], srcW, srcH, ct)
                            .ConfigureAwait(false);
                        if (preview != null)
                            return (preview, srcW, srcH);
                        ct.ThrowIfCancellationRequested();
                    }

                    var tileBitmap = await image.GetTile(
                        image.GetFrameIndex(coordinate.Z, coordinate.C, coordinate.T),
                        lev,
                        0, 0,
                        srcW, srcH, coordinate).ConfigureAwait(false);
                    if (tileBitmap != null && (image.IsZarrSource || !LooksBlank(tileBitmap)))
                        return (tileBitmap, srcW, srcH);
                    tileBitmap?.Dispose();
                }
                catch (Exception)
                {
                }

                ct.ThrowIfCancellationRequested();
                if (image.SlideBase == null)
                    return (null, 0, 0);

                try
                {
                    var sliceInfo = new BioLib.SliceInfo(
                        0, 0,
                        srcW, srcH,
                        image.GetUnitPerPixel(lev),
                        coordinate);

                    byte[] bt = await image.SlideBase.GetSlice(
                        sliceInfo,
                        new PointD(0, 0),
                        new AForge.Size(srcW, srcH)).ConfigureAwait(false);

                    var bmp = CreatePreviewBitmap(srcW, srcH, bt);
                    if (!LooksBlank(bmp))
                        return (bmp, srcW, srcH);
                    bmp?.Dispose();
                }
                catch (Exception)
                {
                }
            }

            return (null, 0, 0);
        }

        private static async Task<Bitmap> FetchZarrOverviewAsync(
            OverviewState state, ResolutionLevelNode level, int width, int height, CancellationToken ct)
        {
            int min = state.DisplayMin;
            int max = state.DisplayMax;
            if (max <= min)
            {
                min = 0;
                max = ushort.MaxValue;
            }

            async Task<byte[]> ReadChannelAsync(int channel)
            {
                var tile = await level.ReadTileAsync(0, 0, width, height,
                    z: state.Coordinate.Z, c: channel, t: state.Coordinate.T, ct: ct).ConfigureAwait(false);
                byte[] raw = tile?.Data;
                return raw?.Length == (long)width * height * 2
                    ? Gray16TileConverter.ToBgra(raw, width, height, width, height, min, max)
                    : null;
            }

            byte[] pixels;
            if (state.RgbChannels is { } rgb)
            {
                var channels = await Task.WhenAll(ReadChannelAsync(rgb.R), ReadChannelAsync(rgb.G), ReadChannelAsync(rgb.B))
                    .ConfigureAwait(false);
                pixels = SlideRenderer.ComposeBgraTiles(channels[0], channels[1], channels[2]);
            }
            else
            {
                pixels = await ReadChannelAsync(state.Coordinate.C).ConfigureAwait(false);
            }

            return CreatePreviewBitmap(width, height, pixels);
        }

        private static (Bitmap bitmap, int w, int h) FetchOpenSlidePreview(BioImage image, int overviewSize, CancellationToken ct)
        {
            var slide = image?.OpenSlideBase?.SlideImage;
            if (slide == null || slide.LevelCount <= 0)
                return (null, 0, 0);

            int targetSize = Math.Max(overviewSize * 2, 512);
            var levels = Enumerable.Range(0, slide.LevelCount)
                .Select(level =>
                {
                    var dimensions = slide.GetLevelDimension(level);
                    int width = (int)Math.Min(int.MaxValue, dimensions.Width);
                    int height = (int)Math.Min(int.MaxValue, dimensions.Height);
                    long score = Math.Abs((long)Math.Max(width, height) - targetSize);
                    return (Level: level, Width: width, Height: height, Score: score);
                })
                .Where(item => item.Width > 0 && item.Height > 0)
                .OrderBy(item => item.Score);

            foreach (var item in levels)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    byte[] bytes = slide.ReadRegion(item.Level, 0, 0, item.Width, item.Height);
                    Bitmap bitmap = CreatePreviewBitmap(item.Width, item.Height, bytes);
                    if (!LooksBlank(bitmap, rejectBlack: true))
                        return (bitmap, item.Width, item.Height);
                    bitmap?.Dispose();
                }
                catch (Exception)
                {
                }
            }

            return (null, 0, 0);
        }

        private static Bitmap CreatePreviewBitmap(int width, int height, byte[] bytes)
        {
            if (bytes == null)
                return null;

            // OpenSlide/Vips preview slices can arrive as packed RGB24. Convert that
            // layout into the BGRA-style buffer expected by the AForge bitmap path.
            if (bytes.Length == width * height * 3)
            {
                byte[] bgra = new byte[width * height * 4];
                for (int i = 0, j = 0; i < bytes.Length; i += 3, j += 4)
                {
                    bgra[j + 0] = bytes[i + 2];
                    bgra[j + 1] = bytes[i + 1];
                    bgra[j + 2] = bytes[i + 0];
                    bgra[j + 3] = 255;
                }
                return new Bitmap(width, height, AForge.PixelFormat.Format32bppArgb, bgra, new ZCT(), "");
            }

            return new Bitmap(width, height, AForge.PixelFormat.Format32bppArgb, bytes, new ZCT(), "");
        }

        private static int FindOverviewLevel(BioImage image, int overviewSize)
        {
            // Exclude macro/label thumbnail levels so the overview shows tissue, not a slide label.
            int maxLevel = image.MacroResolution.HasValue
                ? image.MacroResolution.Value - 1
                : image.Resolutions.Count - 1;
            maxLevel = Math.Clamp(maxLevel, 0, image.Resolutions.Count - 1);

            // A small amount of oversampling is sufficient for a 160-pixel minimap.
            // Reading a ~4096-pixel level here duplicated most of the initial viewport
            // work and could transfer tens of megabytes for a tiny preview.
            int targetSize = Math.Max(overviewSize * 2, 512);

            int bestLevel = -1;
            int bestScore = int.MaxValue;

            for (int lev = maxLevel; lev >= 0; lev--)
            {
                var res = image.Resolutions[lev];
                int maxDim = Math.Max(res.SizeX, res.SizeY);
                if (maxDim < 16)
                    continue;

                int score = Math.Abs(maxDim - targetSize);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestLevel = lev;
                }
            }

            return bestLevel;
        }

        private static (int w, int h) CalcOverviewSize(int srcW, int srcH, int maxSize)
        {
            double ar = (double)srcW / Math.Max(1, srcH);
            int w = ar >= 1.0 ? maxSize : (int)(maxSize * ar);
            int h = ar >= 1.0 ? (int)(maxSize / ar) : maxSize;
            return (Math.Max(w, 20), Math.Max(h, 20));
        }

        private static bool LooksBlank(Bitmap bmp, bool rejectBlack = false)
        {
            if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
                return true;

            int stepX = Math.Max(1, bmp.Width / 16);
            int stepY = Math.Max(1, bmp.Height / 16);
            int samples = 0;
            int bright = 0;
            int dark = 0;

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    var p = bmp.GetPixel(x, y);
                    int lum = (p.R + p.G + p.B) / 3;
                    if (lum >= 245)
                        bright++;
                    if (rejectBlack && lum <= 5)
                        dark++;
                    samples++;
                }
            }

            return samples > 0 &&
                (bright * 100 / samples > 95 ||
                 rejectBlack && dark * 100 / samples > 98);
        }

        private static SKImage CreatePyramidPreview(Bitmap src, ushort displayMin, int displayMax, int maxSize)
        {
            if (src == null)
                return null;

            Bitmap previewBitmap = NormalizeOverviewBitmap(src, displayMin, displayMax);

            try
            {
                // Match the main render path: normalize to RGBA first, then
                // hand Skia a 32-bit BGRA bitmap.
                using var rgbaBitmap = previewBitmap.GetImageRGBA(previewBitmap.LittleEndian);
                using (var fullSK = BioImage.BitmapToSKImage(rgbaBitmap))
                {
                    double scale = Math.Min(1.0, (double)maxSize / Math.Max(fullSK.Width, fullSK.Height));
                    int width = Math.Max(1, (int)Math.Round(fullSK.Width * scale));
                    int height = Math.Max(1, (int)Math.Round(fullSK.Height * scale));
                    using var scaled = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    fullSK.ScalePixels(scaled.PeekPixels(), SKSamplingOptions.Default);
                    return SKImage.FromBitmap(scaled);
                }
            }
            finally
            {
                if (!ReferenceEquals(previewBitmap, src))
                    previewBitmap?.Dispose();
            }
        }

        private static Bitmap NormalizeOverviewBitmap(Bitmap src, ushort displayMin, int displayMax)
        {
            if (src == null)
                return null;

            // GetTile and the slice readers already return display-mapped RGB(A).
            // Applying a 16-bit display maximum again makes an 8-bit preview black.
            // Only raw high-bit-depth bitmaps (e.g. well fields) need conversion.
            if (src.PixelFormat != AForge.PixelFormat.Format16bppGrayScale &&
                src.PixelFormat != AForge.PixelFormat.Format48bppRgb)
                return src;

            if (displayMax <= displayMin || displayMax > ushort.MaxValue)
            {
                displayMin = 0;
                displayMax = ComputeOverviewDisplayMax(src);
            }

            if (displayMax == 0)
                displayMax = 1;

            if (src.PixelFormat == AForge.PixelFormat.Format16bppGrayScale)
                return NormalizeGray16ToArgb(src, displayMin, (ushort)displayMax);

            return NormalizeRgb48ToArgb(src, displayMin, (ushort)displayMax);
        }

        private static Bitmap NormalizeGray16ToArgb(Bitmap src, ushort displayMin, ushort displayMax)
        {
            byte[] bytes = src.Bytes;
            if (bytes == null || bytes.Length == 0)
                return src;

            int pixelCount = src.Width * src.Height;
            if (pixelCount <= 0)
                return src;

            byte[] bgra = new byte[pixelCount * 4];
            bool littleEndian = src.LittleEndian;
            float scale = 255f / Math.Max(1, displayMax - displayMin);

            for (int srcIndex = 0, dstIndex = 0; srcIndex + 1 < bytes.Length && dstIndex + 3 < bgra.Length; srcIndex += 2, dstIndex += 4)
            {
                ushort value = littleEndian
                    ? (ushort)(bytes[srcIndex] | (bytes[srcIndex + 1] << 8))
                    : (ushort)((bytes[srcIndex] << 8) | bytes[srcIndex + 1]);
                byte gray = (byte)Math.Clamp((value - displayMin) * scale, 0f, 255f);
                bgra[dstIndex + 0] = gray;
                bgra[dstIndex + 1] = gray;
                bgra[dstIndex + 2] = gray;
                bgra[dstIndex + 3] = 255;
            }

            return new Bitmap(src.Width, src.Height, AForge.PixelFormat.Format32bppArgb, bgra, new ZCT(), "");
        }

        private static Bitmap NormalizeRgb48ToArgb(Bitmap src, ushort displayMin, ushort displayMax)
        {
            byte[] bytes = src.Bytes;
            if (bytes == null || bytes.Length == 0)
                return src;

            int pixelCount = src.Width * src.Height;
            if (pixelCount <= 0)
                return src;

            byte[] bgra = new byte[pixelCount * 4];
            bool littleEndian = src.LittleEndian;
            float scale = 255f / Math.Max(1, displayMax - displayMin);

            for (int srcIndex = 0, dstIndex = 0; srcIndex + 5 < bytes.Length && dstIndex + 3 < bgra.Length; srcIndex += 6, dstIndex += 4)
            {
                ushort r = littleEndian
                    ? (ushort)(bytes[srcIndex + 0] | (bytes[srcIndex + 1] << 8))
                    : (ushort)((bytes[srcIndex + 0] << 8) | bytes[srcIndex + 1]);
                ushort g = littleEndian
                    ? (ushort)(bytes[srcIndex + 2] | (bytes[srcIndex + 3] << 8))
                    : (ushort)((bytes[srcIndex + 2] << 8) | bytes[srcIndex + 3]);
                ushort b = littleEndian
                    ? (ushort)(bytes[srcIndex + 4] | (bytes[srcIndex + 5] << 8))
                    : (ushort)((bytes[srcIndex + 4] << 8) | bytes[srcIndex + 5]);

                bgra[dstIndex + 0] = (byte)Math.Clamp((b - displayMin) * scale, 0f, 255f);
                bgra[dstIndex + 1] = (byte)Math.Clamp((g - displayMin) * scale, 0f, 255f);
                bgra[dstIndex + 2] = (byte)Math.Clamp((r - displayMin) * scale, 0f, 255f);
                bgra[dstIndex + 3] = 255;
            }

            return new Bitmap(src.Width, src.Height, AForge.PixelFormat.Format32bppArgb, bgra, new ZCT(), "");
        }

        private static ushort ComputeOverviewDisplayMax(Bitmap src)
        {
            if (src == null || src.Bytes == null || src.Bytes.Length == 0)
                return 1;

            byte[] bytes = src.Bytes;
            bool littleEndian = src.LittleEndian;

            if (src.PixelFormat == AForge.PixelFormat.Format16bppGrayScale ||
                src.PixelFormat == AForge.PixelFormat.Format48bppRgb)
            {
                ushort max = 0;
                for (int i = 0; i + 1 < bytes.Length; i += 2)
                {
                    ushort value = littleEndian
                        ? (ushort)(bytes[i] | (bytes[i + 1] << 8))
                        : (ushort)((bytes[i] << 8) | bytes[i + 1]);
                    if (value > max)
                        max = value;
                }
                return max == 0 ? (ushort)1 : max;
            }

            int stride = bytes.Length >= src.Width * src.Height * 4 ? 4 : 3;
            byte maxByte = 0;
            for (int i = 0; i + stride - 1 < bytes.Length; i += stride)
            {
                if (bytes[i + 0] > maxByte) maxByte = bytes[i + 0];
                if (bytes[i + 1] > maxByte) maxByte = bytes[i + 1];
                if (bytes[i + 2] > maxByte) maxByte = bytes[i + 2];
            }

            return maxByte == 0 ? (ushort)1 : maxByte;
        }
        #region Handlers

        /// <summary> Sets up the handlers. </summary>
        protected void SetupHandlers()
        {
            View.Realized += View_Realized;
            this.Shown += ImageView_Shown;
            zBar.ValueChanged += ValueChangedZ;
            cBar.ValueChanged += ValueChangedC;
            tBar.ValueChanged += ValueChangedT;
            zBar.ScrollEvent += ZBar_ScrollEvent;
            cBar.ScrollEvent += CBar_ScrollEvent;
            tBar.ScrollEvent += TBar_ScrollEvent;
            zBar.AddEvents((int)EventMask.ScrollMask);
            cBar.AddEvents((int)EventMask.ScrollMask);
            tBar.AddEvents((int)EventMask.ScrollMask);
            this.ScrollEvent += ImageView_WindowScrollEvent;
            this.AddEvents((int)EventMask.ScrollMask);
            View.AddEvents((int)EventMask.LeaveNotifyMask);
            View.LeaveNotifyEvent += (_, _) =>
            {
                cursorScreenPosition = null;
                UpdateStatus();
            };
            if (MacOS)
            {
                View.MotionNotifyEvent += ImageView_MotionNotifyEvent;
                View.ButtonPressEvent += ImageView_ButtonPressEvent;
                View.ButtonReleaseEvent += ImageView_ButtonReleaseEvent;
                View.ScrollEvent += ImageView_ScrollEvent;
                // OnMouseWheel is intentionally NOT registered here: ImageView_ScrollEvent already
                // handles zoom-to-cursor via SetResolution. Registering both causes double-zoom jumps.
                ((SKDrawingArea)View).PaintSurface += Sk_PaintSurface;
                View.SizeAllocated += PictureBox_SizeAllocated;
                View.AddEvents((int)(EventMask.ButtonPressMask
                | EventMask.ButtonReleaseMask
                | EventMask.KeyPressMask
                | EventMask.KeyReleaseMask
                | EventMask.PointerMotionMask
                | EventMask.ScrollMask));
            }
            else
            {
                View.MotionNotifyEvent += ImageView_MotionNotifyEvent;
                View.ButtonPressEvent += ImageView_ButtonPressEvent;
                View.ButtonReleaseEvent += ImageView_ButtonReleaseEvent;
                View.ScrollEvent += ImageView_ScrollEvent;
                // OnMouseWheel removed: ImageView_ScrollEvent handles zoom-to-cursor via SetResolution.
                if (glArea != null)
                    glArea.Render += GlArea_Render;
                View.SizeAllocated += PictureBox_SizeAllocated;
                View.AddEvents((int)(EventMask.ButtonPressMask
                | EventMask.ButtonReleaseMask
                | EventMask.KeyPressMask
                | EventMask.KeyReleaseMask
                | EventMask.PointerMotionMask
                | EventMask.ScrollMask));
            }
            vScroll.ValueChanged += VScroll_ValueChanged;
            hScroll.ValueChanged += HScroll_ValueChanged;
            View.CanFocus = true;
            this.KeyPressEvent += ImageView_KeyPressEvent;
            AnnotationHistoryUi.AddItems(contextMenu);
            this.KeyReleaseEvent += ImageView_KeyUpEvent;
            this.Destroyed += ImageView_Destroyed;
            this.DeleteEvent += ImageView_DeleteEvent;
            this.FocusInEvent += ImageView_FocusInEvent;
            rBox.Changed += RBox_Changed;
            gBox.Changed += GBox_Changed;
            bBox.Changed += BBox_Changed;
            //Context Menu
            goToImageMenu.ButtonPressEvent += GoToImageMenu_ButtonPressEvent;
            goToOriginMenu.ButtonPressEvent += GoToOriginMenu_ButtonPressEvent;
            overView.ButtonPressEvent += OverView_ButtonPressEvent;

            roiShow.ButtonPressEvent += RoiShow_ButtonPressEvent;
            roiHide.ButtonPressEvent += RoiHide_ButtonPressEvent;
            roiDelete.ButtonPressEvent += RoiDelete_ButtonPressEvent;
            roiID.ButtonPressEvent += RoiID_ButtonPressEvent;
            copy.ButtonPressEvent += Copy_ButtonPressEvent;
            paste.ButtonPressEvent += Paste_ButtonPressEvent;
            draw.ButtonPressEvent += Draw_ButtonPressEvent;
            fill.ButtonPressEvent += Fill_ButtonPressEvent;
            retryZarrLabels = new MenuItem("Retry Zarr Labels") { NoShowAll = true };
            retryZarrLabels.Activated += (_, _) =>
            {
                if (SelectedImage is { } image && zarrLabelLoads.GetFailure(image) is { } failure)
                {
                    _ = QueueZarrLabelOverlays(image, failure.Source, refresh: true);
                    UpdateZarrLabelStatus(image);
                }
            };
            contextMenu.Append(retryZarrLabels);

            play.Activated += Play_Activated;
            stop.Activated += Stop_Activated;
            playSpeed.ButtonPressEvent += PlaySpeed_ButtonPressEvent;
            setValueRange.ButtonPressEvent += SetValueRange_ButtonPressEvent;
            loop.Activated += Loop_Activated;
            useRecordedTiming = new CheckMenuItem("Use recorded timing") { Active = true, NoShowAll = true };
            useRecordedTiming.Toggled += (_, _) =>
            {
                if (timePlaybackImage == null)
                    return;
                StopTimePlayback();
                StartTimePlayback();
            };
            barMenu.Insert(useRecordedTiming, 2);

            zBar.ButtonPressEvent += ZBar_ButtonPressEvent;
            tBar.ButtonPressEvent += TBar_ButtonPressEvent;
            cBar.ButtonPressEvent += CBar_ButtonPressEvent;

        }

        private bool _initialPyramidalRenderQueued = false;

        private void EnsureInitialPyramidalRender()
        {
            if (_initialPyramidalRenderQueued || CurrentImage?.isPyramidal != true)
                return;

            _initialPyramidalRenderQueued = true;
            int attempts = 0;
            GLib.Timeout.Add(75, () =>
            {
                if (_viewerCleanupDone || CurrentImage?.isPyramidal != true)
                    return false;

                bool hasRenderedImage = MacOS
                    ? (sKSlideRenderer?.HasValidImage ?? false)
                    : ((slideRenderer?.CachedTextureCount ?? 0) > 0);
                if (hasRenderedImage)
                    return false;

                if (View == null || !View.IsRealized || View.AllocatedWidth <= 1 || View.AllocatedHeight <= 1)
                    return true;

                App.viewer = this;
                GoToImage(SelectedIndex);
                RequestDeferredRender();
                if (!MacOS)
                    glArea?.RequestRedraw();
                else
                    View.QueueDraw();

                attempts++;
                return attempts < 20;
            });
        }

        private void View_Realized(object sender, EventArgs e)
        {
            EnsureInitialPyramidalRender();
        }

        private void ImageView_Shown(object sender, EventArgs e)
        {
            EnsureInitialPyramidalRender();
            View?.GrabFocus();
        }

        private void OverView_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if(ShowOverview)
            {
                ShowOverview = false;
                overView.Label = "Show Overview";
            }
            else
            {
                ShowOverview = true;
                overView.Label = "Hide Overview";
            }
            UpdateView();
            RequestViewportRefresh(scheduleIdleRetry: false);
        }

        private void RoiShow_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ShowROIs = true;
            UpdateRoiMenuState();
            UpdateView();
            UpdateStatus();
        }

        private void RoiHide_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ShowROIs = false;
            UpdateRoiMenuState();
            UpdateView();
            UpdateStatus();
        }

        private void HScroll_ValueChanged(object sender, EventArgs e)
        {
            if (_updatingScrollBars) return;
            if (MacOS) return;  // scrollbars hidden on macOS; ignore stale callbacks
            PyramidalOrigin = new PointD(hScroll.Value, PyramidalOrigin.Y);
        }

        private void VScroll_ValueChanged(object sender, EventArgs e)
        {
            if (_updatingScrollBars) return;
            if (MacOS) return;  // scrollbars hidden on macOS; ignore stale callbacks
            PyramidalOrigin = new PointD(PyramidalOrigin.X, vScroll.Value);
        }

        private void Sk_PaintSurface(object sender, SkiaSharp.Views.Desktop.SKPaintSurfaceEventArgs e)
        {
            if (MacOS)
            {
                var canvas = e.Surface.Canvas;
                var width = e.Info.Width;
                var height = e.Info.Height;
                var image = CurrentImage;
                if (image?.isPyramidal == true && sKSlideRenderer != null)
                {
                    canvas.Clear(SKColors.Black);
                    var preview = GetPyramidPreview();
                    if (preview != null)
                    {
                        TryGetPyramidalViewerBounds(image, out double minX, out double minY, out double maxX, out double maxY);
                        double scaleX = width / (Math.Max(1, View.AllocatedWidth) * image.Resolution);
                        double scaleY = height / (Math.Max(1, View.AllocatedHeight) * image.Resolution);
                        PointD origin = image.PyramidalOrigin;
                        var bounds = new SKRect(
                            (float)((minX - origin.X) * scaleX), (float)((minY - origin.Y) * scaleY),
                            (float)((maxX - origin.X) * scaleX), (float)((maxY - origin.Y) * scaleY));
                        canvas.DrawImage(preview, bounds, new SKSamplingOptions(SKFilterMode.Linear));
                    }
                    if (preview == null || sKSlideRenderer.HasCurrentViewport)
                        sKSlideRenderer.DrawToCanvas(canvas, width, height);
                    RenderSkiaAnnotations(canvas, width, height, image);
                    DrawOverview(canvas);
                }
                else
                {
                    canvas.Clear(SKColors.Black);
                    // Render non-pyramidal images and annotations
                    RenderSkia(canvas, width, height);
                }
            }
        }

        private void GlArea_Render(object o, RenderArgs args)
        {
            // The GL area redraws itself from tiles already uploaded to the GPU.
            // Tile fetching and uploading is handled by UpdateViewAsync via RequestDeferredRender.
        }

        private void ImageView_FocusInEvent(object o, FocusInEventArgs args)
        {
            if (Images.Count == 0)
                return;
            if (!ReferenceEquals(App.viewer, this))
            {
                App.tools?.ResetAnnotationGesture();
                App.viewer?.StopTimePlayback();
            }
            App.viewer = this;
            if (OwnerTabs != null)
                App.tabsView = OwnerTabs;
            UpdateStatus();
        }

        private void ImageView_Destroyed(object o, EventArgs args)
        {
            _destroyRequested = true;
            zarrLabelLoads.Close();
            StopTimePlayback();
            lock (openViewers)
                openViewers.Remove(this);

            // Guard: DeleteEvent already performed full cleanup. Only run if
            // this viewer is still registered (e.g. programmatic Destroy()
            // without going through the close button).
            var tabs = OwnerTabs;
            if (tabs == null)
            {
                if (ReferenceEquals(App.viewer, this))
                    App.viewer = null;
                return;
            }

            tabs.RemoveViewer(this);
            CleanupViewerResources();
            foreach (var item in this.Images.ToArray())
            {
                AnnotationHistory.For(item).Clear();
                BioLib.Images.images.Remove(item);
                tabs.RemoveTab(item.Filename);
                item.Dispose();
            }
            this.Images.Clear();
        }

        int bar = 0;
        System.Threading.Thread threadZ = null;
        System.Threading.Thread threadC = null;
        private uint timePlaybackTimer;
        private BioImage? timePlaybackImage;
        private BioImage? cachedTimingImage;
        private Task<ImagePlaybackTiming?>? cachedTimingTask;
        private ImagePlaybackTiming? timePlaybackTiming;
        private CheckMenuItem useRecordedTiming;
        private int timePlaybackRequest;
        private bool advancingTimePlayback;
        private readonly System.Diagnostics.Stopwatch timePlaybackClock = new();
        private double timePlaybackDeadline;
        static bool playZ = false;
        static bool playC = false;
        static bool loopZ = true;
        static bool loopC = true;
        static bool loopT = true;
        public static int waitz = 1000;
        public static int waitc = 1000;
        public static int waitt = 1000;
        public static int startz = 0;
        public static int startc = 0;
        public static int startt = 0;
        public static int endz = 0;
        public static int endc = 0;
        public static int endt = 0;
        /// It plays the Z-stack of the image in the viewer.
        /// 
        /// @return The method is returning a ZCT object.
        private static void PlayZ()
        {
            do
            {
                ZCT coord = App.viewer.GetCoordinate();
                //Update view on main UI thread
                Application.Invoke(delegate
                {
                    App.viewer.SetCoordinateInternal(coord.Z + 1, coord.C, coord.T);
                });
                if (coord.Z == endz)
                {
                    if (loopZ)
                    {
                        //Update view on main UI thread
                        Application.Invoke(delegate
                        {
                            App.viewer.SetCoordinateInternal(startz, coord.C, coord.T);
                        });
                    }
                    else
                        return;
                }
                System.Threading.Thread.Sleep(waitz);
            } while (playZ);
        }
        /// It increments the C coordinate of the image by 1, waits for a specified amount of time, and
        /// then repeats until the user stops it.
        /// 
        /// @return The method is returning a string.
        private static void PlayC()
        {
            do
            {
                ZCT coord = App.viewer.GetCoordinate();
                Application.Invoke(delegate
                {
                    App.viewer.SetCoordinateInternal(coord.Z, coord.C + 1, coord.T);
                });
                if (coord.C == endc)
                {
                    if (loopC)
                    {
                        //Update view on main UI thread
                        Application.Invoke(delegate
                        {
                            App.viewer.SetCoordinateInternal(coord.Z, startc, coord.T);
                        });
                    }
                    else
                        return;
                }
                System.Threading.Thread.Sleep(waitc);
            } while (playC);
        }
        internal static int GetTimePlaybackEnd(BioImage image)
        {
            int last = Math.Max(0, image.SizeT - 1);
            return endt > 0 ? Math.Min(endt, last) : last;
        }

        private async void StartTimePlayback()
        {
            if (_destroyRequested || timePlaybackImage != null || !ReferenceEquals(App.viewer, this) ||
                SelectedImage is not { SizeT: > 1 } image)
                return;

            int last = GetTimePlaybackEnd(image);
            int first = Math.Clamp(startt, 0, last);
            if (first >= last)
                return;

            ZCT coordinate = image.Coordinate;
            if (coordinate.T < first || coordinate.T > last || (coordinate.T == last && !loopT))
                SetCoordinateInternal(coordinate.Z, coordinate.C, first);

            timePlaybackImage = image;
            int request = ++timePlaybackRequest;
            if (useRecordedTiming.Active)
            {
                var timing = await GetImageTimingAsync(image).ConfigureAwait(false);
                if (Thread.CurrentThread != _gtkMainThread)
                {
                    Application.Invoke((_, _) => CompleteTimePlaybackStart(image, request, timing));
                    return;
                }

                CompleteTimePlaybackStart(image, request, timing);
            }
            else
                CompleteTimePlaybackStart(image, request, null);
        }

        private Task<ImagePlaybackTiming?> GetImageTimingAsync(BioImage image)
        {
            if (!ReferenceEquals(cachedTimingImage, image) || cachedTimingTask == null)
            {
                cachedTimingImage = image;
                cachedTimingTask = ImagePlaybackTiming.ReadAsync(image);
                if (!cachedTimingTask.IsCompleted)
                    _ = RefreshPlaneStatusAsync(image, cachedTimingTask);
            }

            return cachedTimingTask;
        }

        private async Task RefreshPlaneStatusAsync(BioImage image, Task<ImagePlaybackTiming?> pending)
        {
            if (await pending.ConfigureAwait(false) == null)
                return;

            Application.Invoke((_, _) =>
            {
                if (!_destroyRequested && !_viewerCleanupDone && ReferenceEquals(cachedTimingTask, pending) &&
                    ReferenceEquals(App.viewer, this) && ReferenceEquals(SelectedImage, image))
                    UpdateStatus();
            });
        }

        private void CompleteTimePlaybackStart(BioImage image, int request, ImagePlaybackTiming? timing)
        {
            if (request != timePlaybackRequest)
                return;
            if (_destroyRequested || !ReferenceEquals(App.viewer, this) || !ReferenceEquals(SelectedImage, image))
            {
                StopTimePlayback();
                return;
            }

            timePlaybackTiming = timing;
            RestartTimePlaybackTimer();
        }

        internal void UseFixedTimePlayback()
        {
            if (useRecordedTiming.Active)
                useRecordedTiming.Active = false;
            else if (timePlaybackImage != null)
                RestartTimePlaybackTimer();
        }

        private void RestartTimePlaybackTimer()
        {
            RemoveTimePlaybackTimer();
            timePlaybackClock.Restart();
            timePlaybackDeadline = 0;
            QueueTimePlayback();
        }

        internal static double GetTimePlaybackIntervalSeconds(ImagePlaybackTiming? timing, ZCT coordinate, int playbackEnd,
            int fixedMilliseconds)
        {
            // The final frame of a loop uses the last interval inside the selected range.
            var intervalFrom = new ZCT(coordinate.Z, coordinate.C, Math.Min(coordinate.T, playbackEnd - 1));
            return timing?.GetIntervalSeconds(intervalFrom) ?? Math.Max(1, fixedMilliseconds) / 1000.0;
        }

        private void QueueTimePlayback()
        {
            var image = timePlaybackImage!;
            timePlaybackDeadline += GetTimePlaybackIntervalSeconds(timePlaybackTiming, image.Coordinate,
                GetTimePlaybackEnd(image), waitt);
            ScheduleTimePlayback();
        }

        private void ScheduleTimePlayback()
        {
            var remaining = (timePlaybackDeadline - timePlaybackClock.Elapsed.TotalSeconds) * 1000;
            // Recheck the active viewer during long waits so playback stops promptly when selection changes.
            var milliseconds = (uint)Math.Clamp(Math.Ceiling(remaining), 1, 1000);
            timePlaybackTimer = GLib.Timeout.Add(milliseconds, AdvanceTimePlayback);
        }

        private bool AdvanceTimePlayback()
        {
            timePlaybackTimer = 0;
            BioImage? image = timePlaybackImage;
            if (image == null || _destroyRequested || !ReferenceEquals(App.viewer, this) ||
                !ReferenceEquals(image, SelectedImage))
            {
                StopTimePlayback();
                return false;
            }

            if (timePlaybackClock.Elapsed.TotalSeconds < timePlaybackDeadline)
            {
                ScheduleTimePlayback();
                return false;
            }

            int last = GetTimePlaybackEnd(image);
            int first = Math.Clamp(startt, 0, last);
            ZCT coordinate = image.Coordinate;
            if (first < last && (coordinate.T < last || loopT))
            {
                int next = coordinate.T < first || coordinate.T >= last ? first : coordinate.T + 1;
                advancingTimePlayback = true;
                try
                {
                    SetCoordinateInternal(coordinate.Z, coordinate.C, next);
                }
                finally
                {
                    advancingTimePlayback = false;
                }

                if (timePlaybackImage != null && (loopT || next < last))
                {
                    QueueTimePlayback();
                    return false;
                }
            }

            StopTimePlayback();
            return false;
        }

        private void StopTimePlayback()
        {
            timePlaybackRequest++;
            timePlaybackImage = null;
            timePlaybackTiming = null;
            timePlaybackClock.Reset();
            RemoveTimePlaybackTimer();
        }

        private void RemoveTimePlaybackTimer()
        {
            if (timePlaybackTimer != 0)
            {
                GLib.Source.Remove(timePlaybackTimer);
                timePlaybackTimer = 0;
            }
        }

        /// If the user right clicks on the bar, the barMenu pops up
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs The event that is triggered when a button is pressed.
        private void CBar_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            bar = 2;
            if (args.Event.Button == 3)
            {
                useRecordedTiming.Hide();
                barMenu.Popup();
            }
        }

        /// If the user right clicks on the toolbar, the toolbar menu pops up
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs The event that is triggered when a button is pressed.
        private void TBar_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            bar = 1;
            if (args.Event.Button == 3)
            {
                useRecordedTiming.Visible = SelectedImage is { SizeT: > 1 };
                barMenu.Popup();
            }
        }

        /// If the user right clicks on the ZBar, the ZBar menu pops up
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs The event that is triggered when a button is pressed.
        private void ZBar_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            bar = 0;
            if (args.Event.Button == 3)
            {
                useRecordedTiming.Hide();
                barMenu.Popup();
            }
        }

        /// If the user clicks on the loop button, then the loop variable for the current bar is toggled
        /// 
        /// @param o the object that the event is attached to
        /// @param ButtonPressEventArgs args
        private void Loop_Activated(object o, EventArgs args)
        {
            if (bar == 0)
                loopZ = !loopZ;
            else if (bar == 1)
                loopT = !loopT;
            else if (bar == 2)
                loopC = !loopC;
        }

        /// It creates a new instance of the Play class, and then calls the Show() method on that
        /// instance
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs The event arguments that are passed to the event handler.
        private void SetValueRange_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Play play = Play.Create();
            play.Show();
        }

        /// This function creates a new instance of the Play class and shows it
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs The event arguments that are passed to the event handler.
        private void PlaySpeed_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Play play = Play.Create();
            play.Show();
        }

        private void Stop_Activated(object o, EventArgs args)
        {
            if (bar == 0)
                playZ = false;
            else if (bar == 1)
                StopTimePlayback();
            else if (bar == 2)
                playC = false;
        }

        /// When the play button is pressed, the program checks which bar is selected and then starts a
        /// thread that will play the selected bar
        /// 
        /// @param o the object that called the event
        /// @param ButtonPressEventArgs args
        private void Play_Activated(object o, EventArgs args)
        {
            if (bar == 0)
            {
                if (endz == 0)
                    endz = SelectedImage.SizeZ - 1;
                playZ = true;
                threadZ = new System.Threading.Thread(PlayZ);
                threadZ.Start();
            }
            else if (bar == 1)
            {
                StartTimePlayback();
            }
            else if (bar == 2)
            {
                if (endc == 0)
                    endc = SelectedImage.SizeC - 1;
                playC = true;
                threadC = new System.Threading.Thread(PlayC);
                threadC.Start();
            }
        }

        /// It takes the selected ROI's and draws them on the image
        /// 
        /// @param o the object that called the event
        /// @param ButtonPressEventArgs 
        private void Fill_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ImageCommandHistory.Run(SelectedImage, "fill annotations into pixels", () =>
            {
                Bio.Graphics.Graphics g = Bio.Graphics.Graphics.FromImage(SelectedBuffer);
                List<ROI> rois = new List<ROI>();
                rois.AddRange(SelectedImage.AnnotationsR);
                rois.AddRange(SelectedImage.AnnotationsG);
                rois.AddRange(SelectedImage.AnnotationsB);
                foreach (ROI item in rois)
                {
                    Bio.Graphics.Pen p = new Bio.Graphics.Pen(Tools.DrawColor, (int)Tools.StrokeWidth, SelectedBuffer.BitsPerPixel);
                    if (item.Selected)
                    {
                        if (item.type == ROI.Type.Line)
                        {
                            PointD pf = SelectedImage.ToImageSpace(item.GetPoint(0));
                            PointD pf2 = SelectedImage.ToImageSpace(item.GetPoint(1));
                            g.DrawLine((int)pf.X, (int)pf.Y, (int)pf2.X, (int)pf2.Y);
                        }
                        else
                        if (item.type == ROI.Type.Rectangle)
                        {
                            g.FillRectangle(SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                        }
                        else
                        if (item.type == ROI.Type.Ellipse)
                        {
                            g.FillEllipse(SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                        }
                        else
                        if (item.type == ROI.Type.Freeform || item.type == ROI.Type.Polygon || item.type == ROI.Type.Polyline)
                        {
                            g.FillPolygon(SelectedImage.ToImageSpace(item.GetPointsF()), SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                        }
                    }
                }
                UpdateImage();
                UpdateView();
            });
        }

        /// Draws the selected annotations on the image
        /// 
        /// @param o the object that the event is being called from
        /// @param ButtonPressEventArgs args
        private void Draw_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ImageCommandHistory.Run(SelectedImage, "draw annotations into pixels", () =>
            {
                Bio.Graphics.Graphics g = Bio.Graphics.Graphics.FromImage(SelectedBuffer);
                List<ROI> rois = new List<ROI>();
                rois.AddRange(SelectedImage.AnnotationsR);
                rois.AddRange(SelectedImage.AnnotationsG);
                rois.AddRange(SelectedImage.AnnotationsB);
                foreach (ROI item in rois)
                {
                    Bio.Graphics.Pen p = new Bio.Graphics.Pen(Tools.DrawColor, (int)Tools.StrokeWidth, SelectedBuffer.BitsPerPixel);
                    g.pen = p;
                    if (item.Selected)
                    {
                        if (item.type == ROI.Type.Line)
                        {
                            PointD pf = SelectedImage.ToImageSpace(item.GetPoint(0));
                            PointD pf2 = SelectedImage.ToImageSpace(item.GetPoint(1));
                            g.DrawLine((int)pf.X, (int)pf.Y, (int)pf2.X, (int)pf2.Y);
                        }
                        else
                        if (item.type == ROI.Type.Rectangle)
                        {
                            g.DrawRectangle(SelectedImage.ToImageSpace(item.BoundingBox));
                        }
                        else
                        if (item.type == ROI.Type.Ellipse)
                        {
                            g.DrawEllipse(SelectedImage.ToImageSpace(item.BoundingBox));
                        }
                        else
                        if (item.type == ROI.Type.Freeform || item.type == ROI.Type.Polygon || item.type == ROI.Type.Polyline)
                        {
                            if (item.closed)
                            {
                                for (int i = 0; i < item.GetPointCount() - 1; i++)
                                {
                                    PointD pf = SelectedImage.ToImageSpace(item.GetPoint(i));
                                    PointD pf2 = SelectedImage.ToImageSpace(item.GetPoint(i + 1));
                                    g.DrawLine((int)pf.X, (int)pf.Y, (int)pf2.X, (int)pf2.Y);
                                }
                                PointD pp = SelectedImage.ToImageSpace(item.GetPoint(0));
                                PointD p2 = SelectedImage.ToImageSpace(item.GetPoint(item.GetPointCount() - 1));
                                g.DrawLine((int)pp.X, (int)pp.Y, (int)p2.X, (int)p2.Y);
                            }
                            else
                            {
                                for (int i = 0; i < item.GetPointCount() - 1; i++)
                                {
                                    PointD pf = SelectedImage.ToImageSpace(item.GetPoint(i));
                                    PointD pf2 = SelectedImage.ToImageSpace(item.GetPoint(i + 1));
                                    g.DrawLine((int)pf.X, (int)pf.Y, (int)pf2.X, (int)pf2.Y);
                                }
                            }
                        }
                    }
                }
                UpdateImage();
                UpdateView();
            });
        }

        /// It pastes the selection.
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtk3/stable/GtkWidget.html#GtkWidget-button-press-event
        private void Paste_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            PasteSelection();
        }

        /// It copies the selected text from the textview to the clipboard
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtkmm-tutorial/stable/sec-events-button.html.en
        private void Copy_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            CopySelection();
        }

        /// When the user closes the image tab, the tab is removed from the tab view
        /// 
        /// @param o The object that triggered the event
        /// @param DeleteEventArgs
        /// https://developer.gnome.org/gtkmm-tutorial/stable/sec-events-delete.html.en
        private async void ImageView_DeleteEvent(object o, DeleteEventArgs args)
        {
            args.RetVal = true;
            if (!_destroyRequested) await WorkspaceRecovery.CloseViewerAsync(this);
        }

        internal void CloseApproved()
        {
            if (_destroyRequested)
            {
                return;
            }

            _destroyRequested = true;
            // Prevent GTK's default delete handling — we manage teardown ourselves.
            // Without this, GTK proceeds to destroy and then the TabsView
            // WindowStateEvent sees a non-visible viewer and calls Present(),
            // which recreates the native window as an empty shell.

            // Remove this viewer from the TabsView list BEFORE disposing images,
            // so no event handler can re-present it while we're tearing down.
            var tabs = OwnerTabs;
            tabs?.RemoveViewer(this);
            CleanupViewerResources();

            for (int i = 0; i < this.Images.Count; i++)
            {
                var item = this.Images[i];
                AnnotationHistory.For(item).Clear();
                BioLib.Images.images.Remove(item);
                tabs?.RemoveTab(item.Filename);
                item.Dispose();
            }
            this.Images.Clear();
            Hide();
            Destroy();
        }

        /// When the user clicks on the "ID" button, a text input dialog is created and displayed. If
        /// the user clicks "OK", the ID of the selected annotation is set to the text entered by the
        /// user
        /// 
        /// @param o the object that the event is being called from
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtk-sharp/stable/Gtk.ButtonPressEventArgs.html
        /// 
        /// @return The response type of the dialog.
        private void RoiID_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            TextInput ti = TextInput.Create();
            ti.Show();
            UpdateView();
        }

        /// This function removes the selected annotations from the image
        /// 
        /// @param o The object that the event is being called on.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtk3/stable/GtkButton.html#GtkButton-clicked
        private void RoiDelete_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            DeleteSelectedRois();
            UpdateView();
        }

        private void DeleteSelectedRois()
        {
            if (SelectedImage == null)
                return;

            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(SelectedImage, "delete annotations");

            var toDelete = new HashSet<ROI>(selectedAnnotations);
            if (toDelete.Count == 0 && Tools.selectedROI != null)
                toDelete.Add(Tools.selectedROI);

            if (toDelete.Count == 0)
                return;

            foreach (var roi in toDelete)
            {
                if (roi == null)
                    continue;

                if (SelectedImage.Annotations.Contains(roi))
                    SelectedImage.Annotations.Remove(roi);
            }

            string key = GetOverlayKey(SelectedImage);
            var overlays = GetZarrLabelOverlays(SelectedImage);
            if (overlays != null && overlays.Count > 0)
            {
                overlays.RemoveAll(r => r != null && toDelete.Contains(r));
                SetZarrLabelOverlays(SelectedImage, overlays, key);
            }

            if (Tools.selectedROI != null && toDelete.Contains(Tools.selectedROI))
                Tools.selectedROI = null;

            foreach (var roi in toDelete)
            {
                if (roi != null)
                    roi.Selected = false;
            }
            UpdateStatus();
        }

        /// When the user clicks the "Go to Origin" button, the viewer's origin is set to the negative
        /// of the image's location
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtkmm-tutorial/stable/sec-events-button.html.en
        private void GoToOriginMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if (SelectedImage?.isPyramidal == true)
                PyramidalOrigin = new PointD(0, 0);
            else
                Origin = new PointD(-SelectedImage.Volume.Location.X, -SelectedImage.Volume.Location.Y);

            ForceNavigationRefresh();
        }

        /// This function is called when the user clicks on the "Go to Image" button in the menu
        /// 
        /// @param o The object that the event is being called from.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtk3/stable/GtkButton.html#GtkButton-clicked
        private void GoToImageMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if (Images.Count == 0)
                return;

            var picker = NumberPicker.Create(0, Images.Count - 1, SelectedIndex);
            picker.Title = "Go To Image";
            if (picker.Run() != (int)ResponseType.Ok)
                return;

            GoToImage((int)picker.SelectedValue);
        }

        #endregion

        /// When the combobox is changed, the third channel of the image is set to the value of the
        /// combobox
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void BBox_Changed(object sender, EventArgs e)
        {
            if (_updatingGui || SelectedImage == null)
                return;
            SelectedImage.rgbChannels[2] = bBox.Active;
            RefreshDisplayState(invalidatePyramidalTiles: true);
        }

        /// When the combobox is changed, the green channel is set to the value of the combobox
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void GBox_Changed(object sender, EventArgs e)
        {
            if (_updatingGui || SelectedImage == null)
                return;
            SelectedImage.rgbChannels[1] = gBox.Active;
            RefreshDisplayState(invalidatePyramidalTiles: true);
        }

        /// When the user clicks on the combobox, the function will update the rgbChannels array to
        /// reflect the new state of the combobox
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void RBox_Changed(object sender, EventArgs e)
        {
            if (_updatingGui || SelectedImage == null)
                return;
            SelectedImage.rgbChannels[0] = rBox.Active;
            RefreshDisplayState(invalidatePyramidalTiles: true);
        }

        private void RefreshDisplayState(bool invalidatePyramidalTiles = false)
        {
            var image = CurrentImage;
            if (image == null)
                return;

            if (invalidatePyramidalTiles && image.isPyramidal)
            {
                RefreshPyramidalTiles();
                UpdateView();
                return;
            }

            UpdateView();
        }

        bool initialized = false;
        private int _lastAllocatedWidth = 0;
        private int _lastAllocatedHeight = 0;

        private void PictureBox_SizeAllocated(object o, SizeAllocatedArgs args)
        {
            var image = CurrentImage;
            if (image == null) return;

            int newW = View.AllocatedWidth;
            int newH = View.AllocatedHeight;

            // Ignore trivial/degenerate sizes that GTK emits before the window is realized.
            if (newW <= 1 || newH <= 1) return;

            bool sizeChanged = (newW != _lastAllocatedWidth || newH != _lastAllocatedHeight);
            _lastAllocatedWidth  = newW;
            _lastAllocatedHeight = newH;

            if (image.isPyramidal)
            {
                image.PyramidalSize = new AForge.Size(newW, newH);
                UpdateScrollBars();

                // The first reliable moment we know the actual drawable size is
                // the first real SizeAllocated callback. Kick the initial fit +
                // render from here so startup does not depend on earlier window
                // lifecycle ordering.
                if (!initrend)
                {
                    initrend = true;
                    GLib.Idle.Add(() =>
                    {
                        if (_viewerCleanupDone || !ReferenceEquals(image, CurrentImage) || View == null ||
                            View.AllocatedWidth <= 1 || View.AllocatedHeight <= 1)
                            return false;

                        GoToImage(SelectedIndex);
                        RequestDeferredRender();
                        return false;
                    });
                }
            }
            else
                UpdateImage();

            if (!initialized)
            {
                // On macOS, GoToImage already ran in AddImage before SetupHandlers registered
                // this handler. On other platforms it may not have, so we call it once here
                // when we first get a real size.
                if (!MacOS)
                    GoToImage();
                initialized = true;
            }

            // Only re-render if the viewport size actually changed (not just GTK noise).
            if (sizeChanged)
                UpdateView();
        }

        /// > Draw an ellipse by drawing a circle and then scaling it
        /// 
        /// @param g The Cairo.Context object
        /// @param x The x-coordinate of the upper-left corner of the rectangle that defines the ellipse.
        /// @param y The y-coordinate of the center of the ellipse.
        /// @param width The width of the ellipse.
        /// @param height The height of the ellipse.
        private static void DrawEllipse(Cairo.Context g, double x, double y, double width, double height)
        {
            g.Save();
            g.MoveTo(x + (width / 2), y);
            g.Translate(x, y);
            g.Scale(width / 2.0, height / 2.0);
            g.Arc(0.0, 0.0, 1.0, 0.0, 2 * Math.PI);
            g.Restore();
            g.Stroke();
            g.Stroke();
        }
        /// It takes a System.Drawing.Color and returns a Cairo.Color
        /// 
        /// @param Color The color to convert
        /// 
        /// @return A Cairo.Color object.
        public static Cairo.Color FromColor(Color color)
        {
            return new Cairo.Color((double)color.R / 255, (double)color.G / 255, (double)color.B / 255);
        }

        /// If the scroll direction is up, and the value of the scrollbar is less than the upper limit,
        /// then increment the value of the scrollbar. If the scroll direction is down, and the value of
        /// the scrollbar is greater than the lower limit, then decrement the value of the scrollbar
        /// 
        /// @param o The object that the event is being called from.
        /// @param ScrollEventArgs This is the event that is passed to the event handler.
        private void TBar_ScrollEvent(object o, ScrollEventArgs args)
        {
            if (AdjustSliderFromScroll(tBar, args))
                args.RetVal = true;
        }
        /// If the scroll direction is up, and the value of the scrollbar is less than the upper limit,
        /// then increment the value of the scrollbar. If the scroll direction is down, and the value of
        /// the scrollbar is greater than the lower limit, then decrement the value of the scrollbar
        /// 
        /// @param o The object that the event is being called from.
        /// @param ScrollEventArgs The event arguments for the scroll event.
        private void CBar_ScrollEvent(object o, ScrollEventArgs args)
        {
            if (AdjustSliderFromScroll(cBar, args))
                args.RetVal = true;
        }
        /// If the scroll direction is up, and the value of the scrollbar is less than the upper limit,
        /// then increment the value of the scrollbar. If the scroll direction is down, and the value of
        /// the scrollbar is greater than the lower limit, then decrement the value of the scrollbar
        /// 
        /// @param o The object that the event is being called from.
        /// @param ScrollEventArgs This is the event that is passed to the event handler.
        private void ZBar_ScrollEvent(object o, ScrollEventArgs args)
        {
            if (AdjustSliderFromScroll(zBar, args))
                args.RetVal = true;
        }

        private void ImageView_WindowScrollEvent(object o, ScrollEventArgs args)
        {
            if (args.RetVal is bool handled && handled)
                return;

            if (TryAdjustSliderFromPointer(zBar, args) ||
                TryAdjustSliderFromPointer(cBar, args) ||
                TryAdjustSliderFromPointer(tBar, args))
            {
                args.RetVal = true;
            }
        }

        private bool TryAdjustSliderFromPointer(Gtk.Scale scale, ScrollEventArgs args)
        {
            if (scale == null || !scale.Visible || !scale.IsSensitive || !scale.IsRealized)
                return false;

            Gdk.Window hostWindow = scale.Window;
            if (hostWindow == null)
                return false;

            var allocation = scale.Allocation;
            hostWindow.GetOrigin(out int hostX, out int hostY);
            int widgetX = hostX + allocation.X;
            int widgetY = hostY + allocation.Y;

            double pointerX = args.Event.XRoot;
            double pointerY = args.Event.YRoot;

            bool inside =
                pointerX >= widgetX &&
                pointerX <= widgetX + allocation.Width &&
                pointerY >= widgetY &&
                pointerY <= widgetY + allocation.Height;

            return inside && AdjustSliderFromScroll(scale, args);
        }

        private bool AdjustSliderFromScroll(Gtk.Scale scale, ScrollEventArgs args)
        {
            if (scale?.Adjustment == null)
                return false;

            double delta = GetSliderScrollDelta(args);
            if (delta == 0)
                return false;

            double lower = scale.Adjustment.Lower;
            double upper = scale.Adjustment.Upper;
            double newValue = Math.Clamp(scale.Value + delta, lower, upper);
            if (Math.Abs(newValue - scale.Value) < double.Epsilon)
                return false;

            scale.Value = newValue;
            return true;
        }

        private static double GetSliderScrollDelta(ScrollEventArgs args)
        {
            if (args.Event.Direction == ScrollDirection.Up)
                return 1;
            if (args.Event.Direction == ScrollDirection.Down)
                return -1;
            if (args.Event.Direction == ScrollDirection.Smooth)
            {
                if (args.Event.DeltaY < 0)
                    return 1;
                if (args.Event.DeltaY > 0)
                    return -1;
            }
            return 0;
        }

        private void RefreshAfterCoordinateSliderChange()
        {
            if (SelectedImage?.isPyramidal == true)
                ForceNavigationRefresh();
            else
            {
                UpdateImages(true);
                RequestViewportRefresh();
            }
        }

        public static Gdk.Key keyDown = Gdk.Key.Key_3270_Test;
        /// This function is called when a key is pressed. It checks if the key is a function key, and
        /// if so, it performs the function
        /// 
        /// @param o The object that the event is being called on
        /// @param KeyPressEventArgs
        /// https://developer.gnome.org/gtk-sharp/stable/Gtk.KeyPressEventArgs.html
        /// 
        /// @return The key that was pressed.
        private void ImageView_KeyPressEvent(object o, KeyPressEventArgs e)
        {
            if (AnnotationHistoryUi.HandleShortcut(this, e))
                return;
            Plugins.KeyDownEvent(o, e);
            keyDown = e.Event.Key;

            // Shift/Caps Lock only change the key's case. Other modifiers are
            // reserved for application/OS shortcuts and must not pan or zoom.
            ModifierType nonNavigationModifiers = e.Event.State &
                ~(ModifierType.ShiftMask | ModifierType.LockMask | ModifierType.Mod2Mask);
            if (nonNavigationModifiers == 0 && HandleNavigationKey(e.Event.Key))
            {
                e.RetVal = true;
                return;
            }

            if (e.Event.Key == Gdk.Key.c && e.Event.State == ModifierType.ControlMask)
            {
                CopySelection();
            }
            if (e.Event.Key == Gdk.Key.v && e.Event.State == ModifierType.ControlMask)
            {
                PasteSelection();
            }
            foreach (Function item in Function.Functions.Values)
            {
                if (item.Key == e.Event.Key && item.Modifier == e.Event.State)
                {
                    if (item.FuncType == Function.FunctionType.ImageJ)
                        item.PerformFunction(true);
                    else
                        item.PerformFunction(false);
                }
            }
            Scripting.State st = new Scripting.State();
            st.key = e.Event.Key;
            st.p = mouseDown;
            st.type = Scripting.Event.Down;
            Scripting.UpdateState(st);
            UpdateView(true);
        }

        private bool HandleNavigationKey(Gdk.Key key)
        {
            if (SelectedImage == null || View == null)
                return false;

            bool zoomOut = key == Gdk.Key.q || key == Gdk.Key.Q;
            bool zoomIn = key == Gdk.Key.e || key == Gdk.Key.E;
            if (zoomOut || zoomIn)
            {
                PointD center = new PointD(View.AllocatedWidth / 2.0, View.AllocatedHeight / 2.0);
                if (SelectedImage.isPyramidal)
                    SetResolution(Resolution * (zoomIn ? 0.8 : 1.25), center);
                else
                    ZoomStackAtPoint(center, zoomIn ? 1.1 : 0.9);
                return true;
            }

            bool up = key == Gdk.Key.w || key == Gdk.Key.W;
            bool down = key == Gdk.Key.s || key == Gdk.Key.S;
            bool left = key == Gdk.Key.a || key == Gdk.Key.A;
            bool right = key == Gdk.Key.d || key == Gdk.Key.D;
            if (!up && !down && !left && !right)
                return false;

            const double screenPanStep = 50.0;
            if (SelectedImage.isPyramidal)
            {
                double worldStep = screenPanStep * Resolution;
                PyramidalOrigin = new PointD(
                    PyramidalOrigin.X + (right ? worldStep : left ? -worldStep : 0),
                    PyramidalOrigin.Y + (down ? worldStep : up ? -worldStep : 0));
            }
            else
            {
                double stepX = screenPanStep / Math.Max(double.Epsilon, PxWmicron * Scale.Width);
                double stepY = screenPanStep / Math.Max(double.Epsilon, PxHmicron * Scale.Height);
                Origin = new PointD(
                    Origin.X + (left ? stepX : right ? -stepX : 0),
                    Origin.Y + (down ? stepY : up ? -stepY : 0));
            }

            ForceNavigationRefresh();
            UpdateStatus();
            return true;
        }

        /// The function is called when the user presses a key on the keyboard
        /// 
        /// @param o The object that the event is being called from.
        /// @param KeyPressEventArgs
        /// https://developer.gnome.org/gtk-sharp/stable/Gtk.KeyPressEventArgs.html
        private void ImageView_KeyUpEvent(object o, KeyReleaseEventArgs e)
        {
            Plugins.KeyUpEvent(o, e);
            keyDown = Gdk.Key.Key_3270_Test;
            Scripting.State st = new Scripting.State();
            st.key = e.Event.Key;
            st.p = mouseUp;
            st.type = Scripting.Event.Up;
            Scripting.UpdateState(st);
        }
        /// The function is called when the user scrolls the mouse wheel. If the user is holding down
        /// the control key, the function will change the Level of the image. If the user is not
        /// holding down the control key, the function will change the z-slice of the image
        /// 
        /// @param o the object that the event is being called on
        /// @param ScrollEventArgs
        /// https://developer.gnome.org/gtkmm-tutorial/stable/sec-scroll-events.html.en
        private void ImageView_ScrollEvent(object o, ScrollEventArgs e)
        {
            Plugins.ScrollEvent(o, e);
            if (SelectedImage.isPyramidal)
            {
                // Anchor zoom to the mouse cursor for natural zoom-to-point behaviour.
                PointD anchor = MouseMove;
                if (e.Event.Direction == ScrollDirection.Smooth)
                {
                    // Smooth / trackpad scroll — use the continuous delta for fluid zoom.
                    double delta = e.Event.DeltaY;
                    if (delta == 0) return;
                    double factor = Math.Pow(2.0, delta * 0.1);
                    SetResolution(Resolution * factor, anchor);
                }
                else if (e.Event.Direction == ScrollDirection.Up)
                    SetResolution(Resolution * 0.8, anchor);   // zoom in
                else if (e.Event.Direction == ScrollDirection.Down)
                    SetResolution(Resolution * 1.25, anchor);  // zoom out
            }
            else
            {
                PointD anchor = MouseMove;
                if (e.Event.Direction == ScrollDirection.Smooth)
                {
                    double delta = e.Event.DeltaY;
                    if (delta == 0) return;
                    double factor = Math.Pow(2.0, delta * 0.1);
                    ZoomStackAtPoint(anchor, factor);
                }
                else if (e.Event.Direction == ScrollDirection.Up)
                    ZoomStackAtPoint(anchor, 1.1);
                else if (e.Event.Direction == ScrollDirection.Down)
                    ZoomStackAtPoint(anchor, 0.9);
            }
        }

        /// The function ValueChanged is called when the value of the trackbar is changed.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void ValueChangedZ(object? sender, EventArgs e)
        {
            if (_updatingCoordinate)
                return;
            SetCoordinate((int)zBar.Value, (int)cBar.Value, (int)tBar.Value);
        }
        /// The function ValueChanged is called when the value of the trackbar is changed.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void ValueChangedC(object? sender, EventArgs e)
        {
            if (_updatingCoordinate)
                return;
            SetCoordinate((int)zBar.Value, (int)cBar.Value, (int)tBar.Value);
        }
        /// The function ValueChanged is called when the value of the trackbar is changed.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void ValueChangedT(object? sender, EventArgs e)
        {
            if (_updatingCoordinate)
                return;
            SetCoordinate((int)zBar.Value, (int)cBar.Value, (int)tBar.Value);
        }
        private void UpdateScrollBars()
        {
            var image = CurrentImage;
            if (image?.isPyramidal == true)
            {
                // On macOS, panning is handled entirely by the pan tool (mouse drag).
                // The scrollbars use current-level pixel units but PyramidalOrigin is stored in
                // full-resolution pixel units — the mismatch causes GTK to clamp values and fire
                // spurious ValueChanged callbacks that jump the view. Hide them on macOS.
                if (MacOS)
                {
                    hScroll.Hide();
                    vScroll.Hide();
                    return;
                }
                hScroll.ShowAll();
                vScroll.ShowAll();

                // Keep the scrollbar adjustment coherent with the viewport size.
                // PyramidalOrigin is stored in full-resolution pixel space, so the
                // adjustment range and page size must also be in full-resolution pixels.
                double viewportW = Math.Max(1, View?.AllocatedWidth ?? 1) * Resolution;
                double viewportH = Math.Max(1, View?.AllocatedHeight ?? 1) * Resolution;

                var hAdj = hScroll.Adjustment;
                var vAdj = vScroll.Adjustment;

                TryGetPyramidalViewerBounds(image, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);

                hAdj.Lower = imageMinX;
                hAdj.Upper = imageMaxX;
                hAdj.PageSize = Math.Min(viewportW, Math.Max(1, hAdj.Upper - hAdj.Lower));

                vAdj.Lower = imageMinY;
                vAdj.Upper = imageMaxY;
                vAdj.PageSize = Math.Min(viewportH, Math.Max(1, vAdj.Upper - vAdj.Lower));

                hAdj.StepIncrement = Math.Max(1, hAdj.PageSize / 20.0);
                hAdj.PageIncrement = Math.Max(1, hAdj.PageSize / 2.0);
                vAdj.StepIncrement = Math.Max(1, vAdj.PageSize / 20.0);
                vAdj.PageIncrement = Math.Max(1, vAdj.PageSize / 2.0);
            }
            else
            {
                vScroll.Hide();
                hScroll.Hide();
            }
        }
        /// It updates the GUI to reflect the current state of the image
        public void UpdateGUI()
        {
            if (SelectedImage == null)
                return;
            if (_updatingGui)
                return;

            _updatingGui = true;
            try
            {
                EnsureImageChannels(SelectedImage);
                cBar.Adjustment.Lower = 0;
                cBar.Adjustment.Upper = Images[selectedIndex].SizeC - 1;
                zBar.Adjustment.Lower = 0;
                zBar.Adjustment.Upper = Images[selectedIndex].SizeZ - 1;
                tBar.Adjustment.Lower = 0;
                tBar.Adjustment.Upper = Images[selectedIndex].SizeT - 1;
                if (endz == 0 || endz > Images[selectedIndex].SizeZ - 1)
                    endz = Images[selectedIndex].SizeZ - 1;
                if (endc == 0 || endc > Images[selectedIndex].SizeC - 1)
                    endc = Images[selectedIndex].SizeC - 1;
                UpdateScrollBars();
                var store = new ListStore(typeof(string));
                bool packedZarr = PackedZarrRgb.IsPacked(SelectedImage);
                if (packedZarr)
                {
                    store.AppendValues("Red");
                    store.AppendValues("Green");
                    store.AppendValues("Blue");
                }
                else
                {
                    for (int i = 0; i < SelectedImage.Channels.Count; i++)
                        store.AppendValues(GetChannelDisplayLabel(SelectedImage.Channels[i], i));
                }
                rBox.Model = store;
                gBox.Model = store;
                bBox.Model = store;
                if (SelectedImage.Channels.Count > 0)
                {
                    int lastChannel = packedZarr ? PackedZarrRgb.SamplesPerChannel - 1 : SelectedImage.Channels.Count - 1;
                    rBox.Active = Math.Clamp(SelectedImage.rgbChannels[0], 0, lastChannel);
                    gBox.Active = Math.Clamp(SelectedImage.rgbChannels[1], 0, lastChannel);
                    bBox.Active = Math.Clamp(SelectedImage.rgbChannels[2], 0, lastChannel);
                }
                imagesMenu = new Menu();
                for (int i = 0; i < Images.Count; i++)
                {
                    if (Images[i] == null)
                    {
                        if (SelectedIndex >= Images.Count)
                            SelectedIndex--;
                        Images.RemoveAt(i);
                    }
                    MenuItem mi = new MenuItem(Images[i].Filename);
                    mi.ButtonPressEvent += Mi_ButtonPressEvent;
                    imagesMenu.Append(mi);
                }
                goToImageMenu.Submenu = imagesMenu;
                goToImageMenu.ShowAll();
            }
            finally
            {
                _updatingGui = false;
            }

            UpdateStatus();
        }

        private static string GetChannelDisplayLabel(Channel channel, int index)
        {
            string name = channel?.Name;
            if (string.IsNullOrWhiteSpace(name) ||
                (int.TryParse(name, out int numericName) && numericName == index))
                name = $"Channel {index + 1}";
            return $"{name} ({index + 1})";
        }

        private void EnsureImageChannels(BioImage image)
        {
            if (image?.Channels == null || image.Channels.Count == 0)
                return;

            bool packedZarr = PackedZarrRgb.IsPacked(image);
            int expectedChannels = packedZarr ? image.SizeC : Math.Max(1, Math.Max(image.SizeC, image.RGBChannelCount));
            if (!packedZarr && image.Resolutions != null && image.Resolutions.Count > 0)
            {
                var pixelFormat = image.Resolutions[0].PixelFormat;
                if (pixelFormat == AForge.PixelFormat.Format24bppRgb ||
                    pixelFormat == AForge.PixelFormat.Format48bppRgb)
                {
                    expectedChannels = Math.Max(expectedChannels, 3);
                }
            }

            if (expectedChannels > image.Channels.Count)
            {
                Channel template = image.Channels[0];
                while (image.Channels.Count < expectedChannels)
                {
                    Channel clone = new Channel(0, image.bitsPerPixel, 1)
                    {
                        Name = $"Channel {image.Channels.Count + 1}",
                        Fluor = template.Fluor,
                        Color = template.Color
                    };
                    image.Channels.Add(clone);
                }
            }

            for (int i = 0; i < image.Channels.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(image.Channels[i].Name))
                    image.Channels[i].Name = $"Channel {i + 1}";
            }

            int lastDisplayChannel = packedZarr ? PackedZarrRgb.SamplesPerChannel - 1 : image.Channels.Count - 1;
            if (_initializedRgbChannelDefaults.Add(image) &&
                image.rgbChannels[0] == 0 &&
                image.rgbChannels[1] == 0 &&
                image.rgbChannels[2] == 0)
            {
                image.rgbChannels[0] = 0;
                image.rgbChannels[1] = Math.Min(1, lastDisplayChannel);
                image.rgbChannels[2] = Math.Min(2, lastDisplayChannel);
            }

            image.rgbChannels[0] = Math.Clamp(image.rgbChannels[0], 0, lastDisplayChannel);
            image.rgbChannels[1] = Math.Clamp(image.rgbChannels[1], 0, lastDisplayChannel);
            image.rgbChannels[2] = Math.Clamp(image.rgbChannels[2], 0, lastDisplayChannel);
        }

        /// When a menu item is clicked, find the image that matches the menu item's label, and go to
        /// that image
        /// 
        /// @param o The object that the event is being called on.
        /// @param ButtonPressEventArgs
        /// https://developer.gnome.org/gtkmm-tutorial/stable/sec-event-handling.html.en
        /// 
        /// @return The return value is the index of the image in the list.
        private void Mi_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            MenuItem menuItem = (MenuItem)o;
            int i = 0;
            foreach (BioImage b in Images)
            {
                if (b.Filename == menuItem.Label)
                {
                    GoToImage(i);
                    return;
                }
                i++;
            }
        }

        /// It takes the selected ROIs and copies them to the clipboard
        public void CopySelection()
        {
            copys.Clear();
            string s = "";
            List<ROI> rois = new List<ROI>();
            rois.AddRange(SelectedImage.AnnotationsR);
            rois.AddRange(SelectedImage.AnnotationsG);
            rois.AddRange(SelectedImage.AnnotationsB);
            foreach (ROI item in rois)
            {
                if (item.Selected)
                {
                    copys.Add(item);
                    s += BioImage.ROIToString(item);
                }
            }
            Clipboard clipboard = Clipboard.Get(Gdk.Selection.Clipboard);
            clipboard.Text = s;
        }
        /// The function takes the text from the clipboard and splits it into lines. Each line is then
        /// converted into an ROI object and added to the list of annotations
        public void PasteSelection()
        {
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(SelectedImage, "paste annotations");
            Clipboard clipboard = Clipboard.Get(Gdk.Selection.Clipboard);
            string text = clipboard.WaitForText();
            string[] sts = text.Split(BioImage.NewLine);
            foreach (string line in sts)
            {
                if (line.Length > 8)
                {
                    ROI an = BioImage.StringToROI(line);
                    //We set the coordinates of the ROI's we are pasting
                    an.coord = GetCoordinate();
                    SelectedImage.Annotations.Add(an);
                }
            }
            UpdateView();
        }

        /* Defining an enum. */
        public enum ViewMode
        {
            Raw,
            Filtered,
            RGBImage,
            Emission,
        }
        bool openSlide = false;
        public bool OpenSlide
        {
            get { return openSlide; }
            set { openSlide = value; }
        }
        public static BioImage SelectedImage
        {
            get => App.viewer?.CurrentImage;
            set
            {
                if (value == null)
                    return;
                if (App.viewer == null)
                    App.viewer = ImageView.Create(value);
                App.viewer.Images[App.viewer.SelectedIndex] = value;
            }
        }
        private ViewMode viewMode = ViewMode.Filtered;
        /* Setting the view mode of the application. */
        public ViewMode Mode
        {
            get
            {
                return viewMode;
            }
            set
            {
                viewMode = value;
                if (viewMode == ViewMode.RGBImage)
                {
                    rgbStack.VisibleChild = rgbStack.Children[1];
                }
                else
                if (viewMode == ViewMode.Filtered)
                {
                    rgbStack.VisibleChild = rgbStack.Children[0];
                }
                else
                if (viewMode == ViewMode.Raw)
                {
                    rgbStack.VisibleChild = rgbStack.Children[0];
                }
                else
                {
                    rgbStack.VisibleChild = rgbStack.Children[0];
                }
                RefreshDisplayState(invalidatePyramidalTiles: true);
                if (ReferenceEquals(this, App.viewer) && SelectedImage is { } image)
                    GtkAutomation.CaptureViewerAction(image, GtkAutomation.ViewMode, value.ToString());
            }
        }
        /* A property that returns the R channel of the selected image. */
        public Channel RChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[0]];
            }
        }
        /* A property that returns the G channel of the selected image. */
        public Channel GChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[1]];
            }
        }
        /* A property that returns the B channel of the selected image. */
        public Channel BChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[2]];
            }
        }
        PointD origin = new PointD(0, 0);
        /* Origin of the viewer in microns */
        public PointD Origin
        {
            get { return origin; }
            set
            {
                if (!AllowNavigation)
                    return;

                origin = value;
                if (_suppressViewUpdates)
                    return;

                // Stack panning changes the draw transform. Reuse the cached pixels.
                RequestViewportRefresh(scheduleIdleRetry: false);
                if (CurrentImage?.isPyramidal == false)
                    CaptureAutomationViewport();
            }
        }
        /* Origin of the viewer in microns */
        public PointD TopRightOrigin
        {
            get
            {
                return new PointD((Origin.X - ((View.AllocatedWidth / 2) * pxWmicron)), (Origin.Y - ((View.AllocatedHeight / 2) * pxHmicron)));
            }
        }
        private bool _updatingScrollBars = false;
        public PointD PyramidalOriginTransformed
        {
            get { return new PointD(PyramidalOrigin.X * Resolution, PyramidalOrigin.Y * Resolution); }
            set { PyramidalOrigin = new PointD(value.X / Resolution, value.Y / Resolution); }
        }

        /* Setting the origin of a pyramidal image. */
        public PointD PyramidalOrigin
        {
            get => CurrentImage?.PyramidalOrigin ?? default;
            set
            {
                var image = CurrentImage;
                if (!AllowNavigation || image == null)
                    return;
                image.PyramidalOrigin = value;
                if (!MacOS)
                {
                    double viewWorldW = Math.Max(1, View?.AllocatedWidth ?? 1) * Resolution;
                    double viewWorldH = Math.Max(1, View?.AllocatedHeight ?? 1) * Resolution;
                    double worldRangeX = Math.Max(0, hScroll.Adjustment.Upper - hScroll.Adjustment.Lower);
                    double worldRangeY = Math.Max(0, vScroll.Adjustment.Upper - vScroll.Adjustment.Lower);
                    bool canPanX = image.isPyramidal && worldRangeX > viewWorldW;
                    bool canPanY = image.isPyramidal && worldRangeY > viewWorldH;

                    double maxX = Math.Max(hScroll.Adjustment.Lower, hScroll.Adjustment.Upper - hScroll.Adjustment.PageSize);
                    double maxY = Math.Max(vScroll.Adjustment.Lower, vScroll.Adjustment.Upper - vScroll.Adjustment.PageSize);
                    double clampedX = canPanX
                        ? Math.Clamp(value.X, hScroll.Adjustment.Lower, maxX)
                        : value.X;
                    double clampedY = canPanY
                        ? Math.Clamp(value.Y, vScroll.Adjustment.Lower, maxY)
                        : value.Y;

                    _updatingScrollBars = true;
                    if (canPanX && hScroll.Value != clampedX)
                        hScroll.Value = clampedX;
                    if (canPanY && vScroll.Value != clampedY)
                        vScroll.Value = clampedY;
                    _updatingScrollBars = false;
                }
                if (_suppressViewUpdates)
                    return;

                if (image.isPyramidal)
                {
                    // Pan and zoom only change which part of the same image is
                    // visible. In-flight tiles remain valid cache entries, so do
                    // not cancel their HTTP requests here. Cancellation is still
                    // used for channel, Z/T, threshold, and source changes where
                    // an old tile could contain genuinely stale pixel data.
                    slideRenderer?.InvalidateViewport();
                    // The Skia renderer does not cancel network I/O when its
                    // render state changes, so its existing generation invalidation
                    // is the viewport-safe equivalent.
                    sKSlideRenderer?.InvalidateRenderState();
                    UpdateView();
                    CaptureAutomationViewport();
                }
                else if (View != null)
                {
                    UpdateImages();
                    View.QueueDraw();
                }
            }
        }
        // Mouse wheel handler
        public void OnMouseWheel(object sender, ScrollEventArgs e)
        {
            double mouseX = e?.Event?.X ?? PyramidalOrigin.X;
            double mouseY = e?.Event?.Y ?? PyramidalOrigin.Y;
            if (e.Event.Direction == ScrollDirection.Up)
                ZoomAtPoint(mouseX, mouseY, false);
            else if (e.Event.Direction == ScrollDirection.Down)
                ZoomAtPoint(mouseX, mouseY, true);
        }
        public void ZoomAtPoint(double mouseX, double mouseY, bool zoomIn)
        {
            if (SelectedImage == null || !SelectedImage.isPyramidal) return;

            int currentLevel = Level;
            int nextLevel = zoomIn
                ? Math.Max(0, currentLevel - 1)
                : Math.Min(SelectedImage.Resolutions.Count - 1, currentLevel + 1);

            if (nextLevel == currentLevel)
                return;

            double currentResolution = SelectedImage.GetUnitPerPixel(currentLevel);
            double nextResolution = SelectedImage.GetUnitPerPixel(nextLevel);
            if (currentResolution <= 0 || nextResolution <= 0)
                return;

            // Batch the level/origin change so zoom only triggers one viewport
            // update instead of two separate renders.
            SetResolution(nextResolution, new PointD(mouseX, mouseY));
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, mouseX, mouseY, zoomIn);
        }
        public double Resolution
        {
            get
            {
                var image = CurrentImage;
                return image?.isPyramidal == true ? image.Resolution : 1;
            }
            set
            {
                var image = CurrentImage;
                if (image?.isPyramidal == true)
                    image.Resolution = value;
                if (!_suppressViewUpdates)
                {
                    if (image?.isPyramidal == true)
                        UpdateView();
                    else if (View != null)
                    {
                        try
                        {
                            UpdateImages();
                        }
                        catch (Exception)
                        {

                        }
                        if (!MacOS)
                            glArea?.RequestRedraw();
                        else
                            View.QueueDraw();
                    }
                }
            }
        }

        private void UpdateLevel()
        {
            if (!SelectedImage.isPyramidal) return;
            if (l != ImageView.SelectedImage.Level)
            {
                if (openSlide)
                    for (int j = 0; j < ImageView.SelectedImage.OpenSlideBase.stitch.gpuTiles.Count; j++)
                    {
                        var tile = ImageView.SelectedImage.OpenSlideBase.stitch.gpuTiles[j];
                        if (tile.Index.Level != Level)
                            tile.Dispose();
                    }
                else if (ImageView.SelectedImage.SlideBase?.stitch != null)
                    for (int j = 0; j < ImageView.SelectedImage.SlideBase.stitch.gpuTiles.Count; j++)
                    {
                        var tile = ImageView.SelectedImage.SlideBase.stitch.gpuTiles[j];
                        if (tile.Index.Level != Level)
                            tile.Dispose();
                    }
                l = ImageView.SelectedImage.Level;
            }
        }

        private int l;
        public int Level
        {
            get
            {
                return SelectedImage.LevelFromResolution(SelectedImage.Resolution);
            }
            set
            {
                if (value < 0)
                    return;
                if (SelectedImage?.Type == BioImage.ImageType.well)
                {
                    if (l != value)
                        l = value;
                    SelectedImage.Level = value;
                    UpdateScrollBars();
                    if (View != null)
                    {
                        UpdateImages();
                        View.QueueDraw();
                    }
                    return;
                }
                if (l != value)
                    UpdateLevel();
                l = value;
                SelectedImage.Level = l;
                UpdateScrollBars();
            }
        }

        private const double MinimumStackScale = 1e-6;
        private const double MaximumStackScale = 4096.0;
        SizeF scale = new SizeF(1, 1);
        /* A property that is used to set the scale of the view. */
        public SizeF Scale
        {
            get
            {
                return scale;
            }
            set
            {
                scale = value;
            }
        }
        /// It updates the status of the user.
        public void UpdateStatus()
        {
            if (_destroyRequested || _viewerCleanupDone || statusLabel == null || !ReferenceEquals(App.viewer, this))
                return;

            var image = SelectedImage;
            if (image == null || image.Resolutions.Count == 0 ||
                (image.Buffers.Count == 0 && image.Type != BioImage.ImageType.well && !image.IsZarrSource))
            {
                ClearCursorPixel();
                statusLabel.Text = string.Empty;
                statusLabel.TooltipText = null;
                return;
            }

            var timing = GetImageTimingAsync(image);
            var metadata = timing.IsCompletedSuccessfully ? timing.Result : null;
            string planeTiming = metadata?.DescribePlaneTiming(image.Coordinate) ?? string.Empty;

            ITileSchema? schema = openSlide
                ? (_openSlideBase ?? image.OpenSlideBase)?.Schema
                : (_slideBase ?? image.SlideBase)?.Schema;
            var grid = ViewerSpatialCalibration.ForDisplay(image, schema, Resolution, metadata);
            string pixelSize = grid?.DescribePixelSize() ?? string.Empty;
            string lineLength = ShowROIs ? DescribeSelectedLine(image, schema, grid, metadata) : string.Empty;
            string labelStatus = zarrLabelLoads.DescribeStatus(image, System.Diagnostics.Stopwatch.GetTimestamp());
            string retryHint = zarrLabelLoads.GetFailure(image) is null ? string.Empty :
                "Right-click the image and choose Retry Zarr Labels.";
            var tooltip = new[] { labelStatus, retryHint, lineLength, planeTiming, pixelSize }.Where(part => part.Length != 0);
            string tooltipText = string.Join(Environment.NewLine, tooltip);
            statusLabel.TooltipText = tooltipText.Length == 0 ? null : tooltipText;

            string position = string.Empty;
            PointD? cursorPixel = null;
            if (cursorScreenPosition is { } screen)
            {
                var world = ImageToViewSpace(screen.X, screen.Y);
                if (grid is { } display)
                {
                    if (display.CursorPixel(world) is { } pixel)
                    {
                        cursorPixel = pixel;
                        position = display.DescribePosition(pixel);
                    }
                }
                else
                {
                    cursorPixel = image.ToImageSpace(world);
                    position = $"({world.X:F}, {world.Y:F})";
                }
            }

            int displayLevel = grid?.Level ?? Level;
            UpdateCursorPixelSample(image, cursorPixel, grid?.Level ?? 0, grid.HasValue && image.isPyramidal);

            string coordinates = $"{zBar.Value + 1}/{zBar.Adjustment.Upper + 1}, " +
                $"{cBar.Value + 1}/{cBar.Adjustment.Upper + 1}, {tBar.Value + 1}/{tBar.Adjustment.Upper + 1}, ";
            if (lineLength.Length != 0)
                coordinates += lineLength + ", ";
            if (planeTiming.Length != 0)
                coordinates += planeTiming + ", ";

            string formattedResolution = FormatResolution(Resolution);
            if (pixelSize.Length != 0)
                coordinates += pixelSize + ", ";
            string cursorStatus = position.Length == 0 ? string.Empty : position + mouseColor + ", ";
            string labelPrefix = labelStatus.Length == 0 ? string.Empty : labelStatus + " · ";
            string imageStatus = labelPrefix + coordinates + cursorStatus + image.Resolutions[0].PixelFormat +
                $", ({image.Volume.Location.X:N2}, {image.Volume.Location.Y:N2}) ";
            if (image.Type == BioImage.ImageType.stack)
                statusLabel.Text = imageStatus + $"{Origin.X:N2},{Origin.Y:N2}, Res:{formattedResolution} Level:{displayLevel}";
            else if (image.Type == BioImage.ImageType.pyramidal || image.Type == BioImage.ImageType.well)
            {
                string wellStatus = image.Type == BioImage.ImageType.well ? $", WellIndex:{image.WellIndex}" : string.Empty;
                statusLabel.Text = imageStatus + $"{PyramidalOrigin.X:N2},{PyramidalOrigin.Y:N2} , Level:{displayLevel} Res:{formattedResolution}" +
                    wellStatus;
            }
        }

        internal static string DescribeSelectedLine(BioImage image, ITileSchema? schema, ViewerSpatialCalibration? grid,
            ImagePlaybackTiming? metadata)
        {
            if (GetSelectedLine(image) is not { } line)
                return string.Empty;

            // Annotations stay in the base image coordinate system while the viewport zooms.
            var baseGrid = grid?.Level == 0 ? grid : ViewerSpatialCalibration.ForLevel(image, schema, 0, metadata);
            return baseGrid?.DescribeLineLength(line.GetPoint(0), line.GetPoint(1)) ?? string.Empty;
        }

        private static ROI? GetSelectedLine(BioImage image)
        {
            ROI? selected = null;
            foreach (var roi in image.Annotations)
            {
                if (roi == null || !roi.Selected || roi.type != ROI.Type.Line ||
                    roi.coord != image.Coordinate || roi.GetPointCount() != 2)
                    continue;
                if (selected != null)
                    return null;
                selected = roi;
            }
            return selected;
        }

        private static string FormatResolution(double resolution)
        {
            double magnitude = Math.Abs(resolution);
            if (magnitude >= 1000) return resolution.ToString("F0");
            if (magnitude >= 100) return resolution.ToString("F1");
            if (magnitude >= 10) return resolution.ToString("F2");
            if (magnitude >= 1) return resolution.ToString("F3");
            if (magnitude >= 0.1) return resolution.ToString("F4");
            if (magnitude >= 0.01) return resolution.ToString("F5");
            return resolution.ToString("G4");
        }
        /// It updates the view.
        public void UpdateView(bool updateImages = true)
        {
            refresh = true;
            if (CurrentImage?.isPyramidal == true)
            {
                RequestDeferredRender();
            }
            else
            {
                UpdateImages(true);
                RequestViewportRefresh();
            }
        }
        private PointD? cursorScreenPosition;
        private string mouseColor = "";
        private int _cursorPixelSampleRequestId;
        private (BioImage Image, ZCT Coordinate, int Well, int Level, int X, int Y)? pendingCursorPixel;

        private void UpdateCursorPixelSample(BioImage image, PointD? imagePoint, int level, bool useTiles)
        {
            var raster = image.Resolutions[level];
            if (imagePoint is not { } point || !(point.X >= 0 && point.Y >= 0 &&
                point.X < (useTiles ? raster.SizeX : image.SizeX) && point.Y < (useTiles ? raster.SizeY : image.SizeY)))
            {
                ClearCursorPixel();
                return;
            }

            int pixelX = (int)Math.Floor(point.X);
            int pixelY = (int)Math.Floor(point.Y);
            if (image.IsZarrSource || useTiles)
            {
                var request = (image, image.Coordinate, image.WellIndex, level, pixelX, pixelY);
                if (pendingCursorPixel is { } pending && pending.Equals(request))
                    return;

                pendingCursorPixel = request;
                mouseColor = string.Empty;
                int id = Interlocked.Increment(ref _cursorPixelSampleRequestId);
                _ = UpdateCursorPixelValueAsync(image, image.Coordinate, level, pixelX, pixelY, id);
                return;
            }

            ClearCursorPixel();

            try
            {
                ZCT coordinate = image.Coordinate;
                if (image.isRGB)
                {
                    double red = image.GetValueRGB(coordinate.Z, RChannel.Index, coordinate.T,
                        pixelX, pixelY, 0);
                    double green = image.GetValueRGB(coordinate.Z, GChannel.Index, coordinate.T,
                        pixelX, pixelY, 1);
                    double blue = image.GetValueRGB(coordinate.Z, BChannel.Index, coordinate.T,
                        pixelX, pixelY, 2);
                    mouseColor = $", Val: ({FormatPixelValue(red)}, {FormatPixelValue(green)}, {FormatPixelValue(blue)})";
                }
                else
                {
                    double value = image.GetValueRGB(coordinate.Z, coordinate.C, coordinate.T,
                        pixelX, pixelY, 0);
                    mouseColor = $", Val: {FormatPixelValue(value)}";
                }
            }
            catch (Exception)
            {
                mouseColor = string.Empty;
            }
        }

        private static string FormatPixelValue(double value)
        {
            return Math.Abs(value - Math.Round(value)) < 0.000001
                ? value.ToString("F0")
                : value.ToString("G6");
        }

        private void ClearCursorPixel()
        {
            if (pendingCursorPixel.HasValue)
            {
                pendingCursorPixel = null;
                Interlocked.Increment(ref _cursorPixelSampleRequestId);
            }
            mouseColor = string.Empty;
        }

        private async Task UpdateCursorPixelValueAsync(
            BioImage image,
            ZCT coordinate,
            int level,
            int pixelX,
            int pixelY,
            int requestId)
        {
            try
            {
                // Avoid a remote request for every mouse event. Only the last
                // position after a short pause proceeds to the Zarr reader.
                await Task.Delay(60).ConfigureAwait(false);
                if (requestId != _cursorPixelSampleRequestId || !ReferenceEquals(image, SelectedImage))
                    return;

                string? value = null;
                if (image.IsZarrSource && image.Type != BioImage.ImageType.well && image.levels?.Count > level)
                {
                    double? measured = await SlideRenderer.SampleZarrLevelAsync(image, image.levels[level],
                        coordinate, level, pixelX, pixelY).ConfigureAwait(false);
                    if (measured.HasValue)
                        value = FormatPixelValue(measured.Value);
                }
                else if (image.IsZarrSource && image.Type == BioImage.ImageType.well && slideRenderer != null)
                {
                    double? measured = await slideRenderer.SampleZarrPixelAsync(image, coordinate, level, pixelX, pixelY)
                        .ConfigureAwait(false);
                    if (measured.HasValue)
                        value = FormatPixelValue(measured.Value);
                }
                else if (image.Type != BioImage.ImageType.well || !image.IsZarrSource)
                {
                    int frame = image.GetFrameIndex(coordinate.Z, coordinate.C, coordinate.T);
                    using var tile = await image.GetTile(frame, level, pixelX, pixelY, 1, 1, coordinate, returnRaw: true)
                        .ConfigureAwait(false);
                    value = FormatTileSample(tile);
                }

                if (value == null || requestId != _cursorPixelSampleRequestId || !ReferenceEquals(image, SelectedImage))
                    return;

                Gtk.Application.Invoke((s, e) =>
                {
                    if (_destroyRequested || _viewerCleanupDone || requestId != _cursorPixelSampleRequestId ||
                        !ReferenceEquals(image, SelectedImage))
                        return;
                    mouseColor = $", Val: {value}";
                    UpdateStatus();
                });
            }
            catch (Exception ex)
            {
                AppLog.Append($"Viewer pixel sample failed: {ex.Message}");
            }
        }

        private static string? FormatTileSample(Bitmap? tile)
        {
            if (tile?.Bytes is not { Length: > 0 } bytes)
                return null;
            return tile.PixelFormat switch
            {
                AForge.PixelFormat.Format24bppRgb when bytes.Length >= 3 => $"({bytes[0]}, {bytes[1]}, {bytes[2]})",
                AForge.PixelFormat.Format48bppRgb when bytes.Length >= 6 =>
                    $"({BitConverter.ToUInt16(bytes, 0)}, {BitConverter.ToUInt16(bytes, 2)}, {BitConverter.ToUInt16(bytes, 4)})",
                _ => SlideRenderer.DecodePixelSample(bytes, tile.PixelFormat) is double value ? FormatPixelValue(value) : null
            };
        }

        public bool showRROIs = true;
        public bool showGROIs = true;
        public bool showBROIs = true;
        public bool ShowROIs { get; private set; } = true;

        private void UpdateRoiMenuState()
        {
            if (roiShow != null)
                roiShow.Sensitive = !ShowROIs;
            if (roiHide != null)
                roiHide.Sensitive = ShowROIs;
        }

        public double GetScale()
        {
            return ToViewSizeW(ROI.selectBoxSize / Scale.Width);
        }
        public static bool x1State;
        public static bool x2State;
        public static bool mouseLeftState;
        public static ModifierType Modifiers;
        PointD pd;
        PointD mouseDownInt = new PointD(0, 0);
        PointD mouseMoveInt = new PointD(0, 0);
        PointD mouseUpInt = new PointD(0, 0);
        PointD mouseUp = new PointD(0, 0);
        PointD mouseDown = new PointD(0, 0);
        PointD mouseMove = new PointD(0, 0);
        public ROI selectedROI = new ROI();
        /* A property that returns the value of the mouseDownInt variable. */
        public PointD MouseDownInt
        {
            get { return mouseDownInt; }
            set { mouseDownInt = value; }
        }
        public PointD MouseMoveInt
        {
            get { return mouseMoveInt; }
            set { mouseMoveInt = value; }
        }
        public PointD MouseUpInt
        {
            get { return mouseUpInt; }
            set { mouseUpInt = value; }
        }
        public PointD MouseDown
        {
            get { return mouseDown; }
            set { mouseDown = value; }
        }
        public PointD MouseUp
        {
            get { return mouseUp; }
            set { mouseUp = value; }
        }
        public PointD MouseMove
        {
            get { return mouseMove; }
            set { mouseMove = value; }
        }

        List<ROI> copys = new List<ROI>();
        public List<ROI> GetSelectedROIs()
        {
            List<ROI> roi = new List<ROI>();
            List<ROI> rois = new List<ROI>();
            rois.AddRange(SelectedImage.AnnotationsR);
            rois.AddRange(SelectedImage.AnnotationsG);
            rois.AddRange(SelectedImage.AnnotationsB);
            foreach (ROI r in rois)
            {
                if (r.Selected)
                {
                    roi.Add(r);
                }
            }
            return roi;
        }
        public void ZoomAtPoint(float mouseX, float mouseY, bool zoomIn)
        {
            if (SelectedImage == null) return;

            // 1. Define zoom factor (e.g., 2.0x zoom steps)
            float zoomFactor = zoomIn ? 2.0f : 0.5f;

            // 2. Get the current level's scale relative to Full Res (Level 0)
            // Formula: CurrentLevelWidth / FullResWidth
            double currentLevelScale = (double)SelectedImage.Resolutions[SelectedImage.Level].SizeX / SelectedImage.SizeX;

            // 3. Find the "World Point" (Full Res Level 0) currently under the mouse
            // We add the origin to the mouse offset and then scale up to Level 0
            double worldX = (PyramidalOrigin.X + mouseX) / currentLevelScale;
            double worldY = (PyramidalOrigin.Y + mouseY) / currentLevelScale;

            // 4. Update your Level logic here
            // This is where you switch your 'CurrentLevelWidth' to the next level in the pyramid
            //UpdateLevel(zoomIn);

            // 5. Get the NEW level's scale relative to Full Res
            double newLevelScale = (double)SelectedImage.Resolutions[SelectedImage.Level].SizeX / SelectedImage.SizeX;

            // 6. Calculate the NEW PyramidalOrigin
            // To keep the world point at the same mouse position:
            // NewOrigin = (WorldPoint * NewScale) - MouseOffset
            float newOriginX = (float)(worldX * newLevelScale - mouseX);
            float newOriginY = (float)(worldY * newLevelScale - mouseY);

            // 7. Apply and Clamp (to ensure we don't scroll past image edges)
            TryGetPyramidalViewerBounds(SelectedImage, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);
            double viewWorldW = Math.Max(1, View?.AllocatedWidth ?? 1) * Resolution;
            double viewWorldH = Math.Max(1, View?.AllocatedHeight ?? 1) * Resolution;
            PyramidalOrigin = new PointD(
                ClampPyramidalOrigin(newOriginX, imageMinX, imageMaxX, viewWorldW),
                ClampPyramidalOrigin(newOriginY, imageMinY, imageMaxY, viewWorldH)
            );
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, mouseX, mouseY, zoomIn);
        }

        private void ZoomStackAtPoint(PointD mouseScreenPos, double factor)
        {
            if (SelectedImage == null || SelectedImage.isPyramidal)
                return;
            if (factor <= 0 || double.IsNaN(factor) || double.IsInfinity(factor))
                return;

            double oldScaleX = Math.Max(double.Epsilon, Scale.Width);
            double oldScaleY = Math.Max(double.Epsilon, Scale.Height);
            // Keep zoom-out effectively unbounded while avoiding zero/negative
            // scale values that would break coordinate conversion.
            double newScaleX = Math.Clamp(oldScaleX * factor, MinimumStackScale, MaximumStackScale);
            double newScaleY = Math.Clamp(oldScaleY * factor, MinimumStackScale, MaximumStackScale);

            // Non-pyramidal rendering uses:
            // screen = pixelsPerMicron * scale * (world + Origin).
            // Origin already contains any padding needed to center the image, so
            // subtracting half the viewport here applies the centering twice.
            double worldX = (mouseScreenPos.X / (PxWmicron * oldScaleX)) - Origin.X;
            double worldY = (mouseScreenPos.Y / (PxHmicron * oldScaleY)) - Origin.Y;

            Scale = new SizeF((float)newScaleX, (float)newScaleY);

            double newOriginX = (mouseScreenPos.X / (PxWmicron * newScaleX)) - worldX;
            double newOriginY = (mouseScreenPos.Y / (PxHmicron * newScaleY)) - worldY;

            Origin = new PointD(newOriginX, newOriginY);
            UpdateView(true);
            UpdateStatus();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, mouseScreenPos.X, mouseScreenPos.Y, factor);
        }

        /// <summary>
        /// Mouse motion event - delegates to Tools.cs for all tool logic
        /// </summary>
        private void ImageView_MotionNotifyEvent(object o, MotionNotifyEventArgs e)
        {
            App.viewer = this;
            Modifiers = e.Event.State;

            // Capture previous screen position BEFORE updating MouseMoveInt.
            PointD prevScreenPos = MouseMoveInt;

            MouseMove = new PointD(e.Event.X, e.Event.Y);
            MouseMoveInt = new PointD((int)e.Event.X, (int)e.Event.Y);

            // Convert to view space (world coordinates)
            PointD p = ImageToViewSpace(e.Event.X, e.Event.Y);
            cursorScreenPosition = MouseMove;
            if (SelectedImage == null)
                return;
            if (e.Event.State.HasFlag(ModifierType.Button2Mask) &&
                Tools.currentTool.type != Tools.Tool.Type.pan)
            {
                Tools.currentTool = Tools.GetTool("pan");
            }
            // Handle pyramidal overview navigation only when the drag is inside
            // the overview widget. Otherwise the active tool needs the event.
            if (e.Event.State.HasFlag(ModifierType.Button1Mask) &&
                TryNavigateFromOverview(e.Event.X, e.Event.Y))
            {
                UpdateStatus();
                pd = p;
                return;
            }
            if(App.tools!=null)
            App.tools.ToolMove(p, e);
            UpdateStatus();
            pd = p;
        }

        private bool TryNavigateFromOverview(double eventX, double eventY)
        {
            var image = CurrentImage;
            if (image?.isPyramidal != true || !ShowOverview)
                return false;

            EnsureOverviewCurrent(image);
            if (overview.Width <= 0 || overview.Height <= 0)
                return false;

            double overviewX = eventX;
            double overviewY = eventY;
            if (!overview.IntersectsWith(overviewX, overviewY))
                return false;

            TryGetPyramidalViewerBounds(image, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);
            double fullResWidth = Math.Max(1, imageMaxX - imageMinX);
            double fullResHeight = Math.Max(1, imageMaxY - imageMinY);
            double viewWorldW = View.AllocatedWidth * image.Resolution;
            double viewWorldH = View.AllocatedHeight * image.Resolution;

            double fullResX = imageMinX + (((overviewX - overview.X) / overview.Width) * fullResWidth);
            double fullResY = imageMinY + (((overviewY - overview.Y) / overview.Height) * fullResHeight);

            double originX = fullResX - (viewWorldW / 2.0);
            double originY = fullResY - (viewWorldH / 2.0);

            PyramidalOrigin = new PointD(
                ClampPyramidalOrigin(originX, imageMinX, imageMaxX, viewWorldW),
                ClampPyramidalOrigin(originY, imageMinY, imageMaxY, viewWorldH));
            return true;
        }

        /// <summary>
        /// Mouse button release event - delegates to Tools.cs for all tool logic
        /// </summary>
        private void ImageView_ButtonReleaseEvent(object o, ButtonReleaseEventArgs e)
        {
            Modifiers = e.Event.State;
            MouseUpInt = new PointD((int)e.Event.X, (int)e.Event.Y);

            if (Tools.currentTool.type == Tools.Tool.Type.pan && e.Event.Button == 2)
                Tools.currentTool = Tools.GetTool("move");
            if (e.Event.Button == 1)
                mouseLeftState = false;
            if (CurrentImage == null)
                return;
            App.viewer = this;
            PointD pointer = ImageToViewSpace(e.Event.X, e.Event.Y);
            mouseUp = pointer;

            if (SelectedImage == null)
                return;
            // Delegate all tool logic to Tools.cs
            App.tools.ToolUp(pointer, e);
            UpdateStatus();
        }

        /// <summary>
        /// Mouse button press event - handles basic UI interactions and delegates tool logic
        /// </summary>
        private void ImageView_ButtonPressEvent(object o, ButtonPressEventArgs e)
        {
            Modifiers = e.Event.State;
            View?.GrabFocus();

            if (e.Event.Button == 1)
                mouseLeftState = true;
            else
                mouseLeftState = false;
            if (CurrentImage == null)
                return;
            App.viewer = this;
            PointD pointer = ImageToViewSpace(e.Event.X, e.Event.Y);
            MouseDownInt = new PointD(e.Event.X, e.Event.Y);
            pd = pointer;
            mouseDown = pd;
            if (e.Event.Button == 2)
                Tools.currentTool = Tools.GetTool("pan");
            if (SelectedImage == null)
                return;

            if (e.Event.Button == 1 && TryNavigateFromOverview(e.Event.X, e.Event.Y))
                return;

            if (e.Event.Button == 1)
                TrySelectVisibleMaskAt(pointer.X, pointer.Y, e.Event.State.HasFlag(ModifierType.ControlMask));

            // Handle well plate level navigation
            if (ImageView.SelectedImage.Type == BioImage.ImageType.well)
            {
                if (e.Event.Button == 4)
                {
                    Level = ImageView.SelectedImage.Level - 1;
                }
                else if (e.Event.Button == 5)
                {
                    Level = ImageView.SelectedImage.Level + 1;
                }
            }

            // Context menu
            if (e.Event.Button == 3)
            {
                retryZarrLabels.Visible = zarrLabelLoads.GetFailure(SelectedImage) is not null;
                contextMenu.Popup();
                return; // Don't process tool events for right-click
            }

            // Mouse wheel scrolling for channel/time navigation
            if (e.Event.Button == 4 && Mode != ViewMode.RGBImage)
            {
                if (cBar.Value < cBar.Adjustment.Upper)
                    cBar.Value++;
                x1State = true;
            }
            else if (e.Event.Button == 4 && e.Event.State == ModifierType.ControlMask)
            {
                if (tBar.Value < tBar.Adjustment.Upper)
                    tBar.Value++;
                x1State = true;
            }

            if (e.Event.State != ModifierType.Button4Mask)
                x1State = false;

            if (e.Event.Button == 5 && Mode != ViewMode.RGBImage)
            {
                if (cBar.Value > cBar.Adjustment.Lower)
                    cBar.Value--;
                x2State = true;
            }
            else if (e.Event.Button == 5 && Modifiers == ModifierType.ControlMask && Mode != ViewMode.RGBImage)
            {
                if (tBar.Value > cBar.Adjustment.Lower)
                    tBar.Value--;
                x2State = true;
            }

            if (e.Event.State != ModifierType.Button5Mask)
                x2State = false;

            // Select which image is clicked (for multi-image views)
            int ind = 0;
            foreach (BioImage b in Images)
            {
                RectangleD r = new RectangleD(b.Volume.Location.X, b.Volume.Location.Y,
                                              b.Volume.Width, b.Volume.Height);
                if (r.IntersectsWith(pointer))
                {
                    selectedIndex = ind;
                    UpdateGUI();
                    break;
                }
                ind++;
            }

            cursorScreenPosition = new PointD(e.Event.X, e.Event.Y);
            App.tools.ToolDown(pointer, e);
            UpdateStatus();
            // On macOS pyramidal, a click alone doesn't change origin/resolution so there
            // is nothing to re-render. Avoid launching a spurious async pipeline invocation.
            if (!(MacOS && SelectedImage?.isPyramidal == true))
                UpdateView();
        }
        protected override void OnDestroyed()
        {
            base.OnDestroyed();
        }


        #region Conversion
        private int Width
        {
            get
            {
                return View.AllocatedWidth;
            }
        }
        private int Height
        {
            get
            {
                return View.AllocatedHeight;
            }
        }

        public static ROI SelectedAnnotation
        {
            get
            {
                foreach (var item in SelectedImage.Annotations)
                {
                    if (item.Selected)
                        return item;
                }
                return null;
            }
        }

        public double ImageViewWidth
        {
            get
            {
                double d = View.AllocatedWidth / Resolution;
                return d;
            }
        }
        public double ImageViewHeight
        {
            get
            {
                double d = View.AllocatedHeight / Resolution;
                return d;
            }
        }
        /// It takes a point in the image space and returns the point in the view space
        /// 
        /// @param x the x coordinate of the point in the image
        /// @param y the y coordinate of the point in the image
        /// 
        /// @return The point in the image space that corresponds to the point in the view space.
        public PointD ImageToViewSpace(double x, double y)
        {
            if (SelectedImage == null)
                return ToViewSpace(x, y);
            if (SelectedImage.isPyramidal)
            {
                // PyramidalOrigin is already in world coordinates. Convert the
                // screen-space mouse offset back into the same world space that
                // ToViewSpace() consumes.
                return new PointD(PyramidalOrigin.X + (x * Resolution),
                                  PyramidalOrigin.Y + (y * Resolution));
            }
            else
                return ToViewSpace(x, y);
        }
        /// Convert a point from world space to view space
        /// 
        /// @param PointF The point to convert
        /// 
        /// @return A PointD object.
        public PointF ToViewSpace(PointF p)
        {
            PointD d = ToViewSpace(p.X, p.Y);
            return new PointF((float)d.X, (float)d.Y);
        }
        /// > Converts a point from world space to view space
        /// 
        /// @param PointD A class that contains an X and Y value.
        /// 
        /// @return A PointD object.
        public PointD ToViewSpace(PointD p)
        {
            return ToViewSpace(p.X, p.Y); ;
        }
        public Widget View
        {
            get
            {
                if (currentView != null)
                    return currentView;
                if (MacOS)
                    return sk;
                return glArea;
            }
            set
            {
                currentView = value;
                if (value is SKDrawingArea drawingArea)
                    sk = drawingArea;
                if (value is SlideGLArea slideGlArea)
                    glArea = slideGlArea;
            }
        }
        public PointD ToViewSpace(double x, double y)
        {
            if (SelectedImage == null)
            {
                double dx = (ToViewSizeW(x) / Scale.Width) - Origin.X;
                double dy = (ToViewSizeH(y) / Scale.Height) - Origin.Y;
                return new PointD(dx, dy);
            }
            if (SelectedImage.isPyramidal)
            {
                // x, y are world (full-resolution pixel) coordinates.
                // Subtract the viewport origin and divide by Resolution to get screen pixels.
                return new PointD((x - PyramidalOrigin.X) / Resolution,
                                  (y - PyramidalOrigin.Y) / Resolution);
            }
            else
            {
                // This is the exact inverse of ToScreenRect's non-pyramidal
                // branch. Origin already includes image-centering padding.
                double dx = (ToViewSizeW(x) / Scale.Width) - Origin.X;
                double dy = (ToViewSizeH(y) / Scale.Height) - Origin.Y;
                return new PointD(dx, dy);
            }
        }

        /// Convert a value in microns to a value in pixels
        /// 
        /// @param d the size in microns
        /// 
        /// @return The return value is the size of the object in pixels.
        private double ToViewSizeW(double d)
        {
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double x = (double)(d / PxWmicron);
            return x;
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param d the size in microns
        /// 
        /// @return The return value is the size of the object in pixels.
        public double ToViewSizeH(double d)
        {
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double y = (double)(d / PxHmicron);
            return y;
        }
        /// Convert a distance in microns to a distance in pixels on the screen
        /// 
        /// @param d the distance in microns
        /// 
        /// @return The width of the image in pixels.
        public double ToViewW(double d)
        {
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double x = (double)(d / PxWmicron) / scale.Width;
            return x;
        }
        /// > Convert a distance in microns to a distance in pixels
        /// 
        /// @param d the distance in microns
        /// 
        /// @return The return value is the y-coordinate of the point in the view.
        public double ToViewH(double d)
        {
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double y = (double)(d / PxHmicron) / scale.Height;
            return y;
        }
        /// > It converts a point in world space to a point in screen space
        /// 
        /// @param x The x coordinate of the point to convert.
        /// @param y The y coordinate of the point to transform.
        /// 
        /// @return A PointD object.
        public PointD ToScreenSpace(double x, double y)
        {
            RectangleD f = ToScreenRect(x, y, 1, 1);
            return new PointD(f.X, f.Y);
        }
        /// > Converts a point from world space to screen space
        /// 
        /// @param PointD A class that contains an X and Y value.
        /// 
        /// @return A PointD object.
        public PointD ToScreenSpace(PointD p)
        {
            return ToScreenSpace(p.X, p.Y);
        }
        /// Convert a point in the world coordinate system to the screen coordinate system
        /// 
        /// @param PointF The point you want to convert to screen space.
        /// 
        /// @return A PointD object.
        public PointF ToScreenSpace(PointF p)
        {
            PointD pd = ToScreenSpace(p.X, p.Y);
            return new PointF((float)pd.X, (float)pd.Y);
        }
        /// > It takes an array of points and returns an array of points
        /// 
        /// @param p The point to convert
        /// 
        /// @return A PointF array.
        public PointF[] ToScreenSpace(PointF[] p)
        {
            PointF[] pf = new PointF[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                pf[i] = ToScreenSpace(p[i]);
            }
            return pf;
        }
        /// > It converts a 3D point to a 2D point
        /// 
        /// @param Point3D 
        /// 
        /// @return A PointF object.
        public PointF ToScreenSpace(Point3D p)
        {
            PointD pd = ToScreenSpace(p.X, p.Y);
            return new PointF((float)pd.X, (float)pd.Y);
        }
        /// ToScreenScaleW() returns the number of pixels that correspond to the given number of microns
        /// 
        /// @param x the x coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenScaleW(double x)
        {
            return (float)(-x * PxWmicron * Scale.Width);
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param y the y coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenScaleH(double y)
        {
            return (float)(-y * PxHmicron * Scale.Height);
        }
        /// > Convert a point in the world coordinate system to a point in the screen coordinate system
        /// 
        /// @param PointD 
        /// 
        /// @return A PointF object.
        public PointF ToScreenScale(PointD p)
        {
            float x = ToScreenScaleW((float)p.X);
            float y = ToScreenScaleH((float)p.Y);
            return new PointF(x, y);
        }
        /// It converts a rectangle in microns to a rectangle in pixels
        /// 
        /// @param x The x coordinate of the rectangle
        /// @param y -0.0015
        /// @param w width of the image in microns
        /// @param h height of the rectangle
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenRect(double x, double y, double w, double h)
        {
            if (SelectedImage == null)
            {
                double dx = (pxWmicron * (-Origin.X)) * Scale.Width;
                double dy = (pxHmicron * (-Origin.Y)) * Scale.Height;
                RectangleD rf = new RectangleD((PxWmicron * x * Scale.Width + dx), (PxHmicron * y * Scale.Height + dy), (PxWmicron * w * Scale.Width), (PxHmicron * h * Scale.Height));
                return rf;
            }
            if (SelectedImage.isPyramidal)
            {
                PointD d = ToViewSpace(x, y);
                double dw = ToViewSizeW(w);
                double dh = ToViewSizeH(h);
                return new RectangleD(d.X, d.Y, dw, dh);
            }
            else
            {
                double dx = (pxWmicron * (Origin.X)) * Scale.Width;
                double dy = (pxHmicron * (Origin.Y)) * Scale.Height;
                RectangleD rf = new RectangleD((PxWmicron * x * Scale.Width + dx), (PxHmicron * y * Scale.Height + dy), (PxWmicron * w * Scale.Width), (PxHmicron * h * Scale.Height));
                return rf;
            }
        }

        /// > It converts a rectangle from world space to screen space
        /// 
        /// @param RectangleD The rectangle to convert.
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenSpace(RectangleD p)
        {
            return ToScreenRect(p.X, p.Y, p.W, p.H);
        }
        /// > It converts a rectangle from world space to screen space
        /// 
        /// @param RectangleF The rectangle to convert.
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenSpace(RectangleF p)
        {
            return ToScreenRect(p.X, p.Y, p.Width, p.Height);
        }
        /// It takes an array of RectangleD objects and returns an array of RectangleF objects
        /// 
        /// @param p The rectangle to convert
        /// 
        /// @return A RectangleF[]
        public RectangleD[] ToScreenSpace(RectangleD[] p)
        {
            RectangleD[] rs = new RectangleD[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                rs[i] = ToScreenSpace(p[i]);
            }
            return rs;
        }

        /// > Convert a list of points from world space to screen space
        /// 
        /// @param p The point to convert
        /// 
        /// @return A PointF[] array of points.
        public PointD[] ToScreenSpace(PointD[] p)
        {
            PointD[] rs = new PointD[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                PointD pd = ToScreenSpace(p[i]);
                rs[i] = new PointD((float)pd.X, (float)pd.Y);
            }
            return rs;
        }
        /// ToScreenW(x) = x * PxWmicron
        /// 
        /// @param x the x coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public double ToScreenW(double x)
        {
            return (float)(x * PxWmicron);
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param y the y coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenH(double y)
        {
            return (float)(y * PxHmicron);
        }
        /// This function is used to go to the image at the specified index
        public void GoToImage()
        {
            GoToImage(SelectedIndex);
        }

        internal ViewerViewport GetAutomationViewport()
        {
            if (TryReadAutomationViewport(SelectedImage, out var viewport))
                return viewport;

            throw new InvalidOperationException("Show the image viewer before reading its visible region.");
        }

        internal void ApplyAutomationViewport(ViewerViewport viewport)
        {
            var image = SelectedImage;
            if (!TryGetAutomationViewportGeometry(image, out var bounds, out int width, out int height))
                throw new InvalidOperationException("Show the image viewer before restoring its visible region.");
            if (!AllowNavigation)
                throw new InvalidOperationException("Enable navigation in the image viewer before restoring its visible region.");

            var center = viewport.GetCenter(bounds);
            double regionWidth = viewport.Width * bounds.W;
            double regionHeight = viewport.Height * bounds.H;
            if (!viewport.IsValid || !double.IsFinite(center.X) || !double.IsFinite(center.Y) ||
                !double.IsFinite(regionWidth) || !double.IsFinite(regionHeight) || regionWidth <= 0 || regionHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(viewport), "The recorded region does not fit the active image geometry.");

            if (image.isPyramidal)
            {
                double resolution = Math.Max(regionWidth / width, regionHeight / height);
                var targetOrigin = new PointD(center.X - width / 2.0 * resolution, center.Y - height / 2.0 * resolution);
                if (!double.IsFinite(resolution) || resolution <= 0 ||
                    !double.IsFinite(targetOrigin.X) || !double.IsFinite(targetOrigin.Y))
                    throw new ArgumentOutOfRangeException(nameof(viewport), "The recorded region is outside the viewer's zoom range.");
                image.Resolution = resolution;
                PyramidalOrigin = targetOrigin;
            }
            else
            {
                double fitScale = Math.Min(width / (regionWidth * PxWmicron), height / (regionHeight * PxHmicron));
                float targetScale = (float)Math.Clamp(fitScale, MinimumStackScale, MaximumStackScale);
                var targetOrigin = new PointD(width / (2 * PxWmicron * targetScale) - center.X,
                    height / (2 * PxHmicron * targetScale) - center.Y);
                if (!double.IsFinite(fitScale) || fitScale <= 0 ||
                    !double.IsFinite(targetOrigin.X) || !double.IsFinite(targetOrigin.Y))
                    throw new ArgumentOutOfRangeException(nameof(viewport), "The recorded region is outside the viewer's zoom range.");
                Scale = new SizeF(targetScale, targetScale);
                Origin = targetOrigin;
                UpdateView(true);
            }
        }

        private void CaptureAutomationViewport()
        {
            if (_suppressViewUpdates || _isApplyingGoToImage || _updatingGui ||
                !ReferenceEquals(this, App.viewer) || App.Automation?.IsRecording != true)
                return;

            var image = SelectedImage;
            if (TryReadAutomationViewport(image, out var viewport))
                GtkAutomation.CaptureViewerAction(image, GtkAutomation.Viewport, viewport.Serialize(), replacePrevious: true);
        }

        private bool TryReadAutomationViewport(BioImage image, out ViewerViewport viewport)
        {
            viewport = default;
            if (!TryGetAutomationViewportGeometry(image, out var bounds, out int width, out int height))
                return false;

            RectangleD region;
            if (image.isPyramidal)
                region = new RectangleD(PyramidalOrigin.X, PyramidalOrigin.Y, width * Resolution, height * Resolution);
            else
                region = new RectangleD(-Origin.X, -Origin.Y, width / (PxWmicron * Scale.Width), height / (PxHmicron * Scale.Height));

            viewport = ViewerViewport.FromRegion(bounds, region);
            return viewport.IsValid;
        }

        private bool TryGetAutomationViewportGeometry(BioImage image, out RectangleD bounds, out int width, out int height)
        {
            bounds = default;
            width = View?.AllocatedWidth ?? 0;
            height = View?.AllocatedHeight ?? 0;
            if (image == null || width < 2 || height < 2)
                return false;

            if (image.isPyramidal)
            {
                TryGetPyramidalViewerBounds(image, out double minX, out double minY, out double maxX, out double maxY);
                bounds = new RectangleD(minX, minY, maxX - minX, maxY - minY);
            }
            else
            {
                if (!double.IsFinite(PxWmicron) || PxWmicron <= 0 || !double.IsFinite(PxHmicron) || PxHmicron <= 0)
                    return false;
                bounds = new RectangleD(image.Volume.Location.X, image.Volume.Location.Y,
                    Math.Max(image.Volume.Width, image.SizeX * image.PhysicalSizeX),
                    Math.Max(image.Volume.Height, image.SizeY * image.PhysicalSizeY));
            }

            return double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
                double.IsFinite(bounds.W) && bounds.W > 0 && double.IsFinite(bounds.H) && bounds.H > 0;
        }

        private static bool IsZarrSource(BioImage image)
        {
            if (image == null)
                return false;

            string source = image.file;
            if (string.IsNullOrWhiteSpace(source))
                source = image.Filename;

            return source.Contains(".zarr", StringComparison.OrdinalIgnoreCase) ||
                   source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                   source.StartsWith("s3://", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryGetPyramidalViewerBounds(BioImage image, out double minX, out double minY, out double maxX, out double maxY)
        {
            minX = 0;
            minY = 0;
            maxX = 1;
            maxY = 1;

            if (image == null)
                return false;

            minX = image.Volume.Location.X;
            minY = image.Volume.Location.Y;
            maxX = minX + image.Volume.Width;
            maxY = minY + image.Volume.Height;

            ITileSchema schema = null;
            if (ReferenceEquals(image, CurrentImage))
            {
                schema = openSlide
                    ? _openSlideBase?.Schema
                    : _slideBase?.Schema;
            }

            schema ??= image.OpenSlideBase?.Schema;
            schema ??= image.SlideBase?.Schema;

            if (schema?.Extent != null)
            {
                minX = schema.Extent.MinX;
                maxX = schema.Extent.MaxX;
                minY = -schema.Extent.MaxY;
                maxY = -schema.Extent.MinY;
            }

            if (maxX <= minX)
                maxX = minX + 1;
            if (maxY <= minY)
                maxY = minY + 1;

            return true;
        }

        private static void NormalizeOsmSchemaOrigin(SlideBase slideBase, BioImage image = null)
        {
            if (slideBase?.Schema is not TileSchema schema)
                return;
            if (schema.YAxis != YAxis.OSM)
                return;

            BioImage bioImage = image ?? slideBase.Image?.BioImage;
            if (bioImage?.Type != BioImage.ImageType.well &&
                bioImage?.Resolutions != null &&
                bioImage.Resolutions.Count > 0 &&
                schema.Resolutions != null &&
                schema.Resolutions.Count > 0)
            {
                var baseResolution = bioImage.Resolutions[0];
                double unitsPerPixel = schema.Resolutions.ContainsKey(0)
                    ? schema.Resolutions[0].UnitsPerPixel
                    : schema.Resolutions.OrderBy(kv => kv.Key).First().Value.UnitsPerPixel;

                if (unitsPerPixel > 0 && baseResolution.SizeX > 0 && baseResolution.SizeY > 0)
                {
                    double expectedWidth = baseResolution.SizeX * unitsPerPixel;
                    double expectedHeight = baseResolution.SizeY * unitsPerPixel;
                    double extentWidth = schema.Extent.MaxX - schema.Extent.MinX;
                    double extentHeight = schema.Extent.MaxY - schema.Extent.MinY;

                    if (Math.Abs(extentWidth - expectedWidth) > Math.Max(1e-6, expectedWidth * 0.001) ||
                        Math.Abs(extentHeight - expectedHeight) > Math.Max(1e-6, expectedHeight * 0.001))
                    {
                        double stageX = baseResolution.StageSizeX;
                        double stageY = baseResolution.StageSizeY;
                        schema.Extent = new Extent(
                            stageX,
                            -(stageY + expectedHeight),
                            stageX + expectedWidth,
                            -stageY);
                    }
                }
            }

            schema.OriginX = schema.Extent.MinX;
            schema.OriginY = schema.Extent.MaxY;
        }

        private static double ClampPyramidalOrigin(double requestedOrigin, double imageMin, double imageMax, double viewWorldSize)
        {
            double imageSize = Math.Max(1, imageMax - imageMin);
            if (viewWorldSize >= imageSize)
                return imageMin - ((viewWorldSize - imageSize) / 2.0);

            double maxOrigin = imageMax - viewWorldSize;
            return Math.Max(imageMin, Math.Min(requestedOrigin, maxOrigin));
        }

        private void ForceNavigationRefresh()
        {
            if (CurrentImage?.isPyramidal == true)
            {
                // Go To, pan, and zoom only change viewport geometry. Keep
                // reusable tile downloads alive and supersede stale layout work.
                slideRenderer?.InvalidateViewport();
                sKSlideRenderer?.InvalidateRenderState();
                ExecuteDeferredRender();
                ScheduleNavigationRenderRetry(50);
                ScheduleNavigationRenderRetry(150);
            }

            UpdateView();
            View?.QueueDraw();
            if (!MacOS)
                glArea?.RequestRedraw();
        }

        private void ScheduleNavigationRenderRetry(uint delayMs)
        {
            GLib.Timeout.Add(delayMs, () =>
            {
                if (_viewerCleanupDone || CurrentImage?.isPyramidal != true)
                    return false;

                ExecuteDeferredRender();
                View?.QueueDraw();
                if (!MacOS)
                    glArea?.RequestRedraw();

                return false;
            });
        }

        internal void CheckAutomationImageSelection(int index)
        {
            if (index < 0 || index >= Images.Count)
                throw new ArgumentOutOfRangeException(nameof(index));

            if (index != SelectedIndex &&
                (_isApplyingGoToImage || View == null || View.AllocatedWidth < 10 || View.AllocatedHeight < 10))
            {
                throw new InvalidOperationException($"Show the viewer for “{Images[index].Filename}” before replaying the recording.");
            }
        }

        public void GoToImage(int i)
        {
            if (i < 0 || Images.Count <= i)
                return;
            if (_isApplyingGoToImage)
            {
                _pendingGoToImageIndex = i;
                return;
            }

            // Ensure viewport is valid before doing any math
            int vpW = View.AllocatedWidth;
            int vpH = View.AllocatedHeight;

            if (vpW < 10 || vpH < 10)
            {
                void OnAllocated(object sender, SizeAllocatedArgs args)
                {
                    if (args.Allocation.Width < 10 || args.Allocation.Height < 10)
                        return;

                    View.SizeAllocated -= OnAllocated;
                    GoToImage(i);
                }

                View.SizeAllocated += OnAllocated;
                return;
            }

            bool imageChanged = selectedIndex != i;
            if (imageChanged)
                App.tools?.ResetAnnotationGesture();
            _isApplyingGoToImage = true;
            _suppressViewUpdates = true;
            try
            {
                if (imageChanged)
                {
                    selectedIndex = i;
                    Initialize();
                    UpdateGUI();
                }

                BioImage currentImage = Images[i];
                if (currentImage == null)
                    return;

                if (currentImage.isPyramidal)
                {
                    TryGetPyramidalViewerBounds(currentImage, out double imageMinX, out double imageMinY, out double imageMaxX, out double imageMaxY);

                    double imageWorldW = imageMaxX - imageMinX;
                    double imageWorldH = imageMaxY - imageMinY;
                    if (imageWorldW <= 0) imageWorldW = 1;
                    if (imageWorldH <= 0) imageWorldH = 1;

                    double targetRes = Math.Max(imageWorldW / vpW, imageWorldH / vpH);
                    if (targetRes <= 0) targetRes = 1;

                    Resolution = targetRes;
                    UpdateScrollBars();

                    double viewWorldW = vpW * Resolution;
                    double viewWorldH = vpH * Resolution;
                    double originX = imageMinX - ((viewWorldW - imageWorldW) / 2.0);
                    double originY = imageMinY - ((viewWorldH - imageWorldH) / 2.0);
                    PyramidalOrigin = new PointD(originX, originY);
                }
                else
                {
                    double imageWorldW = Math.Max(currentImage.Volume.Width, currentImage.SizeX * currentImage.PhysicalSizeX);
                    double imageWorldH = Math.Max(currentImage.Volume.Height, currentImage.SizeY * currentImage.PhysicalSizeY);
                    if (imageWorldW <= 0) imageWorldW = 1;
                    if (imageWorldH <= 0) imageWorldH = 1;

                    double wx = vpW / (PxWmicron * imageWorldW);
                    double wy = vpH / (PxHmicron * imageWorldH);

                    float fitScale = (float)Math.Min(wx, wy);
                    if (fitScale <= 0) fitScale = 1;

                    Scale = new SizeF(fitScale, fitScale);

                    double viewWorldW = vpW / (PxWmicron * fitScale);
                    double viewWorldH = vpH / (PxHmicron * fitScale);
                    double originX = -currentImage.Volume.Location.X + ((viewWorldW - imageWorldW) / 2.0);
                    double originY = -currentImage.Volume.Location.Y + ((viewWorldH - imageWorldH) / 2.0);
                    Origin = new PointD(originX, originY);
                }
            }
            finally
            {
                _suppressViewUpdates = false;
                _isApplyingGoToImage = false;
            }

            ForceNavigationRefresh();
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), true, i);

            if (_pendingGoToImageIndex.HasValue)
            {
                int pendingIndex = _pendingGoToImageIndex.Value;
                _pendingGoToImageIndex = null;
                if (pendingIndex != i)
                    GoToImage(pendingIndex);
            }
        }

        /// <summary>
        /// Returns the smallest real pyramid UnitsPerPixel that still fits the
        /// current viewport. Excludes macro/label thumbnail levels and falls
        /// back to BioImage.GetUnitPerPixel if no schema is available yet.
        /// </summary>
        private double GetViewportFitResolution(double targetResolution)
        {
            if (!SelectedImage.isPyramidal || targetResolution <= 0)
                return targetResolution <= 0 ? 1 : targetResolution;

            var schema = openSlide
                ? _openSlideBase?.Schema
                : _slideBase?.Schema;

            if (schema?.Resolutions != null && schema.Resolutions.Count > 0)
            {
                double? smallest = null;
                double? best = null;
                foreach (var kv in schema.Resolutions.OrderBy(kv => kv.Value.UnitsPerPixel))
                {
                    double upx = kv.Value.UnitsPerPixel;
                    smallest ??= upx;
                    if (upx >= targetResolution)
                    {
                        best = upx;
                        break;
                    }
                }

                if (best.HasValue)
                    return best.Value;
                if (schema.Resolutions.Count > 0)
                    return schema.Resolutions.OrderByDescending(kv => kv.Value.UnitsPerPixel).First().Value.UnitsPerPixel;
            }

            double fallback = SelectedImage.GetUnitPerPixel(SelectedImage.Resolutions.Count - 1);
            return fallback > 0 ? fallback : targetResolution;
        }

        private double PickInitialResolution(BioImage image)
        {
            // Exclude macro/label levels.
            int maxLevel = (image.MacroResolution ?? image.Resolutions.Count) - 1;
            maxLevel = Math.Clamp(maxLevel, 0, image.Resolutions.Count - 1);

            // Prefer reading from the schema so we match TileUtil.GetLevel exactly.
            var schema = openSlide
                ? (ITileSchema)_openSlideBase?.Schema
                : _slideBase?.Schema;

            if (schema?.Resolutions != null && schema.Resolutions.Count > 0)
            {
                // Schema resolutions are keyed 0..N where 0=finest, N=coarsest.
                // Find the largest key that is <= maxLevel.
                int schemaMax = Math.Min(maxLevel, schema.Resolutions.Keys.Max());
                return schema.Resolutions[schemaMax].UnitsPerPixel;
            }

            // Fallback: derive from BioImage geometry (used before SlideBase is set).
            return image.GetUnitPerPixel(maxLevel);
        }

        #endregion

        #region OpenSlide
        private OpenSlideBase _openSlideBase;
        private OpenSlideGTK.ISlideSource _openSlideSource;
        private BioLib.ISlideSource _slideSource;
        private SlideBase _slideBase;
        /// <summary>
        /// Open slide file
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        /// <summary>
        /// Rebuilds the tile schema and renderer source for a well image when the
        /// active well field (WellIndex) has been changed from outside (e.g. the
        /// PlateTool UI).  Call this after setting SelectedImage.WellIndex.
        /// </summary>
        public void ReinitializeWellField()
        {
            if (SelectedImage?.Type != BioImage.ImageType.well) return;
            if (_slideBase == null) return;

            _slideBase.RebuildSchemaForWell(SelectedImage);
            NormalizeOsmSchemaOrigin(_slideBase, SelectedImage);

            if (MacOS) sKSlideRenderer?.SetSource(_slideBase);
            else       slideRenderer?.SetSource(_slideBase);

            // GoToImage resets the viewport to fit the new field and triggers a render.
            GoToImage(selectedIndex);
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, SelectedImage?.file ?? string.Empty, SelectedImage.WellIndex);
        }

        private void Initialize()
        {
            var image = CurrentImage;
            // Pyramidal images can come from either OpenSlideBase or SlideBase.
            // Zarr-backed pyramids are not guaranteed to report ImageType.pyramidal
            // even when they need the pyramidal tile renderer, so key off isPyramidal.
            if (image?.isPyramidal == true)
            {
                bool useSlideBase = image.SlideBase != null;
                bool useOpenSlideBase = !useSlideBase && image.OpenSlideBase != null;

                if (useSlideBase)
                {
                    openSlide = false;
                    var sb = image.SlideBase;
                    _slideSource = sb;
                    _slideBase = sb;
                    NormalizeOsmSchemaOrigin(sb, image);
                    var sbResolutions = sb.Schema?.Resolutions;
                    if (sbResolutions != null && sbResolutions.Count > 0)
                        Resolution = sbResolutions[sbResolutions.Count - 1].UnitsPerPixel;
                    if (MacOS) sKSlideRenderer?.SetSource(sb);
                    else slideRenderer?.SetSource(sb);

                    if (image.Type == BioImage.ImageType.well)
                    {
                        RebuildSchemaForWell(image);
                        NormalizeOsmSchemaOrigin(sb, image);
                    }
                }
                else if (useOpenSlideBase)
                {
                    openSlide = true;
                    var sb = image.OpenSlideBase;
                    _openSlideSource = sb;
                    _openSlideBase = sb;
                    var sbResolutions = sb.Schema?.Resolutions;
                    if (sbResolutions != null && sbResolutions.Count > 0)
                        Resolution = sbResolutions[sbResolutions.Count - 1].UnitsPerPixel;

                    if (MacOS) sKSlideRenderer?.SetSource(sb);
                    else slideRenderer?.SetSource(sb);
                    
                    if (image.Type == BioImage.ImageType.well)
                    {
                        RebuildSchemaForWell(image);
                    }
                }
                else
                {
                }
            }

            // Do not force a thumbnail-like pyramid level here. GoToImage handles
            // the visible zoom for pyramidal images; non-pyramidal images still
            // use the legacy initial resolution path.
            if (image?.isPyramidal == false)
                Resolution = PickInitialResolution(image);
        }

        public void RebuildSchemaForWell(BioImage b)
        {
            if (b.ZarrWellLevels == null || b.ZarrWellLevels.Count == 0)
            {
                return;
            }
            int fi = Math.Clamp(b.Level, 0, b.ZarrWellLevels.Count - 1);
            var fieldLevels = b.ZarrWellLevels[fi];
            if (fieldLevels == null || fieldLevels.Count == 0)
            {
                // Requested field not yet loaded — fall back to first non-null field
                // so the schema matches what TryReadRegionAsync will actually serve.
                fieldLevels = b.ZarrWellLevels.FirstOrDefault(l => l != null && l.Count > 0);
                if (fieldLevels == null)
                {
                    return;
                }
            }

            int w0 = 1, h0 = 1;
            GetFieldDims(fieldLevels[0], out w0, out h0);

            var newSchema = new BruTile.TileSchema
            {
                YAxis = BruTile.YAxis.OSM,
                Format = "jpg",
                Extent = new BruTile.Extent(0, -h0, w0, 0),
                OriginX = 0,
                OriginY = 0,
            };

            for (int lev = 0; lev < fieldLevels.Count; lev++)
            {
                GetFieldDims(fieldLevels[lev], out int wL, out int hL);
                double downsample = w0 > 0 ? (double)w0 / Math.Max(1, wL) : Math.Pow(2, lev);
                newSchema.Resolutions[lev] = new BruTile.Resolution(lev, downsample, 256, 256);
            }

            var slideBase = SelectedImage?.OpenSlideBase;
            if (slideBase == null)
            {
                return;
            }
            //OpenSlideBase op = new OpenSlideBase(SelectedImage.Filename);
            slideBase.Schema = newSchema;
            BioLib.Recorder.Record(BioLib.Recorder.GetCurrentMethodInfo(), false, b?.file ?? string.Empty, b?.Level ?? 0);
        }

        private static void GetFieldDims(ResolutionLevelNode node, out int w, out int h)
        {
            w = 1; h = 1;
            var axes = node.EffectiveAxes;
            var shape = node.Shape;
            for (int i = 0; i < axes.Length; i++)
            {
                switch (axes[i].Name.ToLowerInvariant())
                {
                    case "x": w = (int)shape[i]; break;
                    case "y": h = (int)shape[i]; break;
                }
            }
        }

        #endregion

    }

    internal static class Gray16TileConverter
    {
        /// <summary>
        /// Converts a packed little-endian Zarr region to a full BGRA tile,
        /// leaving pixels outside the region transparent.
        /// </summary>
        internal static byte[] ToBgra(byte[] raw, int width, int height,
            int tileWidth, int tileHeight, int min, int max)
        {
            if (width <= 0 || height <= 0 || width > tileWidth || height > tileHeight)
                throw new ArgumentOutOfRangeException(nameof(width), "The region must fit inside the tile.");
            if (raw == null || raw.Length != checked(width * height * 2))
                throw new ArgumentException("The pixel buffer must match the region dimensions.", nameof(raw));
            if (max <= min)
                throw new ArgumentOutOfRangeException(nameof(max), "The display maximum must exceed the minimum.");

            byte[] bgra = new byte[checked(tileWidth * tileHeight * 4)];
            float scale = 255f / (max - min);
            for (int row = 0; row < height; row++)
            {
                int srcRow = row * width * 2;
                int dstRow = row * tileWidth * 4;
                for (int col = 0; col < width; col++)
                {
                    int source = srcRow + col * 2;
                    ushort value = (ushort)(raw[source] | (raw[source + 1] << 8));
                    byte gray = (byte)Math.Clamp((value - min) * scale, 0f, 255f);
                    int destination = dstRow + col * 4;
                    bgra[destination] = gray;
                    bgra[destination + 1] = gray;
                    bgra[destination + 2] = gray;
                    bgra[destination + 3] = 255;
                }
            }
            return bgra;
        }
    }
}
