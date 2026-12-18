using AForge;
using Bio;
using Gtk;
using omero.gateway;
using Pango;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ZarrNET.Core.OmeZarr.Metadata;
using OmeZarrReader = ZarrNET.Core.OmeZarrReader;

namespace BioGTK
{
    
    public class TabsView : Window
    {
        #region Properties
        private Builder _builder;
        private List<ImageView> viewers = new List<ImageView>();
        private const int MaxRecentImages = 10;
        private readonly List<string> recentImages = new List<string>();
        private readonly Menu recentImagesMenu = new Menu();
        private MenuItem openRecentMenu;
        private MenuItem clearRecentImagesMenu;
        private static readonly string RecentImagesPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BioGTK", "recent-images.json");
        private static string Q(string s)
        {
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
        private static string Bool(bool value)
        {
            return value.ToString().ToLowerInvariant();
        }
        private static string StrArray(string[] values)
        {
            return "new string[] { " + string.Join(", ", values.Select(Q)) + " }";
        }
        public ImageView GetViewer(int i)
        {
            return viewers[i];
        }
        public ImageView? GetViewer(string name)
        {
            for (int v = 0; v < viewers.Count; v++)
            {
                for (int i = 0; i < viewers[v].Images.Count; i++)
                {
                    if (viewers[v].Images[i].Filename == name)
                        return viewers[v];
                }
            }
            return null;
        }
        public int GetViewerCount()
        {
            return viewers.Count;
        }
        internal void RefreshDirtyLabels()
        {
            for (int i = 0; i < Math.Min(viewers.Count, tabsView.NPages); i++)
                if (tabsView.GetTabLabel(tabsView.GetNthPage(i)) is Label label)
                    label.Text = string.Join(", ", viewers[i].Images.Select(WorkspaceRecovery.Decorate));
        }
        internal async Task<BioImage> OpenWorkspaceImageAsync(string source, int series, ImageView group = null, string displayName = null)
        {
            BioImage existing = null;
            await InvokeOnGtkThreadAsync(() =>
            {
                existing = ImageView.GetOpenViewers().SelectMany(v => v.Images).FirstOrDefault(image =>
                    string.Equals(image.SourceFile, source, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && image.series == series);
                if (existing != null && DocumentChanges.IsDirty(existing))
                    throw new InvalidOperationException("This image is already open with unsaved changes; its current work was kept.");
            }).ConfigureAwait(false);
            if (existing != null) return existing;
            var image = await (CziSeries.IsCzi(source)
                ? CziSeries.OpenImageAsync(source, series)
                : BioImage.OpenFile(source, series, false, false, false, 0, 0, 800, 600)).ConfigureAwait(false)
                ?? throw new IOException("The image reader returned no image.");
            try
            {
                await InvokeOnGtkThreadAsync(() =>
                {
                    if (!string.IsNullOrWhiteSpace(displayName))
                    {
                        string name = viewers.Any(v => v.Images.Any(other => other.Filename == displayName))
                            ? Images.GetImageName(displayName) : displayName;
                        image.Rename(name);
                    }
                    if (group == null) AddTab(image, source, retryOnGtkThread: false);
                    else { Images.AddImage(image); group.AddImage(image); }
                }).ConfigureAwait(false);
                return image;
            }
            catch { image.Dispose(); throw; }
        }
        public void RemoveViewer(ImageView v)
        {
            viewers.Remove(v);
            if (ReferenceEquals(v.OwnerTabs, this))
                v.OwnerTabs = null;
            if (ReferenceEquals(App.viewer, v))
                App.viewer = viewers.Count > 0 ? viewers[viewers.Count - 1] : null;
        }
        public void AddViewer(ImageView v)
        {
            viewers.Add(v);
            v.OwnerTabs = this;
        }

        private static string GetSeriesDisplayName(string file, int series, int seriesCount)
        {
            file = file.TrimEnd('/', '\\');
            if (seriesCount <= 1)
                return System.IO.Path.GetFileName(file);

            string baseName = System.IO.Path.GetFileNameWithoutExtension(file);
            string ext = System.IO.Path.GetExtension(file);
            if (string.IsNullOrWhiteSpace(ext))
                ext = string.Empty;
            return $"{baseName}_s{series}{ext}";
        }
        private static bool IsRemoteZarrSource(BioImage image)
        {
            if (image == null || !image.IsZarrSource)
                return false;

            string source = image.SourceFile;
            return !string.IsNullOrWhiteSpace(source) &&
                (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 source.StartsWith("s3://", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsZarrLikeSource(string file)
        {
            if (string.IsNullOrWhiteSpace(file))
                return false;

            return file.Contains(".zarr", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                file.StartsWith("s3://", StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureLargeZarrUsesPyramidalViewer(BioImage image)
        {
            if (image == null || !image.IsZarrSource || image.Resolutions.Count == 0)
                return;

            image.PyramidNativeLevelCount = image.Resolutions.Count;
            if (image.Resolutions.Count > 1)
                return;

            const int largeImageDimension = 2048;
            const int pyramidTargetDimension = 1024;
            Resolution baseResolution = image.Resolutions[0];
            if (baseResolution.SizeX <= largeImageDimension &&
                baseResolution.SizeY <= largeImageDimension)
            {
                return;
            }

            Resolution previous = baseResolution;
            int width = baseResolution.SizeX;
            int height = baseResolution.SizeY;
            while (width > pyramidTargetDimension || height > pyramidTargetDimension)
            {
                width = Math.Max(1, (width + 1) / 2);
                height = Math.Max(1, (height + 1) / 2);
                previous = new Resolution(
                    width,
                    height,
                    previous.PixelFormat,
                    previous.PhysicalSizeX * 2,
                    previous.PhysicalSizeY * 2,
                    previous.PhysicalSizeZ,
                    previous.StageSizeX,
                    previous.StageSizeY,
                    previous.StageSizeZ);
                image.Resolutions.Add(previous);
            }

            // OpenURL creates SlideBase before returning. Rebuild it so its tile
            // schema includes the synthetic levels that were added above.
            var slideImage = new SlideImage { BioImage = image };
            image.SlideBase = new SlideBase(image, slideImage);
        }

        private static async Task ApplyRemoteZarrDefaultCoordinateAsync(BioImage image, string source)
        {
            if (image == null || string.IsNullOrWhiteSpace(source))
                return;
            if (!source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !source.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                string metadataRoot = ZarrSource.Resolve(source);
                if (metadataRoot.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
                {
                    metadataRoot = "https://uk1s3.embassy.ebi.ac.uk/" +
                        metadataRoot.Substring("s3://".Length).TrimStart('/');
                }

                using var http = new System.Net.Http.HttpClient();
                string json = await http.GetStringAsync(metadataRoot.TrimEnd('/') + "/zarr.json")
                    .ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);

                JsonElement root = document.RootElement;
                JsonElement omero = default;
                bool foundOmero = false;
                if (root.TryGetProperty("attributes", out JsonElement attributes))
                {
                    if (attributes.TryGetProperty("ome", out JsonElement ome) &&
                        ome.TryGetProperty("omero", out omero))
                    {
                        foundOmero = true;
                    }
                    else if (attributes.TryGetProperty("omero", out omero))
                    {
                        foundOmero = true;
                    }
                }
                if (!foundOmero && root.TryGetProperty("omero", out omero))
                    foundOmero = true;
                if (!foundOmero || !omero.TryGetProperty("rdefs", out JsonElement rdefs))
                    return;

                int defaultZ = image.Coordinate.Z;
                int defaultT = image.Coordinate.T;
                if (rdefs.TryGetProperty("defaultZ", out JsonElement zValue) && zValue.TryGetInt32(out int z))
                    defaultZ = z;
                if (rdefs.TryGetProperty("defaultT", out JsonElement tValue) && tValue.TryGetInt32(out int t))
                    defaultT = t;

                defaultZ = Math.Clamp(defaultZ, 0, Math.Max(0, image.SizeZ - 1));
                defaultT = Math.Clamp(defaultT, 0, Math.Max(0, image.SizeT - 1));
                image.Coordinate = new ZCT(defaultZ, image.Coordinate.C, defaultT);
            }
            catch (Exception ex) when (
                ex is System.Net.Http.HttpRequestException ||
                ex is TaskCanceledException ||
                ex is JsonException)
            {
                Console.WriteLine("Could not read the OME-Zarr default coordinate: " + ex.Message);
            }
        }

        private async Task<BioImage?> OpenSeriesAsTabAsync(
            string file,
            int series,
            int seriesCount,
            bool tab,
            bool tile,
            int tileX,
            int tileY,
            int tileSizeX,
            int tileSizeY,
            bool addToRegistry = true)
        {
            file = ZarrSource.Resolve(file);
            BioImage im = await BioImage.OpenFile(file, series, tab, false, tile, tileX, tileY, tileSizeX, tileSizeY);
            if (im == null)
                return null;

            if (seriesCount > 1)
                im.Rename(GetSeriesDisplayName(file, series, seriesCount));

            if (addToRegistry)
                Images.AddImage(im);

            AddTab(im, file);
            return im;
        }

        private async Task<BioImage?> OpenSeriesAsViewAsync(
            string file,
            int series,
            int seriesCount)
        {
            file = ZarrSource.Resolve(file);
            BioImage im = await BioImage.OpenFile(file, series, false, false, false, 0, 0, 0, 0);
            if (im == null)
                return null;

            ShowImageView(im, file, series, seriesCount);
            return im;
        }

        private static async Task<List<BioImage>> OpenZarrImagesAsync(string source)
        {
            using var reader = await OmeZarrReader.OpenAsync(source);
            IEnumerable<string> imageSources = new[] { source };
            if (reader.RootNodeType == OmeAttributesParser.OmeNodeType.Scene)
            {
                var paths = reader.AsScene().ImagePaths;
                if (paths.Count == 0)
                    throw new InvalidDataException("The OME-Zarr scene does not reference any images.");

                // Give each image its own source so subsequent tile and metadata reads
                // go directly to that child, including when the view reopens its reader.
                string prefix = source.TrimEnd('/', '\\') + "/";
                imageSources = paths.Select(path => prefix + path);
            }

            var images = new List<BioImage>();
            try
            {
                foreach (string imageSource in imageSources)
                {
                    BioImage image = await BioImage.OpenFile(imageSource, 0, false, false, false, 0, 0, 0, 0);
                    if (image == null)
                        throw new InvalidDataException($"Could not open OME-Zarr image '{imageSource}'.");

                    images.Add(image);
                    EnsureLargeZarrUsesPyramidalViewer(image);
                    await ApplyRemoteZarrDefaultCoordinateAsync(image, imageSource);
                }
                return images;
            }
            catch
            {
                foreach (BioImage image in images)
                    image.Dispose();
                throw;
            }
        }

        private async Task<List<BioImage>> CollectPyramidRootsAsync(string file, bool openAllSeries)
        {
            file = ZarrSource.Resolve(file);
            if (IsZarrLikeSource(file))
                return await OpenZarrImagesAsync(file);
            if (CziSeries.IsCzi(file))
                return await CziSeries.OpenAsync(file, openAllSeries);

            // The normal Open commands should display the selected image as soon as its
            // first (root) series is ready.  Bio-Formats exposes a pyramid's native
            // resolutions through that root series, so probing and decoding every series
            // first is both redundant and extremely expensive for whole-slide images.
            // It also forced ordinary TIFF stacks through Bio-Formats merely to ask for a
            // series count.  Keep the old multi-series behavior only for the explicit
            // Open Series commands.
            if (!openAllSeries)
            {
                BioImage? image = await BioImage.OpenFile(file, 0, false, false, false, 0, 0, 0, 0);
                return image == null
                    ? new List<BioImage>()
                    : new List<BioImage> { image };
            }

            int seriesCount = 1;
            try
            {
                seriesCount = Math.Max(1, BioImage.GetSeriesCount(file));
            }
            catch
            {
                seriesCount = 1;
            }

            List<BioImage?> seriesImages = new List<BioImage?>(seriesCount);
            for (int series = 0; series < seriesCount; series++)
            {
                BioImage? im = await BioImage.OpenFile(file, series, false, false, false, 0, 0, 0, 0);
                seriesImages.Add(im);
            }

            List<BioImage> roots = new List<BioImage>();
            for (int series = 0; series < seriesImages.Count; series++)
            {
                BioImage? cur = seriesImages[series];
                BioImage? prev = series > 0 ? seriesImages[series - 1] : null;
                if (series > 0 && IsContinuationSeries(prev, cur))
                {
                    cur?.Dispose();
                    continue;
                }

                if (cur != null)
                    roots.Add(cur);
            }

            return roots;
        }

        private static bool IsContinuationSeries(BioImage? prev, BioImage? cur)
        {
            if (prev == null || cur == null)
                return false;
            if (prev.Resolutions.Count == 0 || cur.Resolutions.Count == 0)
                return false;

            Resolution pr = prev.Resolutions[0];
            Resolution cr = cur.Resolutions[0];
            return pr.SizeX > cr.SizeX &&
                   pr.SizeY > cr.SizeY &&
                   pr.PixelFormat == cr.PixelFormat;
        }

        private void ShowImageView(BioImage im, string file, int series, int seriesCount, bool addToRegistry = false)
        {
            file = ZarrSource.Resolve(file);
            if (seriesCount > 1)
                im.Rename(GetSeriesDisplayName(file, series, seriesCount));

            if (addToRegistry)
                Images.AddImage(im);
            TryLoadZarrROIs(im);
            ImageView view = ImageView.Create(im);
            view.RefreshZarrLabelOverlays(im, im.IsZarrSource ? im.SourceFile : file);
            if (!viewers.Contains(view))
                AddViewer(view);

            Label dummy = new Gtk.Label(im.Filename);
            dummy.Text = im.Filename;
            dummy.UseMarkup = false;
            dummy.Visible = false;
            Label l = new Gtk.Label(im.Filename);
            l.Text = im.Filename;
            l.UseMarkup = false;
            tabsView.AppendPage(dummy, l);
            view.Present();
            RememberRecentImage(file);
        }

        private async Task OpenPyramidRootsAsViewsAsync(string file, bool addToRegistry = false, bool openAllSeries = false)
        {
            file = ZarrSource.Resolve(file);
            List<BioImage> roots = await CollectPyramidRootsInBackgroundAsync(file, openAllSeries);
            for (int series = 0; series < roots.Count; series++)
            {
                ShowImageView(roots[series], file, series, roots.Count, addToRegistry);
            }
        }

        internal async Task<bool> OpenPyramidRootsAsTabsAsync(string file, bool openAllSeries = false)
        {
            file = ZarrSource.Resolve(file);
            List<BioImage> roots = await CollectPyramidRootsInBackgroundAsync(file, openAllSeries);
            if (roots.Count == 0)
                return false;

            await InvokeOnGtkThreadAsync(() =>
            {
                for (int series = 0; series < roots.Count; series++)
                {
                    BioImage im = roots[series];
                    if (roots.Count > 1)
                        im.Rename(GetSeriesDisplayName(file, series, roots.Count));
                    Images.AddImage(im);
                    AddTab(im, file, retryOnGtkThread: false);
                }
            });
            return true;
        }

        internal static Task InvokeOnGtkThreadAsync(System.Action action)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Gtk.Application.Invoke((_, _) =>
            {
                try
                {
                    action();
                    completed.SetResult();
                }
                catch (Exception ex)
                {
                    completed.SetException(ex);
                }
            });
            return completed.Task;
        }

        private Task<List<BioImage>> CollectPyramidRootsInBackgroundAsync(string file, bool openAllSeries)
        {
            return Task.Run(async () => await CollectPyramidRootsAsync(file, openAllSeries));
        }

#pragma warning disable 649
        [Builder.Object]
        public MenuBar ImageJMenu;
        [Builder.Object]
        private MenuItem recentMenu;
        [Builder.Object]
        private MenuItem commandsMenu;
        [Builder.Object]
        private MenuItem runMenu;
        [Builder.Object]
        private MenuItem searchMenu;
        [Builder.Object]
        private MenuItem updateMenu;
        [Builder.Object]
        private MenuItem renameMenu;
        [Builder.Object]
        public MenuBar MainMenu;
        [Builder.Object]
        private MenuItem openURLMenu;
        [Builder.Object]
        private MenuItem openImagesMenu;
        [Builder.Object]
        private MenuItem openOMEImagesMenu;
        [Builder.Object]
        private MenuItem openOMESeriesMenu;
        [Builder.Object]
        private MenuItem openSeriesMenu;
        [Builder.Object]
        private MenuItem openZarr;
        [Builder.Object]
        private MenuItem openQuPathProject;
        [Builder.Object]
        private MenuItem openInQuPath;
        [Builder.Object]
        private MenuItem addImagesToTabMenu;
        [Builder.Object]
        private MenuItem saveNumPyBut;
        [Builder.Object]
        private MenuItem addOMEImagesToTab;
        [Builder.Object]
        private MenuItem saveSelectedTiff;
        [Builder.Object]
        private MenuItem saveSelectedOME;
        [Builder.Object]
        private MenuItem saveTabOME;
        [Builder.Object]
        private MenuItem saveTabTiffMenu;
        [Builder.Object]
        private MenuItem saveSeriesMenu;
        [Builder.Object]
        private MenuItem savePyramidalMenu;
        [Builder.Object]
        private MenuItem saveZarr;
        [Builder.Object]
        private MenuItem exportAcquisitionMetadata;
        [Builder.Object]
        private MenuItem saveQuPathProject;
        [Builder.Object]
        private MenuItem imagesToStack;
        [Builder.Object]
        private MenuItem uploadImageMenu;

        [Builder.Object]
        private Gtk.CheckMenuItem rgbMenu;
        [Builder.Object]
        private Gtk.CheckMenuItem filteredMenu;
        [Builder.Object]
        private Gtk.CheckMenuItem rawMenu;
        [Builder.Object]
        private Gtk.CheckMenuItem emissionMenu;

        [Builder.Object]
        private MenuItem toolsMenu;
        [Builder.Object]
        private MenuItem setToolMenu;
        [Builder.Object]
        private MenuItem runSAMMenu;
        [Builder.Object]
        private MenuItem plateToolMenu;

        [Builder.Object]
        private MenuItem roiManagerMenu;
        [Builder.Object]
        private MenuItem exportROIsToCSVMenu;
        [Builder.Object]
        private MenuItem importROIsFromCSVMenu;
        [Builder.Object]
        private MenuItem exportROIsOfFolderOfImagesMenu;
        [Builder.Object]
        private MenuItem importROIsFromImageJMenu;
        [Builder.Object]
        private MenuItem exportROIsFromImageJMenu;
        [Builder.Object]
        private MenuItem importROIQuPath;
        [Builder.Object]
        private MenuItem exportROIQuPath;
        [Builder.Object]
        private MenuItem importPointsNapari;
        [Builder.Object]
        private MenuItem importShapesNapari;
        [Builder.Object]
        private MenuItem exportROINapari;


        [Builder.Object]
        private MenuItem autoThresholdAllMenu;
        [Builder.Object]
        private MenuItem channelsToolMenu;
        [Builder.Object]
        private MenuItem switchRedBlueMenu;

        [Builder.Object]
        private MenuItem rotateFlipMenu;
        [Builder.Object]
        private MenuItem stackToolMenu;
        [Builder.Object]
        private MenuItem focusMenu;
        [Builder.Object]
        private MenuItem extractRegionMenu;

        [Builder.Object]
        private MenuItem to8BitMenu;
        [Builder.Object]
        private MenuItem to16BitMenu;
        [Builder.Object]
        private MenuItem to24BitMenu;
        [Builder.Object]
        private MenuItem to32BitMenu;
        [Builder.Object]
        private MenuItem to48BitMenu;
        [Builder.Object]
        private MenuItem toFloatMenu;
        [Builder.Object]
        private MenuItem toShortMenu;

        [Builder.Object]
        private MenuItem filtersMenu;

        [Builder.Object]
        private MenuItem functionsToolMenu;
        [Builder.Object]
        private MenuItem consoleMenu;
        [Builder.Object]
        private MenuItem scriptRunnerMenu;
        [Builder.Object]
        private MenuItem scriptRecorderMenu;

        [Builder.Object]
        private MenuItem aboutMenu;

        [Builder.Object]
        private Notebook tabsView;

        [Builder.Object]
        private Menu contextMenu;
        [Builder.Object]
        private MenuItem tabClose;
        [Builder.Object]
        private MenuItem tabDuplicate;
        [Builder.Object]
        private MenuItem runMicroSAMMenu;
        [Builder.Object]
        private MenuItem omeroMenu;
        [Builder.Object]
        private MenuItem AIMenu;

#pragma warning restore 649

        #endregion

        #region Constructors / Destructors

        /// It creates a new instance of the TabsView class, which is a class that inherits from
        /// Gtk.Window
        /// 
        /// @return A new instance of the TabsView class.
        public static TabsView Create()
        {
            using var gladeStream = new FileStream(System.IO.Path.GetDirectoryName(Environment.ProcessPath) + "/" + "Glade/TabsView.glade", FileMode.Open, FileAccess.Read, FileShare.Read);
            Builder builder = new Builder(gladeStream);
            return new TabsView(builder, builder.GetObject("TabsView").Handle);
        }
        Menu recent = new Menu();
        /* Setting up the UI. */
        protected TabsView(Builder builder, IntPtr handle) : base(handle)
        {
            _builder = builder;
            App.tabsView = this;
            builder.Autoconnect(this);
            AnnotationHistoryUi.AddMenu(MainMenu);
            WorkspaceRecovery.AddMenu(MainMenu, this);
            SettingsDialog.AddMenuItem(MainMenu, this);
            KeyPressEvent += (_, args) => AnnotationHistoryUi.HandleShortcut(this, args);
            InitializeOpenRecentMenu();
            filteredMenu.Active = true;
            SetupHandlers();
            progress = Progress.Create("Progress", "", "");
            Function.InitializeMainMenu();
            filechooser =
        new Gtk.FileChooserDialog("Choose file to open",
            this,
            FileChooserAction.Open,
            "Cancel", ResponseType.Cancel,
            "OK", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            Menu m = new Menu();
            foreach (RotateFlipType flip in (RotateFlipType[])Enum.GetValues(typeof(RotateFlipType)))
            {
                MenuItem mi = new MenuItem(flip.ToString());
                mi.ButtonPressEvent += RotateFlip_ButtonPressEvent;
                m.Append(mi);
            }
            rotateFlipMenu.Submenu = m;
            rotateFlipMenu.ShowAll();
            InitializeCommandsMenu();
            recentMenu.Submenu = recent;

            App.ApplyStyles(this);
            Menu rm = new Menu();
            foreach(Scripting.Script s in Scripting.scripts.Values)
            {
                MenuItem mi = new MenuItem(s.name);
                mi.ButtonPressEvent += Mi_ButtonPressEvent;
                rm.Append(mi);
            }
            //runMenu.ShowAll();
            Plugins.Initialize();
            ML.ML.Initialize();
            ML.PixelClassifierMenu.AddTo(runMenu, this);
            ML.TiledOnnxMenu.AddTo(runMenu, this);
            RecordingMenu.AddTo(runMenu, this, "Recordings", App.Automation.Recordings.GetNames, App.Automation.RunSavedRecordingAsync);
            RecordingMenu.AddGuiTo(runMenu, this);
            AIMenu.ShowAll();
            App.MoveToMain(this);
        }

        private void InitializeCommandsMenu()
        {
            Menu commandMenu = new Menu();
            var commandGroups = Fiji.Macro.Commands.Values
                .Where(command => !string.IsNullOrWhiteSpace(command.Name))
                .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
                .GroupBy(command =>
                {
                    char first = char.ToUpperInvariant(command.Name[0]);
                    return first >= 'A' && first <= 'Z' ? first.ToString() : "#";
                })
                .OrderBy(group => group.Key == "#" ? "0" : group.Key);

            foreach (var group in commandGroups)
            {
                Menu categoryMenu = new Menu();
                foreach (Fiji.Macro.Command command in group)
                {
                    MenuItem commandItem = new MenuItem(command.Name);
                    commandItem.Activated += CommandMenuItem_Activated;
                    categoryMenu.Append(commandItem);
                }

                MenuItem categoryItem = new MenuItem(group.Key);
                categoryItem.Submenu = categoryMenu;
                commandMenu.Append(categoryItem);
            }

            commandsMenu.Submenu = commandMenu;
            commandsMenu.ShowAll();
        }
        /*
        public PointD GetTextSize(string s, string font, int size)
        {
            // Get the Pango context from the window
            SKCanvas context = CreatePangoContext();

            // Create a Pango layout for measuring text
            Pango.Layout layout = new Pango.Layout(context);
            layout.FontDescription = FontDescription.FromString(font + " " + size);
            layout.SetText(s);
            // Get pixel size
            layout.GetPixelSize(out int width, out int height);
            return new PointD(width, height);
        }
        */

        /// <summary>Reloads the optional external Fiji or ImageJ executable from Settings.txt.</summary>
        public static bool SetImageJPath()
        {
            return App.SetFijiOrImageJPath();
        }
        private void Mi_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            MenuItem m = (MenuItem)o;
            Scripting.RunByName(m.Label);
            bool con = false;
            foreach (MenuItem item in recent.Children)
            {
                if (item.Label == m.Label)
                    con = true;
            }
            if (!con)
                recent.Append(m);
            recentMenu.ShowAll();
        }

        private void CommandMenuItem_Activated(object o, EventArgs args)
        {
            if (o is not MenuItem item)
                return;

            string commandName = item.Label;
            BioImage sourceImage = ImageView.SelectedImage;
            // Let GTK dismiss the menu and release its grab before opening any dialog.
            GLib.Idle.Add(() =>
            {
                _ = RunActivatedImageJCommandAsync(commandName, sourceImage);
                return false;
            });
        }

        private async Task RunActivatedImageJCommandAsync(string commandName, BioImage sourceImage)
        {
            try
            {
                if (sourceImage == null)
                    throw new InvalidOperationException("Open or select an image before running an ImageJ command.");
                if (DocumentChanges.IsSaving(sourceImage))
                    throw new InvalidOperationException("Wait for the image to finish saving, then try the command again.");

                string log = $"Running ImageJ command '{commandName}' on '{sourceImage.Filename}'.";
                AppLog.Append(log);
                Console.WriteLine(log);
                await RunCommandMenuItemAsync(commandName, sourceImage);
            }
            catch (Exception ex)
            {
                string log = $"ImageJ command '{commandName}' failed: {ex}";
                AppLog.Append(log);
                Console.Error.WriteLine(log);
                string errorMessage = $"Command \"{commandName}\" failed.\n\n{ex.GetBaseException().Message}";
                Gtk.Application.Invoke(delegate
                {
                    var dialog = new MessageDialog(this, DialogFlags.Modal,
                        MessageType.Error, ButtonsType.Ok, "{0}", errorMessage);
                    try
                    {
                        dialog.Title = "ImageJ Command Failed";
                        dialog.Run();
                    }
                    finally
                    {
                        dialog.Destroy();
                    }
                });
            }
        }

        private async Task RunCommandMenuItemAsync(string commandName, BioImage sourceImage)
        {
            App.tools?.FinishAnnotationGesture();
            using var commandLock = AnnotationHistory.For(sourceImage).LockCommand();
            BioImage bm;
            string command = $"run({Q(commandName)});";
            if (sourceImage.isPyramidal)
            {
                ResponseType scope = RunCommandDialog(YesNoDialog.Create("Run on all pyramidal levels?"));
                if (scope == ResponseType.Yes)
                {
                    int progressId = StartProgress("Run Command", "Running " + commandName + " on all pyramid levels.");
                    try
                    {
                        bm = await ImageJCommands.RunAsync(sourceImage, command, BioConsole.headless, BioConsole.onTab,
                            BioConsole.useBioformats, BioConsole.resultInNewTab);
                    }
                    finally
                    {
                        StopProgress(progressId);
                    }
                }
                else if (scope == ResponseType.No)
                {
                    var picker = ComboPicker.Create("Select a pyramid level", sourceImage.Resolutions.Select(l => l.ToString()).ToArray());
                    int level;
                    try
                    {
                        picker.TransientFor = this;
                        if (picker.Run() != (int)ResponseType.Ok)
                            return;
                        level = picker.SelectedIndex;
                    }
                    finally
                    {
                        picker.Destroy();
                    }
                    bool currentViewOnly = false;
                    if (IsRemoteZarrSource(sourceImage))
                    {
                        ResponseType region = RunCommandDialog(YesNoDialog.Create("Use only the current visible region for speed?"));
                        if (region != ResponseType.Yes && region != ResponseType.No)
                            return;
                        currentViewOnly = region == ResponseType.Yes;
                    }

                    string scopeText = currentViewOnly ? $"the visible region of pyramid level {level + 1}" : $"pyramid level {level + 1}";
                    int progressId = StartProgress("Run Command", $"Running {commandName} on {scopeText}.");
                    try
                    {
                        bm = await ImageJCommands.RunPyramidLevelAsync(sourceImage, command, level, BioConsole.headless,
                            BioConsole.onTab, BioConsole.useBioformats, BioConsole.resultInNewTab, currentViewOnly);
                    }
                    finally
                    {
                        StopProgress(progressId);
                    }
                }
                else
                    return;
            }
            else
            {
                if (commandName == "Sharpen" && sourceImage.Buffers.Count > 1 && !BioConsole.headless)
                {
                    // ImageJ's Sharpen filter asks about stack scope. Show the choice
                    // in the app so GTK keeps ownership of the modal window.
                    using var stackScope = new MessageDialog(this, DialogFlags.Modal, MessageType.Question,
                        ButtonsType.None, "Sharpen all {0} planes in this stack?", sourceImage.Buffers.Count);
                    stackScope.Title = "Sharpen Stack";
                    stackScope.AddButton("Cancel", ResponseType.Cancel);
                    stackScope.AddButton("Current Plane", ResponseType.No);
                    stackScope.AddButton("All Planes", ResponseType.Yes);
                    ResponseType response;
                    try { response = (ResponseType)stackScope.Run(); }
                    finally { stackScope.Destroy(); }
                    if (response != ResponseType.Yes && response != ResponseType.No)
                        return;
                    var position = sourceImage.Coordinate;
                    command = response == ResponseType.Yes
                        ? "run(\"Sharpen\", \"stack\");"
                        : $"Stack.setPosition({position.C + 1}, {position.Z + 1}, {position.T + 1}); run(\"Sharpen\", \"slice\");";
                }
                bm = await ImageJCommands.RunAsync(sourceImage, command, BioConsole.headless, BioConsole.onTab,
                    BioConsole.useBioformats, BioConsole.resultInNewTab);
            }

            Console.WriteLine($"ImageJ command '{commandName}' finished processing. Displaying result.");
            await PresentCommandResultAsync(sourceImage, bm, commandName);
            await InvokeOnGtkThreadAsync(() => AddToRecent(commandName));
            AppLog.Append($"Displayed result for ImageJ command '{commandName}'.");
        }

        private ResponseType RunCommandDialog(Dialog dialog)
        {
            try
            {
                dialog.TransientFor = this;
                return (ResponseType)dialog.Run();
            }
            finally
            {
                dialog.Destroy();
            }
        }

        internal async Task PresentCommandResultAsync(BioImage sourceImage, BioImage resultImage, string description = "ImageJ command", bool preserveAnnotations = true)
        {
            if (resultImage == null)
                throw new InvalidOperationException("ImageJ completed without producing an image result.");

            ImageView? viewer = null;
            Task labels = Task.CompletedTask;
            await InvokeOnGtkThreadAsync(() =>
            {
                viewer = viewers.FirstOrDefault(candidate => candidate.Images.Contains(sourceImage)) ?? App.viewer;
                labels = viewer?.EnsureZarrLabelOverlaysAsync(sourceImage) ?? Task.CompletedTask;
            }).ConfigureAwait(false);
            await labels.ConfigureAwait(false);
            await InvokeOnGtkThreadAsync(() =>
            {
                if (preserveAnnotations)
                    PreserveSourceAnnotations(sourceImage, resultImage,
                        labelOverlays: viewer?.GetZarrLabelOverlaysForImage(sourceImage));
                if (!ReferenceEquals(sourceImage, resultImage))
                {
                    if (viewers.Any(candidate => candidate.Images.Any(other => !ReferenceEquals(other, resultImage) &&
                        string.Equals(other.Filename, resultImage.Filename, StringComparison.OrdinalIgnoreCase))))
                        resultImage.Rename(Images.GetImageName(resultImage.Filename));
                    WorkspaceRecovery.MarkGenerated(resultImage);
                }
                AddTab(resultImage, sourcePath: null, retryOnGtkThread: false);
                var resultViewer = viewers.FirstOrDefault(candidate => candidate.Images.Contains(resultImage));
                if (resultViewer == null)
                    throw new InvalidOperationException("ImageJ finished, but its result could not be displayed.");
                if (viewer != null && viewers.Contains(viewer) && viewer.Images.Contains(sourceImage) &&
                    !ReferenceEquals(sourceImage, resultImage))
                {
                    AnnotationHistory.RecordCommand(sourceImage, resultImage,
                        new CommandResultEdit(this, viewer, resultViewer, sourceImage, resultImage, description));
                }
                Present();
                SelectAutomationViewer(resultViewer);
            }).ConfigureAwait(false);
        }

        private sealed class CommandResultEdit(TabsView tabs, ImageView sourceViewer, ImageView resultViewer,
            BioImage source, BioImage result, string description) : AnnotationHistory.IEdit
        {
            private bool attached = true;
            IReadOnlyList<BioImage> AnnotationHistory.IEdit.Images => [result];
            public DocumentChange ChangeKind => DocumentChange.All;
            public string Description => description;
            public bool Undo()
            {
                int index = tabs.viewers.IndexOf(resultViewer);
                if (index < 0 || !tabs.viewers.Contains(sourceViewer) || !sourceViewer.Images.Contains(source))
                    return false;
                tabs.RemoveViewer(resultViewer);
                tabs.tabsView.RemovePage(index);
                resultViewer.Hide();
                Images.images.Remove(result);
                attached = false;
                tabs.PresentViewer(sourceViewer);
                sourceViewer.GoToImage(sourceViewer.Images.IndexOf(source));
                App.nodeView?.UpdateItems();
                return true;
            }
            public bool Redo()
            {
                if (!tabs.viewers.Contains(sourceViewer) || !sourceViewer.Images.Contains(source))
                    return false;
                tabs.AddViewer(resultViewer);
                Images.AddImage(result);
                tabs.tabsView.AppendPage(new Label(result.SourceFile), new Label(result.Filename));
                attached = true;
                resultViewer.ShowAll();
                tabs.tabsView.ShowAll();
                tabs.PresentViewer(resultViewer);
                resultViewer.GoToImage(resultViewer.SelectedIndex);
                App.nodeView?.UpdateItems();
                return true;
            }
            public void Dispose()
            {
                if (attached)
                    return;
                WorkspaceRecovery.Forget(result);
                resultViewer.ReleaseCommandViewer();
                result.Dispose();
            }
        }
        private static void PreserveSourceAnnotations(BioImage source, BioImage target, bool preserveAnnotationPixels = false,
            IEnumerable<ROI>? labelOverlays = null)
        {
            if (source == null || target == null || ReferenceEquals(source, target))
                return;

            if (target.Annotations == null)
                target.Annotations = new List<ROI>();

            var inputGrid = preserveAnnotationPixels ? ViewerSpatialCalibration.ForAnnotationBase(source) : null;
            var outputGrid = preserveAnnotationPixels ? ViewerSpatialCalibration.ForAnnotationBase(target) : null;

            foreach (ROI roi in source.Annotations ?? Enumerable.Empty<ROI>())
            {
                if (roi == null)
                    continue;

                ROI copy = roi.Copy();
                bool supportsPixelMapping = roi.type switch
                {
                    ROI.Type.Point or ROI.Type.Label => roi.GetPointCount() == 1,
                    ROI.Type.Line => roi.GetPointCount() == 2,
                    ROI.Type.Polygon or ROI.Type.Polyline or ROI.Type.Freeform => roi.GetPointCount() > 0,
                    ROI.Type.Rectangle or ROI.Type.Ellipse => true,
                    _ => false
                };
                if (supportsPixelMapping && inputGrid is { } input && outputGrid is { } output &&
                    input.Width == output.Width && input.Height == output.Height)
                {
                    if (roi.type is ROI.Type.Rectangle or ROI.Type.Ellipse)
                    {
                        copy.BoundingBox = output.ToWorld(input.ToPixel(roi.BoundingBox));
                        copy.Validate();
                    }
                    else
                    {
                        copy.Points = roi.Points.Select(point => output.ToWorld(input.ToPixel(point))).ToList();
                    }
                }
                else
                    ScaleAnnotationToTargetVolume(copy, source, target);
                target.Annotations.Add(copy);
            }

            foreach (ROI roi in labelOverlays ?? Enumerable.Empty<ROI>())
            {
                if (roi == null)
                    continue;

                if (!string.IsNullOrWhiteSpace(roi.roiID) &&
                    ContainsLabelOverlay(target, roi))
                    continue;

                ROI copy = roi.Copy();
                ScaleAnnotationToTargetVolume(copy, source, target);
                target.Annotations.Add(copy);
            }
        }

        private static void ScaleAnnotationToTargetVolume(ROI roi, BioImage source, BioImage target)
        {
            if (roi == null || source == null || target == null)
                return;

            // A full-image command preserves pixel geometry. In that common case
            // the ROI already uses the correct stage coordinates and must not be
            // rescaled merely because the rebuilt pyramid's metadata rounded a
            // physical size differently.
            int sourceWidth = source.Resolutions != null && source.Resolutions.Count > 0
                ? source.Resolutions[0].SizeX : source.SizeX;
            int sourceHeight = source.Resolutions != null && source.Resolutions.Count > 0
                ? source.Resolutions[0].SizeY : source.SizeY;
            int targetWidth = target.Resolutions != null && target.Resolutions.Count > 0
                ? target.Resolutions[0].SizeX : target.SizeX;
            int targetHeight = target.Resolutions != null && target.Resolutions.Count > 0
                ? target.Resolutions[0].SizeY : target.SizeY;
            if (sourceWidth == targetWidth && sourceHeight == targetHeight)
                return;

            double sourceW = GetStageWidth(source);
            double sourceH = GetStageHeight(source);
            double targetW = GetStageWidth(target);
            double targetH = GetStageHeight(target);

            if (sourceW <= 0 || sourceH <= 0 || targetW <= 0 || targetH <= 0)
                return;

            double scaleX = targetW / sourceW;
            double scaleY = targetH / sourceH;
            if (Math.Abs(scaleX - 1.0) < 0.000001 && Math.Abs(scaleY - 1.0) < 0.000001)
                return;

            double MapX(double x) => target.Volume.Location.X + ((x - source.Volume.Location.X) * scaleX);
            double MapY(double y) => target.Volume.Location.Y + ((y - source.Volume.Location.Y) * scaleY);

            roi.BoundingBox = new AForge.RectangleD(
                MapX(roi.BoundingBox.X),
                MapY(roi.BoundingBox.Y),
                roi.BoundingBox.W * scaleX,
                roi.BoundingBox.H * scaleY);

            for (int i = 0; i < roi.Points.Count; i++)
                roi.Points[i] = new AForge.PointD(MapX(roi.Points[i].X), MapY(roi.Points[i].Y));

            if (roi.roiMask != null)
            {
                double maskStageX = roi.roiMask.X * roi.roiMask.PhysicalSizeX;
                double maskStageY = roi.roiMask.Y * roi.roiMask.PhysicalSizeY;
                roi.roiMask.PhysicalSizeX *= scaleX;
                roi.roiMask.PhysicalSizeY *= scaleY;
                roi.roiMask.X = MapX(maskStageX) / Math.Max(roi.roiMask.PhysicalSizeX, 1e-12);
                roi.roiMask.Y = MapY(maskStageY) / Math.Max(roi.roiMask.PhysicalSizeY, 1e-12);
            }
        }

        private static double GetStageWidth(BioImage image)
        {
            if (image == null)
                return 0;

            if (image.Resolutions != null && image.Resolutions.Count > 0 &&
                image.Resolutions[0].SizeX > 0 && image.Resolutions[0].PhysicalSizeX > 0)
                return image.Resolutions[0].SizeX * image.Resolutions[0].PhysicalSizeX;

            return image.SizeX * (image.PhysicalSizeX > 0 ? image.PhysicalSizeX : 1.0);
        }

        private static double GetStageHeight(BioImage image)
        {
            if (image == null)
                return 0;

            if (image.Resolutions != null && image.Resolutions.Count > 0 &&
                image.Resolutions[0].SizeY > 0 && image.Resolutions[0].PhysicalSizeY > 0)
                return image.Resolutions[0].SizeY * image.Resolutions[0].PhysicalSizeY;

            return image.SizeY * (image.PhysicalSizeY > 0 ? image.PhysicalSizeY : 1.0);
        }

        private static void NormalizeMasksForOmeExport(BioImage image)
        {
            if (image == null || image.Annotations == null || image.Annotations.Count == 0)
                return;

            foreach (ROI roi in image.Annotations)
            {
                if (roi?.roiMask == null)
                    continue;

                if (roi.roiMask.PhysicalSizeX <= 0)
                    roi.roiMask.PhysicalSizeX = image.PhysicalSizeX > 0 ? image.PhysicalSizeX : 1.0;

                if (roi.roiMask.PhysicalSizeY <= 0)
                    roi.roiMask.PhysicalSizeY = image.PhysicalSizeY > 0 ? image.PhysicalSizeY : 1.0;
            }
        }

        private void InitializeOpenRecentMenu()
        {
            openRecentMenu = new MenuItem("Open Recent");
            openRecentMenu.Submenu = recentImagesMenu;
            clearRecentImagesMenu = new MenuItem("Clear Recent Files");
            clearRecentImagesMenu.Activated += ClearRecentImagesMenu_Activated;
            Menu fileMenu = (Menu)openImagesMenu.Parent;
            int recentMenuPosition = Array.IndexOf(fileMenu.Children, openImagesMenu) + 1;
            fileMenu.Insert(openRecentMenu, recentMenuPosition);
            fileMenu.Insert(clearRecentImagesMenu, recentMenuPosition + 1);

            try
            {
                if (File.Exists(RecentImagesPath))
                {
                    var savedImages = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(RecentImagesPath));
                    if (savedImages != null)
                    {
                        recentImages.AddRange(savedImages
                            .Where(source => !string.IsNullOrWhiteSpace(source) && !TemporaryZarrStorage.IsTemporarySource(source))
                            .Distinct(StringComparer.Ordinal)
                            .Take(MaxRecentImages));
                        if (savedImages.Any(TemporaryZarrStorage.IsTemporarySource))
                            SaveRecentImages();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Console.WriteLine("Could not load recent images: " + ex.Message);
            }

            RefreshOpenRecentMenu();
        }

        private void ClearRecentImagesMenu_Activated(object sender, EventArgs args)
        {
            recentImages.Clear();
            try
            {
                if (File.Exists(RecentImagesPath))
                    File.Delete(RecentImagesPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Could not clear recent images: " + ex.Message);
            }

            RefreshOpenRecentMenu();
        }

        private void RememberRecentImage(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return;

            bool remote = source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("s3://", StringComparison.OrdinalIgnoreCase);
            // Generated images should not become recent entries unless they have a saved source.
            if (!remote && !File.Exists(source) && !Directory.Exists(source))
                return;
            if (!remote)
            {
                source = System.IO.Path.GetFullPath(source);
                if (TemporaryZarrStorage.IsTemporarySource(source))
                    return;
            }

            StringComparison comparison = !remote && OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            recentImages.RemoveAll(item => string.Equals(item, source, comparison));
            recentImages.Insert(0, source);
            if (recentImages.Count > MaxRecentImages)
                recentImages.RemoveRange(MaxRecentImages, recentImages.Count - MaxRecentImages);

            SaveRecentImages();
            RefreshOpenRecentMenu();
        }

        private void SaveRecentImages()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(RecentImagesPath));
                File.WriteAllText(RecentImagesPath, JsonSerializer.Serialize(recentImages));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Console.WriteLine("Could not save recent images: " + ex.Message);
            }
        }

        private void RefreshOpenRecentMenu()
        {
            foreach (Widget item in recentImagesMenu.Children)
            {
                recentImagesMenu.Remove(item);
                item.Destroy();
            }

            foreach (string source in recentImages)
            {
                var item = new MenuItem(source) { UseUnderline = false };
                item.Activated += async (sender, args) => await OpenRecentImageAsync(source);
                recentImagesMenu.Append(item);
            }

            openRecentMenu.Sensitive = recentImages.Count > 0;
            clearRecentImagesMenu.Sensitive = recentImages.Count > 0;
            openRecentMenu.ShowAll();
            clearRecentImagesMenu.ShowAll();
        }

        private async Task OpenRecentImageAsync(string source)
        {
            StartProgress("Open Recent", "Opening");
            try
            {
                await FlushGtkEventsAsync();
                await OpenPyramidRootsAsTabsAsync(source);
            }
            catch (Exception ex)
            {
                using var dialog = new MessageDialog(this, DialogFlags.Modal,
                    MessageType.Error, ButtonsType.Ok, "{0}", ex.Message);
                dialog.Title = "Open Recent Failed";
                dialog.Run();
                dialog.Destroy();
            }
            finally
            {
                StopProgress();
            }
        }

        void AddToRecent(string name)
        {
            bool con = false;
            foreach (MenuItem item in recent.Children)
            {
                if (item.Label == name)
                {
                    con = true;
                    break;
                }
            }
            MenuItem mi = new MenuItem(name);
            if (!con)
            {
                mi.Activated += CommandMenuItem_Activated;
                recent.Append(mi);
            }
            recentMenu.ShowAll();
        }

        /// When the user clicks on a menu item, the selected image is rotated or flipped according to
        /// the menu item's label
        /// 
        /// @param o The object that called the event
        /// @param ButtonPressEventArgs The event arguments for the button press event.
        /// 
        /// @return The return type is void.
        private void RotateFlip_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if(ImageView.SelectedImage==null) return;
            MenuItem m = (MenuItem)o;
            RotateFlipType r = Enum.Parse<RotateFlipType>(m.Label);
            ImageCommandHistory.Run(ImageView.SelectedImage, m.Label, () => ImageView.SelectedImage.RotateFlip(r));
            App.viewer.UpdateImage();
            App.viewer.UpdateView();
        }

        #endregion

        #region Handlers

        /// This function sets up the event handlers for the menu items
        protected void SetupHandlers()
        {
            openURLMenu.ButtonPressEvent += OpenURLMenu_ButtonPressEvent;
            openImagesMenu.Activated += openImagesMenuClick;
            openOMEImagesMenu.Activated += openOMEImagesMenuClick;
            openOMESeriesMenu.Activated += openOMESeriesMenuClick;
            openSeriesMenu.Activated += openSeriesMenuClick;
            openQuPathProject.ButtonPressEvent += openQuPathProjectMenuClick;
            openInQuPath.Activated += OpenInQuPath_Activated;
            addImagesToTabMenu.ButtonPressEvent += addImagesToTabMenuClick;
            addOMEImagesToTab.ButtonPressEvent += addOMEImagesToTabClick;
            openZarr.ButtonPressEvent += OpenZarr_ButtonPressEvent;
            saveSelectedTiff.ButtonPressEvent += saveSelectedTiffClick;
            saveSelectedOME.ButtonPressEvent += saveSelectedOMEClick;
            saveNumPyBut.ButtonPressEvent += SaveNumPyBut_ButtonPressEvent;

            saveTabOME.ButtonPressEvent += saveTabOMEClick;
            saveTabTiffMenu.ButtonPressEvent += saveTabTiffMenuClick;
            saveSeriesMenu.ButtonPressEvent += saveSeriesMenuClick;
            savePyramidalMenu.ButtonPressEvent += SavePyramidalMenu_ButtonPressEvent;
            saveZarr.ButtonPressEvent += SaveZarr_ButtonPressEvent;
            exportAcquisitionMetadata.Activated += ExportAcquisitionMetadata_Activated;
            saveQuPathProject.ButtonPressEvent += saveQuPathProject_ButtonPressEvent;
            imagesToStack.ButtonPressEvent += imagesToStackClick;
            uploadImageMenu.ButtonPressEvent += UploadImageMenu_ButtonPressEvent;

            rgbMenu.Toggled += (_, _) => ViewModeToggled(ImageView.ViewMode.RGBImage);
            filteredMenu.Toggled += (_, _) => ViewModeToggled(ImageView.ViewMode.Filtered);
            rawMenu.Toggled += (_, _) => ViewModeToggled(ImageView.ViewMode.Raw);
            emissionMenu.Toggled += (_, _) => ViewModeToggled(ImageView.ViewMode.Emission);

            toolsMenu.ButtonPressEvent += toolsMenuClick;
            setToolMenu.ButtonPressEvent += setToolMenuClick;
            runSAMMenu.ButtonPressEvent += RunSAMMenu_ButtonPressEvent;
            runMicroSAMMenu.ButtonPressEvent += RunMicroSAMMenu_ButtonPressEvent;
            plateToolMenu.ButtonPressEvent += PlateToolMenu_ButtonPressEvent;
            extractRegionMenu.ButtonPressEvent += ExtractRegionMenu_ButtonPressEvent;

            roiManagerMenu.ButtonPressEvent += roiManagerMenuClick;
            exportROIsToCSVMenu.ButtonPressEvent += exportROIsToCSVMenuClick;
            importROIsFromCSVMenu.ButtonPressEvent += importROIsFromCSVMenuClick;
            exportROIsOfFolderOfImagesMenu.ButtonPressEvent += exportROIsOfFolderOfImagesMenuClick;
            importROIsFromImageJMenu.ButtonPressEvent += ImportROIsFromImageJMenu_ButtonPressEvent;
            exportROIsFromImageJMenu.ButtonPressEvent += ExportROIsFromImageJMenu_ButtonPressEvent;
            importROIQuPath.ButtonPressEvent += ImportROIQuPath_ButtonPressEvent;
            exportROIQuPath.ButtonPressEvent += ExportROIQuPath_ButtonPressEvent;
            importPointsNapari.ButtonPressEvent += ImportPointsNapari_ButtonPressEvent;
            importShapesNapari.ButtonPressEvent += ImportShapesNapari_ButtonPressEvent;
            exportROINapari.ButtonPressEvent += ExportROINapari_ButtonPressEvent;

            autoThresholdAllMenu.ButtonPressEvent += autoThresholdAllMenuClick;
            channelsToolMenu.ButtonPressEvent += channelsToolMenuClick;
            switchRedBlueMenu.ButtonPressEvent += switchRedBlueMenuClick;

            stackToolMenu.ButtonPressEvent += stackToolMenuClick;
            focusMenu.ButtonPressEvent += FocusMenu_ButtonPressEvent;

            to8BitMenu.ButtonPressEvent += to8BitMenuClick;
            to16BitMenu.ButtonPressEvent += to16BitMenuClick;
            to24BitMenu.ButtonPressEvent += to24BitMenuClick;
            to32BitMenu.ButtonPressEvent += to32BitMenuClick;
            to48BitMenu.ButtonPressEvent += to48BitMenuClick;
            toFloatMenu.ButtonPressEvent += ToFloatMenu_ButtonPressEvent;
            toShortMenu.ButtonPressEvent += ToShortMenu_ButtonPressEvent;

            filtersMenu.ButtonPressEvent += filtersMenuClick;
            functionsToolMenu.ButtonPressEvent += functionsToolMenuClick;
            consoleMenu.ButtonPressEvent += consoleMenuClick;
            scriptRunnerMenu.ButtonPressEvent += scriptRunnerMenuClick;
            scriptRecorderMenu.Activated += ScriptRecorderMenu_Activated;

            aboutMenu.ButtonPressEvent += AboutClick;

            tabClose.ButtonPressEvent += TabClose_ButtonPressEvent;
            tabDuplicate.ButtonPressEvent += TabDuplicate_ButtonPressEvent;
            this.FocusInEvent += TabsView_FocusInEvent;
            tabsView.SwitchPage += TabsView_SwitchPage;
            tabsView.ButtonPressEvent += TabsView_ButtonPressEvent;
            this.WindowStateEvent += TabsView_WindowStateEvent;
            this.DeleteEvent += TabsView_DeleteEvent;
            omeroMenu.ButtonPressEvent += OmeroMenu_ButtonPressEvent;

            searchMenu.ButtonPressEvent += SearchMenu_ButtonPressEvent;
            updateMenu.ButtonPressEvent += UpdateMenu_ButtonPressEvent;
            renameMenu.ButtonPressEvent += RenameMenu_ButtonPressEvent;
            AIMenu.ButtonPressEvent += AiMenu_ButtonPressEvent;

            // Enable drag-and-drop for this window
            Gtk.Drag.DestSet(this, DestDefaults.All, new TargetEntry[]
            {
            new TargetEntry("text/uri-list", TargetFlags.OtherApp, 0)
            }, Gdk.DragAction.Copy);
            this.DragDataReceived += TabsView_DragDataReceived;

        }
        private async void SaveZarr_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ImageView? viewer = App.viewer;
            BioImage image = ImageView.SelectedImage;
            if (image == null)
                return;

            using var filechooser = new FileChooserDialog("Save OME-Zarr", this, FileChooserAction.Save,
                "Cancel", ResponseType.Cancel, "Save", ResponseType.Accept);
            var compatibility = new CheckButton("Include Zarr v2 compatibility files") { Active = true };
            decimal extraBytes = Zarr.EstimateV2ImageBytes(image);
            const decimal gibibyte = 1024m * 1024 * 1024;
            string space = extraBytes >= gibibyte ? $"{extraBytes / gibibyte:N1} GiB" : $"{extraBytes / (1024m * 1024):N1} MiB";
            var estimate = new Label($"Additional v2 image data  {space}") { Xalign = 0 };
            compatibility.Toggled += (_, _) => estimate.Sensitive = compatibility.Active;
            var options = new Box(Orientation.Vertical, 4);
            options.PackStart(compatibility, false, false, 0);
            options.PackStart(estimate, false, false, 0);
            options.ShowAll();
            filechooser.ExtraWidget = options;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            bool includeV2 = compatibility.Active;
            string outputPath = filechooser.Filename;
            filechooser.Hide();

            App.tools?.FinishAnnotationGesture();
            var writtenRevision = DocumentChanges.Current(image);
            using var saveLock = DocumentChanges.LockSaving([image]);
            using var cancellation = new CancellationTokenSource();
            var cancellationLock = new object();
            bool saving = true;
            Exception? failure = null;
            int run = StartProgress("Saving Zarr", $"Saving {image.ID} as Zarr.", () =>
            {
                lock (cancellationLock)
                {
                    if (!saving)
                        return;
                    BioImage.Status = "Canceling Zarr export…";
                    cancellation.Cancel();
                }
            });
            try
            {
                if (viewer != null)
                    await viewer.EnsureZarrLabelOverlaysAsync(image).WaitAsync(cancellation.Token).ConfigureAwait(false);

                ROI[] annotations = Array.Empty<ROI>();
                await InvokeOnGtkThreadAsync(() =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (viewer != null && !viewer.Images.Contains(image))
                        throw new OperationCanceledException();
                    MergeZarrLabelOverlaysIntoAnnotations(image, viewer);
                    annotations = image.Annotations.ToArray();
                }).ConfigureAwait(false);
                await Task.Run(() => Zarr.SaveZarr(image, outputPath, includeV2, percent =>
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    BioImage.Status = includeV2 && percent > 50 ? "Writing Zarr v2 tiles" : "Writing Zarr tiles";
                    Volatile.Write(ref BioImage.Progress, (float)percent);
                }, staging =>
                {
                    BioImage.Status = "Saving Zarr annotations";
                    Zarr.WriteRoiSnapshot(image, annotations, staging, cancellation.Token);
                    Zarr.SaveLabelOverlaysAsync(image, annotations, staging, cancellation.Token).GetAwaiter().GetResult();
                }, cancellation.Token)).ConfigureAwait(false);
                await InvokeOnGtkThreadAsync(() => WorkspaceRecovery.MarkSaved(image, writtenRevision, outputPath)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                lock (cancellationLock)
                    saving = false;
                StopProgress(run);
            }

            if (failure != null)
                await InvokeOnGtkThreadAsync(() => ShowImageExportFailure("Zarr Export Failed", failure)).ConfigureAwait(false);
        }

        private async void ExportAcquisitionMetadata_Activated(object? sender, EventArgs args)
        {
            BioImage image = ImageView.SelectedImage;
            if (image == null)
                return;

            string stem = System.IO.Path.GetFileNameWithoutExtension(AcquisitionMetadataCsv.DatasetName(image));
            if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            using var chooser = new FileChooserDialog("Export Acquisition Metadata", this, FileChooserAction.Save,
                "Cancel", ResponseType.Cancel, "Export", ResponseType.Accept);
            chooser.CurrentName = string.IsNullOrWhiteSpace(stem) ? "acquisition-metadata.csv" : $"{stem}-acquisition.csv";
            var filter = new FileFilter { Name = "CSV files" };
            filter.AddPattern("*.csv");
            chooser.AddFilter(filter);
            if (chooser.Run() != (int)ResponseType.Accept)
                return;

            string path = chooser.Filename;
            chooser.Hide();
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                path += ".csv";

            exportAcquisitionMetadata.Sensitive = false;
            Exception? failure = null;
            try
            {
                await ExportAcquisitionMetadataWithProgressAsync(image, path).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Application.Invoke((_, _) =>
            {
                if (Handle == IntPtr.Zero)
                    return;
                exportAcquisitionMetadata.Sensitive = true;
                if (failure == null)
                    return;

                using var dialog = new MessageDialog(this, DialogFlags.Modal, MessageType.Error,
                    ButtonsType.Ok, "{0}", failure.Message);
                dialog.Title = "Acquisition Metadata Export Failed";
                dialog.Run();
                dialog.Destroy();
            });
        }

        private static async Task ExportAcquisitionMetadataWithProgressAsync(BioImage image, string path)
        {
            using var cancellation = new CancellationTokenSource();
            var cancellationLock = new object();
            bool saving = true;
            var token = cancellation.Token;
            (long Rows, long? Total, bool Publishing)? csvProgress = null;
            int runId = StartProgress("Export Acquisition Metadata", "Reading acquisition metadata…", () =>
            {
                lock (cancellationLock)
                {
                    if (saving)
                        cancellation.Cancel();
                }
            }, () =>
            {
                lock (cancellationLock)
                {
                    if (token.IsCancellationRequested)
                        return new ProgressState(null, "Canceling CSV export…");
                    if (csvProgress is not { } current)
                        return new ProgressState(null, "Reading acquisition metadata…");
                    if (current.Publishing)
                        return new ProgressState(100, $"Saving CSV · {current.Rows:N0} rows");

                    if (current.Total is > 0)
                    {
                        double percent = Math.Min(99, 100d * current.Rows / current.Total.Value);
                        return new ProgressState(percent, $"Writing CSV · {current.Rows:N0} of {current.Total.Value:N0} rows", "Writing CSV");
                    }
                    return new ProgressState(null, $"Writing CSV · {current.Rows:N0} rows");
                }
            });
            try
            {
                await Task.Run(() => AcquisitionMetadataCsv.ExportAsync(image, path, token, update =>
                {
                    lock (cancellationLock)
                        csvProgress = update;
                })).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            finally
            {
                lock (cancellationLock)
                    saving = false;
                StopProgress(runId);
            }
        }

        private async void OpenZarr_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
         new Gtk.FileChooserDialog("Choose Zarr file to open.",
             this,
             FileChooserAction.SelectFolder,
             "Cancel", ResponseType.Cancel,
             "Open", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            await Task.Yield();
            string[] sts = filechooser.Filenames;
            StartProgress("Open Zarr", "Opening");
            try
            {
                await Task.Yield();
                foreach (string f in filechooser.Filenames)
                {
                    await OpenPyramidRootsAsViewsAsync(f, true);
                }
            }
            finally
            {
                StopProgress();
            }
        }

        private async void OpenURLMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            OpenUrlBox box = OpenUrlBox.Create();
            try
            {
                if (box.Run() == (int)ResponseType.Ok)
                {
                    string url = box.GetUrl();
                    StartProgress("Open URL", "Opening");
                    try
                    {
                        await Task.Yield();
                        await OpenPyramidRootsAsViewsAsync(url, true);
                    }
                    catch (Exception ex)
                    {
                        var dialog = new MessageDialog(
                            this,
                            DialogFlags.Modal,
                            MessageType.Error,
                            ButtonsType.Ok,
                            ex.Message);
                        dialog.Title = "Open URL Failed";
                        dialog.Run();
                        dialog.Destroy();
                    }
                    finally
                    {
                        StopProgress();
                    }
                }
            }
            finally
            {
                box.Destroy();
            }
        }

        private void ImportPointsNapari_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
         new Gtk.FileChooserDialog("Choose Napari Points files to import.",
             this,
             FileChooserAction.Open,
             "Cancel", ResponseType.Cancel,
             "Open", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(ImageView.SelectedImage, "import annotations");
            string[] sts = filechooser.Filenames;
            Napari.Initialize(ImageView.SelectedImage.PhysicalSizeX, ImageView.SelectedImage.PhysicalSizeY,ImageView.SelectedImage.SizeT > 1);
            foreach (var f in filechooser.Filenames)
            {
                if (f.EndsWith(".CSV") || f.EndsWith(".csv"))
                    ImageView.SelectedImage.Annotations.AddRange(Napari.ParsePointsFile(f));
            }
            filechooser.Destroy();
            BioLib.Recorder.Record("Napari.ParsePointsFile(" + StrArray(sts) + ");");
        }

        private void ExportROINapari_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Choose filename for Shape and Points CSV files to save to.",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Open", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            string file = filechooser.Filename;
            Napari.Initialize(ImageView.SelectedImage.PhysicalSizeX, ImageView.SelectedImage.PhysicalSizeY, ImageView.SelectedImage.SizeT > 1);
            Napari.WriteNapariFiles(file + "_points.csv", file + "_shapes.csv", ImageView.SelectedImage.Annotations);
            filechooser.Destroy();
            BioLib.Recorder.Record("Napari.WriteNapariFiles(" + Q(file + "_points.csv") + ", " + Q(file + "_shapes.csv") + ", ImageView.SelectedImage.Annotations);");
        }

        private void ImportShapesNapari_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
         new Gtk.FileChooserDialog("Choose Napari Shape files to import.",
             this,
             FileChooserAction.Open,
             "Cancel", ResponseType.Cancel,
             "Open", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(ImageView.SelectedImage, "import annotations");
            Napari.Initialize(ImageView.SelectedImage.PhysicalSizeX, ImageView.SelectedImage.PhysicalSizeY, ImageView.SelectedImage.SizeT > 1);
            foreach (var f in filechooser.Filenames)
            {
                if (f.EndsWith(".CSV") || f.EndsWith(".csv"))
                {
                    List<ROI> rs = Napari.ParseShapesFile(f);
                    ImageView.SelectedImage.Annotations.AddRange(rs);
                }
            }
            filechooser.Destroy();
        }

        private void UploadImageMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if (BioLib.OMERO.sc == null)
            OmeroMenu_ButtonPressEvent(o, args);
            BioImage b = ImageView.SelectedImage;
            var user = BioLib.OMERO.gateway.getLoggedInUser();
            long userId = user.getId();
            long imgid = 0;
            try
            {
                imgid = long.Parse(b.ID);
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }
            BioLib.Recorder.Record("OMERO.Upload(" + (b?.ID ?? string.Empty) + ", " + userId + ");");
            if(imgid == 0)
            {
                BioLib.OMERO.Upload(b, userId);
            }
            try
            {
                imgid = long.Parse(b.ID);
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }
        }

        private void AiMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            AI.Create();
            BioLib.Recorder.Record("AI.Create();");
        }

        private async void TabsView_DragDataReceived(object o, DragDataReceivedArgs args)
        {
            // Convert the received data to a string
            string receivedData = System.Text.Encoding.UTF8.GetString(args.SelectionData.Data);

            // Parse the URIs (file paths)
            string[] uris = receivedData.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string uri in uris)
            {
                if (Uri.TryCreate(uri, UriKind.Absolute, out Uri fileUri) && fileUri.IsFile)
                {
                    string filePath = fileUri.LocalPath;
                    await OpenPyramidRootsAsTabsAsync(filePath);
                }
            }

            args.RetVal = true; // Indicate the drop was handled
        }

        private void OmeroMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Login log = Login.Create();
            int status = log.Run();
            if (status == (int)ResponseType.Ok)
            {
                OMERO omr = OMERO.Create();
                omr.Show();
            }
            BioLib.Recorder.Record("Login.Create();");
        }

        private void SaveNumPyBut_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Choose filename for NumPy file to save to.",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Open", ResponseType.Accept);
            filechooser.SelectMultiple = false;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            NumPy.SaveNumPy(ImageView.SelectedImage,filechooser.Filename);
            filechooser.Hide();
            BioLib.Recorder.Record("NumPy.SaveNumPy(ImageView.SelectedImage, " + Q(filechooser.Filename) + ");");
        }

        private void RunMicroSAMMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            SAMTool sam = SAMTool.Create(true);
            if (!sam.init)
            {
                sam.Destroy();
                return;
            }
            sam.Show();
            BioLib.Recorder.Record("SAMTool.Create(true);");
        }

        public void RenameTab(string name, string newName)
        {
            int i = 0;
            foreach (Widget item in tabsView.Children)
            {
                // Get the tab widget for the page and set the new title
                Label l = (Label)tabsView.GetTabLabel(tabsView.GetNthPage(i));
                if (l.Text == name)
                {
                    l.Text = newName;
                    BioLib.Recorder.Record("TabsView.RenameTab(" + Q(name) + ", " + Q(newName) + ");");
                    return;
                }
            }
        }

        private void TabsView_FocusInEvent(object o, FocusInEventArgs args)
        {
            App.tabsView = this;
        }

        private void RenameMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            TextInput ti = TextInput.Create();
            ti.Show();
            if ((int)ti.Run() == (int)ResponseType.Ok)
            {
                App.Rename(ti.Text);
            }
            BioLib.Recorder.Record("App.Rename(" + Q(ti.Text) + ");");
        }

        private async void TabsView_DeleteEvent(object o, DeleteEventArgs args)
        {
            args.RetVal = true;
            await WorkspaceRecovery.CloseTabsAsync(this);
        }

        private async void ExtractRegionMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            BioImage b = ImageView.SelectedImage.Copy();
            String name = System.IO.Path.GetFileNameWithoutExtension(ImageView.SelectedImage.Filename).Replace(".ome","");
            int c = Images.GetImageCountByName(name);
            b.ID = name + "-" + c + ".ome.tif";
            byte[] bms = null;
            if(b.OpenSlideBase != null)
            {
               bms = await b.OpenSlideBase.GetSliceAsync(new OpenSlideGTK.SliceInfo(b.PyramidalOrigin.X, b.PyramidalOrigin.Y, b.PyramidalSize.Width, b.PyramidalSize.Height, b.Resolution),b.Level,b.Coordinate);
            }
            else
                bms = await b.SlideBase.GetSlice(
                    new SliceInfo(b.PyramidalOrigin.X, b.PyramidalOrigin.Y, b.PyramidalSize.Width, b.PyramidalSize.Height, b.Resolution, b.Coordinate),
                    b.PyramidalOrigin, b.PyramidalSize);
            Point3D loc = b.Volume.Location;
            Point3D p = new Point3D(b.StageSizeX + b.PyramidalOrigin.X, b.StageSizeY + b.PyramidalOrigin.Y, b.StageSizeZ + b.SizeZ);
            Resolution res = new Resolution(b.PyramidalSize.Width, b.PyramidalSize.Height, b.Buffers[0].PixelFormat,b.PhysicalSizeX,b.PhysicalSizeY,b.PhysicalSizeZ,p.X,p.Y,p.Z);
            b.Resolutions.Clear();
            b.Resolutions.Add(res);
            b.Buffers.Clear();
            b.Buffers.Add(new Bitmap((int)b.PyramidalOrigin.X, (int)b.PyramidalOrigin.Y,PixelFormat.Format32bppArgb));
            Images.AddImage(b);
            AddGeneratedTab(b);
        }

        private void ToShortMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to signed 16-bit", () => ImageView.SelectedImage.ToShort());
        }

        private void ToFloatMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to floating point", () => ImageView.SelectedImage.ToFloat());
        }

        private void UpdateMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            App.updater.Show();
        }

        private void PlateToolMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            PlateTool pl = PlateTool.Create();
            BioLib.Recorder.Record("App.viewer.Mode = ImageView.ViewMode.Emission;");
        }

        private void ExportROIQuPath_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Choose QuPath ROI(.geojson) file to save to.",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Open", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            QuPath.SaveROI(filechooser.Filename, ImageView.SelectedImage);
            filechooser.Hide();
            BioLib.Recorder.Record("BioImage.ExportROIsCSV(" + Q(filechooser.Filename) + ", ImageView.SelectedImage.Annotations);");
        }

        private void ImportROIQuPath_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Choose QuPath ROI(.geojson) file to open",
            this,
            FileChooserAction.Open,
            "Cancel", ResponseType.Cancel,
            "Open", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(ImageView.SelectedImage, "import annotations");
            foreach (string item in filechooser.Filenames)
            {
                ROI[] rois = QuPath.ReadROI(item,ImageView.SelectedImage);
                foreach (ROI r in rois)
                {
                    ImageView.SelectedImage.Annotations.Add(r);
                }
            }
            filechooser.Hide();
            BioLib.Recorder.Record("QuPath.ReadROI(" + StrArray(filechooser.Filenames) + ", ImageView.SelectedImage);");
        }

        private void SearchMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Search search = Search.Create();
            search.Show();
            BioLib.Recorder.Record("App.viewer.Mode = ImageView.ViewMode.Raw;");
        }

        private void TabsView_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            contextMenu.Popup();
        }

        private void TabDuplicate_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            List<BioImage> bm = new List<BioImage>();
            foreach (BioImage item in App.viewer.Images)
            {
                bm.Add(item.Copy());
            }
            for (int i = 1; i < bm.Count; i++)
            {
                Images.AddImage(bm[i]);
                AddTab(bm[i]);
            }
            BioLib.Recorder.Record("App.viewer.Images.Count;");
        }

        private async void TabClose_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if (App.viewer != null) await WorkspaceRecovery.CloseViewerAsync(App.viewer);
        }

        private void RunSAMMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            SAMTool sam = SAMTool.Create(false);
            if (!sam.init)
            {
                sam.Destroy();
                return;
            }
            sam.Show();
        }

        private async void SavePyramidalMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Set Pyramidal filename to save",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Save", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            ComboPicker picker = ComboPicker.Create(typeof(NetVips.Enums.ForeignTiffCompression));
            picker.Title = "Select Compression";
            picker.Show();
            if(picker.Run() != (int)ResponseType.Ok)
                return;
            NumberPicker numpicker = NumberPicker.Create(0,100,0);
            numpicker.Title = "Select Compression Level in %";
            if (numpicker.Run() != (int)ResponseType.Ok)
                return;
            await BioImage.SavePyramidalAsync(App.viewer.Images.ToArray(), filechooser.Filename, (NetVips.Enums.ForeignTiffCompression)picker.SelectedIndex, (int)numpicker.SelectedValue);
            BioLib.Recorder.Record("BioImage.SavePyramidalAsync(App.viewer.Images.ToArray(), " + Q(filechooser.Filename) + ", (NetVips.Enums.ForeignTiffCompression)" + picker.SelectedIndex + ", " + (int)numpicker.SelectedValue + ");");
        }

        private void FocusMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            if (ImageView.SelectedImage == null) return;
            ZCT co = App.viewer.GetCoordinate();
            int f = BioImage.FindFocus(ImageView.SelectedImage, co.C, co.T);
            ZCT z = ImageView.SelectedImage.Buffers[f].Coordinate;
            App.viewer.SetCoordinate(z.Z, z.C, z.T);
        }

        private void ScriptRecorderMenu_Activated(object o, EventArgs args) => Recorder.ShowRecorder();

        /// It saves all the ROIs in the current image to a file
        /// 
        /// @param o The object that triggered the event.
        /// @param ButtonPressEventArgs This is the event that is triggered when the button is pressed.
        /// 
        /// @return The response type of the filechooser dialog.
        private void ExportROIsFromImageJMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Set ROI filename to save",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Save", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            int i = 1;
            foreach (ROI item in ImageView.SelectedImage.Annotations)
            {
                string f = filechooser.Filename;
                if (!f.EndsWith(".roi"))
                    f += i + ".roi";
                else
                {
                    f = f.Replace(".roi","") + i + ".roi";
                }
                Fiji.RoiEncoder.save(ImageView.SelectedImage, item, f);
                i++;
            }
            filechooser.Hide();
            BioLib.Recorder.Record("Fiji.RoiEncoder.save(ImageView.SelectedImage, item, " + Q(filechooser.Filename) + ");");
        }

        /// It opens a file chooser dialog, and when the user selects a file, it opens the file as an
        /// ROI, and adds it to the selected image
        /// 
        /// @param o The object that triggered the event.
        /// @param ButtonPressEventArgs This is the event that is triggered when the button is pressed.
        /// 
        /// @return A ROI object.
        private void ImportROIsFromImageJMenu_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Choose ROI file to open",
            this,
            FileChooserAction.Open,
            "Cancel", ResponseType.Cancel,
            "Open", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(ImageView.SelectedImage, "import annotations");
            foreach (string item in filechooser.Filenames)
            {
                ROI roi = Fiji.RoiDecoder.open(item, ImageView.SelectedImage.PhysicalSizeX, ImageView.SelectedImage.PhysicalSizeY, ImageView.SelectedImage.Volume.Location.X, ImageView.SelectedImage.Volume.Location.Y);
                ImageView.SelectedImage.Annotations.Add(roi);
            }
            filechooser.Hide();
            BioLib.Recorder.Record("Fiji.RoiDecoder.open(" + StrArray(filechooser.Filenames) + ", ImageView.SelectedImage.PhysicalSizeX, ImageView.SelectedImage.PhysicalSizeY, ImageView.SelectedImage.Volume.Location.X, ImageView.SelectedImage.Volume.Location.Y);");
        }

        /// If the window is minimized, hide all the image viewers. If the window is restored, show all
        /// the image viewers
        /// 
        /// @param o The object that the event is being called from.
        /// @param WindowStateEventArgs
        /// https://developer.gnome.org/gtkmm/stable/classGtk_1_1WindowStateEvent.html
        private void TabsView_WindowStateEvent(object o, WindowStateEventArgs args)
        {
            if ((args.Event.ChangedMask & Gdk.WindowState.Iconified) != 0)
            {
                foreach (ImageView v in viewers)
                {
                    v.Hide();
                }
            }
            
            else if ((args.Event.ChangedMask & Gdk.WindowState.Maximized) == 0 && (args.Event.ChangedMask & Gdk.WindowState.Iconified) == 0)
            {
                foreach (ImageView v in viewers)
                {
                    // Only re-present viewers that still have images.
                    // A viewer with no images has been closed/destroyed and
                    // calling Present() on it would resurrect an empty window.
                    if(!v.Visible && v.Images.Count > 0)
                        v.Present();
                }
            }
            
        }

        /// When the user switches to a new tab, the viewer for that tab is presented
        /// 
        /// @param o The object that called the event.
        /// @param SwitchPageArgs 
        private void TabsView_SwitchPage(object o, SwitchPageArgs args)
        {
            if (args.PageNum < viewers.Count)
                PresentViewer(viewers[(int)args.PageNum]);
        }

        internal void SelectAutomationViewer(ImageView viewer)
        {
            int index = viewers.IndexOf(viewer);
            if (index >= 0 && index < tabsView.NPages && tabsView.Page != index)
                tabsView.Page = index;
            else
                PresentViewer(viewer);
        }

        private void PresentViewer(ImageView viewer)
        {
            if (viewer.Images.Count == 0)
                return;

            if (!ReferenceEquals(App.viewer, viewer))
                App.tools?.ResetAnnotationGesture();
            App.tabsView = this;
            App.viewer = viewer;
            viewer.Present();
            UpdateViewModeMenu(viewer.Mode);
            App.roiManager?.UpdateAnnotationList();
        }

        private bool updatingViewModeMenu;

        private void ViewModeToggled(ImageView.ViewMode mode)
        {
            if (updatingViewModeMenu)
                return;
            if (ImageView.SelectedImage == null)
                UpdateViewModeMenu(null);
            else
                SetViewMode(mode);
        }

        internal void SetViewMode(ImageView.ViewMode mode)
        {
            App.viewer.Mode = mode;
            UpdateViewModeMenu(mode);
            BioLib.Recorder.Record($"App.viewer.Mode = ImageView.ViewMode.{mode};");
        }

        private void UpdateViewModeMenu(ImageView.ViewMode? mode)
        {
            updatingViewModeMenu = true;
            try
            {
                rawMenu.Active = mode == ImageView.ViewMode.Raw;
                filteredMenu.Active = mode == ImageView.ViewMode.Filtered;
                rgbMenu.Active = mode == ImageView.ViewMode.RGBImage;
                emissionMenu.Active = mode == ImageView.ViewMode.Emission;
            }
            finally
            {
                updatingViewModeMenu = false;
            }
        }

        /// <summary>
        /// Sets the current tab index.
        /// </summary>
        /// <param name="i"></param>
        public void SetTab(int i)
        {
            tabsView.Page = i;
            BioLib.Recorder.Record("tabsView.Page = " + i + ";");
        }
        /// It adds a new tab to the tab control
        /// 
        /// @param BioImage This is the image that you want to display.
        public void AddTab(BioImage im, string? sourcePath = null) =>
            AddTab(im, sourcePath, retryOnGtkThread: true);

        internal void AddGeneratedTab(BioImage image)
        {
            if (image == null) return;
            DocumentChanges.Change(image, DocumentChange.All);
            WorkspaceRecovery.MarkGenerated(image);
            if (viewers.Any(v => v.Images.Any(other => !ReferenceEquals(other, image) && other.Filename == image.Filename)))
                image.Rename(Images.GetImageName(image.Filename));
            AddTab(image);
        }

        private void AddTab(BioImage im, string? sourcePath, bool retryOnGtkThread)
        {
            
            try
            {
                if (im == null)
                    return;
                for (int vi = 0; vi < viewers.Count; vi++)
                {
                    for (int i = 0; i < viewers[vi].Images.Count; i++)
                    {
                        if (viewers[vi].Images[i].Filename == im.Filename)
                        {
                            RememberRecentImage(sourcePath ?? im.SourceFile);
                            return;
                        }
                    }
                }
                TryLoadZarrROIs(im);
                ImageView v = ImageView.Create(im);
                Images.AddImage(im);
                v.RefreshZarrLabelOverlays(im, im.IsZarrSource ? im.SourceFile : sourcePath ?? im.file);
                AddViewer(v);
                Label dummy = new Gtk.Label(System.IO.Path.GetDirectoryName(im.file.Replace("\\", "/")) + "/" + im.Filename);
                dummy.Text = im.file.Replace("\\", "/") + "/" + im.Filename;
                dummy.Visible = false;
                Label l = new Gtk.Label(System.IO.Path.GetFileName(im.Filename));
                l.Text = System.IO.Path.GetFileName(im.Filename);
                tabsView.AppendPage(dummy, l);
                Console.WriteLine("New tab added for " + im.Filename);
                App.nodeView.UpdateItems();
                tabsView.ShowAll();
                v.ShowAll();
                RememberRecentImage(sourcePath ?? im.SourceFile);
                BioLib.Recorder.Record("AddTab(" + (im?.file ?? string.Empty) + ", " + Q(sourcePath ?? string.Empty) + ");");
                GLib.Timeout.Add(16, () =>
                {
                    if (!viewers.Contains(v))
                        return false;
                    if (v.View == null || !v.View.IsRealized || v.View.AllocatedWidth <= 1 || v.View.AllocatedHeight <= 1)
                        return true;

                    App.viewer = v;
                    v.GoToImage();
                    v.UpdateView();
                    if (!ImageView.MacOS)
                        v.glArea?.RequestRedraw();
                    else
                        v.View.QueueDraw();
                    return false;
                });
            }
            catch (Exception) when (retryOnGtkThread)
            {
                BioLib.Recorder.Record("AddTab(" + (im?.file ?? string.Empty) + ", " + Q(sourcePath ?? string.Empty) + ");");
                // Execute on UI thread
                Gtk.Application.Invoke((sender, args) =>
                {
                    if (im == null)
                        return;
                    for (int vi = 0; vi < viewers.Count; vi++)
                    {
                    for (int i = 0; i < viewers[vi].Images.Count; i++)
                    {
                        if (viewers[vi].Images[i].Filename == im.Filename)
                        {
                            RememberRecentImage(sourcePath ?? im.SourceFile);
                            return;
                        }
                    }
                }
                ImageView v = ImageView.Create(im);
                Images.AddImage(im);
                AddViewer(v);
                v.RefreshZarrLabelOverlays(im, im.IsZarrSource ? im.SourceFile : sourcePath ?? im.file);
                    Label dummy = new Gtk.Label(System.IO.Path.GetDirectoryName(im.file.Replace("\\", "/")) + "/" + im.Filename);
                    dummy.Text = im.file.Replace("\\", "/") + "/" + im.Filename;
                    dummy.Visible = false;
                    Label l = new Gtk.Label(System.IO.Path.GetFileName(im.Filename));
                    l.Text = System.IO.Path.GetFileName(im.Filename);
                    tabsView.AppendPage(dummy, l);
                    Console.WriteLine("New tab added for " + im.Filename);
                    App.nodeView.UpdateItems();
                    tabsView.ShowAll();
                    v.ShowAll();
                    RememberRecentImage(sourcePath ?? im.SourceFile);
                    GLib.Timeout.Add(16, () =>
                    {
                        if (!viewers.Contains(v)) return false;
                        if (v.View == null || !v.View.IsRealized || v.View.AllocatedWidth <= 1 || v.View.AllocatedHeight <= 1)
                            return true;

                        App.viewer = v;
                        v.GoToImage();
                        v.UpdateView();
                        if (!ImageView.MacOS)
                            v.glArea?.RequestRedraw();
                        else
                            v.View.QueueDraw();
                        return false;
                    });
                });
            }
        }

        private static void TryLoadZarrROIs(BioImage image)
        {
            try
            {
                string zarrDir = image.file;
                if (string.IsNullOrWhiteSpace(zarrDir))
                    return;

                if (!Directory.Exists(zarrDir) && !zarrDir.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                    return;

                var rois = Zarr.LoadROIs(zarrDir, image);
                if (rois.Count > 0)
                {
                    image.Annotations.AddRange(rois.Where(r =>
                        r != null &&
                        (string.IsNullOrWhiteSpace(r.roiID) ||
                         !r.roiID.StartsWith("zarr-label:", StringComparison.OrdinalIgnoreCase))));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Load Zarr ROIs failed: {ex.Message}");
            }
        }

        private static void TrySaveZarrROIs(BioImage image, string? overrideDir = null)
        {
            try
            {
                if (image == null)
                    return;

                string zarrDir = overrideDir ?? image.file;
                if (string.IsNullOrWhiteSpace(zarrDir))
                    return;

                if (!Directory.Exists(zarrDir) && !zarrDir.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                    return;

                BioLib.Zarr.SaveROIs(image, zarrDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Save Zarr ROIs failed: {ex.Message}");
            }
        }

        private static void MergeZarrLabelOverlaysIntoAnnotations(BioImage image, ImageView? viewer)
        {
            if (image == null || viewer == null)
                return;

            var overlays = viewer.GetZarrLabelOverlaysForImage(image);
            if (overlays == null || overlays.Count == 0)
                return;

            foreach (var overlay in overlays)
            {
                if (overlay == null)
                    continue;

                if (string.IsNullOrWhiteSpace(overlay.roiID) ||
                    !overlay.roiID.StartsWith("zarr-label:", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool exists = ContainsLabelOverlay(image, overlay);
                if (exists)
                    continue;

                image.Annotations.Add(overlay);
            }
        }

        private static bool ContainsLabelOverlay(BioImage image, ROI overlay) =>
            image.Annotations.Any(existing => existing != null && existing.roiID == overlay.roiID &&
                existing.coord == overlay.coord && existing.shapeIndex == overlay.shapeIndex);
        private static void TrySaveZarrLabelOverlays(BioImage image, string? overrideDir = null)
        {
            try
            {
                if (image == null)
                    return;

                string zarrDir = overrideDir ?? image.file;
                if (string.IsNullOrWhiteSpace(zarrDir))
                    return;

                if (!Directory.Exists(zarrDir) && !zarrDir.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                    return;

                if (image.Annotations == null || image.Annotations.Count == 0)
                    return;

                BioLib.Zarr.SaveLabelOverlays(image, image.Annotations, zarrDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Save Zarr label overlays failed: {ex.Message}");
            }
        }

        Gtk.FileChooserDialog filechooser;
        /// It opens a file chooser dialog, and when the user selects a file, it creates a new BioImage
       /// object, creates a new ImageView object, and adds the ImageView object to the list of viewers
       /// 
       /// @param sender The object that raised the event.
       /// @param EventArgs The event arguments.
       /// 
       /// @return The response type of the dialog.
        protected async void openImagesMenuClick(object sender, EventArgs a)
        {
            string[] opened = await OpenImageFilesAsync("Choose file to open", "Open File");
            if (opened.Length > 0)
                BioLib.Recorder.Record("BioImage.OpenAsync(" + StrArray(opened) + ", false, true, true);");
        }

        protected async void openOMEImagesMenuClick(object sender, EventArgs a)
        {
            string[] opened = await OpenImageFilesAsync("Choose OME file to open", "Open OME");
            if (opened.Length > 0)
                BioLib.Recorder.Record("BioImage.OpenAsync(" + StrArray(opened) + ", true, true, true);");
        }

        protected async void openOMESeriesMenuClick(object sender, EventArgs a)
        {
            string[] opened = await OpenImageFilesAsync("Choose OME Series file to open.", "Open OME", openAllSeries: true);
            if (opened.Length == 0)
                return;
            await InvokeOnGtkThreadAsync(tabsView.ShowAll);
            BioLib.Recorder.Record("BioImage.OpenAsync(" + StrArray(opened) + ", true, true, true);");
        }

        protected async void openSeriesMenuClick(object sender, EventArgs a)
        {
            string[] opened = await OpenImageFilesAsync("Choose series file to open", "Open OME Series", openAllSeries: true);
            if (opened.Length == 0)
                return;
            await InvokeOnGtkThreadAsync(tabsView.Show);
            BioLib.Recorder.Record("BioImage.ImportROIsCSV(" + StrArray(opened) + ");");
        }

        private async Task<string[]> OpenImageFilesAsync(string chooserTitle, string progressTitle, bool openAllSeries = false)
        {
            string[] files;
            var chooser = new FileChooserDialog(chooserTitle, this, FileChooserAction.Open,
                "Cancel", ResponseType.Cancel, "Open", ResponseType.Accept) { SelectMultiple = true };
            try
            {
                if (chooser.Run() != (int)ResponseType.Accept)
                    return Array.Empty<string>();
                files = chooser.Filenames;
            }
            finally
            {
                chooser.Destroy();
            }

            var opened = new List<string>(files.Length);
            foreach (string file in files)
            {
                Exception? failure = null;
                StartProgress(progressTitle, "Opening");
                try
                {
                    if (!await OpenPyramidRootsAsTabsAsync(file, openAllSeries))
                        throw new IOException("The image reader returned no image.");
                    opened.Add(file);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    StopProgress();
                }

                if (failure != null)
                {
                    Console.Error.WriteLine($"Could not open '{file}': {failure}");
                    await InvokeOnGtkThreadAsync(() =>
                    {
                        using var dialog = new MessageDialog(this, DialogFlags.Modal | DialogFlags.DestroyWithParent,
                            MessageType.Error, ButtonsType.Ok, "Could not open {0}\n{1}", System.IO.Path.GetFileName(file), failure.Message);
                        dialog.Title = "Open Image Failed";
                        dialog.Run();
                        dialog.Destroy();
                    });
                }
            }
            return opened.ToArray();
        }

        private void OpenInQuPath_Activated(object sender, EventArgs args)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    throw new InvalidOperationException("The QuPath.NET launcher is available for Windows x64.");

                string source = ImageView.SelectedImage?.SourceFile;
                if (!File.Exists(source))
                    throw new InvalidOperationException("Select an image opened from a local file.");

                string launcher = BioLib.Settings.GetSettings("QuPathLauncherPath").Trim().Trim('"');
                if (!System.IO.Path.IsPathFullyQualified(launcher) || !File.Exists(launcher) ||
                    !string.Equals(System.IO.Path.GetExtension(launcher), ".exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Set QuPathLauncherPath in BioGTK's Settings.txt to the full path of QuPathLauncher.exe, then restart BioGTK.");

                var start = new ProcessStartInfo(launcher)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(launcher)
                };
                start.ArgumentList.Add(System.IO.Path.GetFullPath(source));
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start QuPath.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or
                UnauthorizedAccessException or Win32Exception)
            {
                using var dialog = new MessageDialog(this, DialogFlags.Modal, MessageType.Error,
                    ButtonsType.Ok, "{0}", ex.Message);
                dialog.Title = "Open in QuPath";
                dialog.Run();
                dialog.Destroy();
            }
        }

        private async void openQuPathProjectMenuClick(object sender, EventArgs a)
        {
            filechooser = new FileChooserDialog("Choose QuPath project file to open", this, FileChooserAction.Open, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            QuPath.Project pr = QuPath.OpenProject(filechooser.Filename);
            foreach (var item in pr.Images)
            {
                string file = ZarrSource.Resolve(item.ServerBuilder.Uri.Replace("file:/", ""));
                BioImage bm = await BioImage.OpenFile(file);
                AddTab(bm, file);
                string[] rs = Directory.GetFiles(System.IO.Path.GetDirectoryName(file));
                foreach (string s in rs)
                {
                    if (s.EndsWith(".geojson") && s.Contains(System.IO.Path.GetFileNameWithoutExtension(file)))
                    {
                        ROI[] rois = QuPath.ReadROI(s, bm);
                        bm.Annotations.AddRange(rois);
                    }
                }
            }
            BioLib.Recorder.Record("QuPath.OpenProject(" + Q(filechooser.Filename) + ");");
        }
        private void saveQuPathProject_ButtonPressEvent(object o, ButtonPressEventArgs args)
        {
            Gtk.FileChooserDialog filechooser =
        new Gtk.FileChooserDialog("Set QuPath project file to save.",
            this,
            FileChooserAction.Save,
            "Cancel", ResponseType.Cancel,
            "Save", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            List<BioImage[]> bms = new List<BioImage[]>();
            foreach (var item in viewers)
            {
                List<BioImage> bs = new List<BioImage>();
                foreach (var b in item.Images)
                {
                    bs.Add(b);
                }
                bms.Add(bs.ToArray());
            }
            QuPath.Project.SaveProject(filechooser.Filename, bms);
            BioLib.Recorder.Record("QuPath.Project.SaveProject(" + Q(filechooser.Filename) + ", bms);");
        }
        /// It opens a file chooser dialog, and then adds the selected images to the currently selected
        /// viewer
        /// 
        /// @param sender The object that sent the event.
        /// @param EventArgs The event arguments.
        /// 
        /// @return The response type of the filechooser dialog.
        protected async void addImagesToTabMenuClick(object sender, EventArgs a)
        {
            filechooser = new FileChooserDialog("Choose file to add to current tab.", this, FileChooserAction.Open, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            string[] sts = filechooser.Filenames;
            foreach (string item in filechooser.Filenames)
            {
                StartProgress("Add Image to Tab", "Opening");
                await BioImage.OpenAsync(item, false, false, true, 0);
                BioImage im = Images.GetImage(item);
                AddTab(im, item);
                StopProgress();
            }
            this.ShowAll();
            BioLib.Recorder.Record("BioImage.OpenAsync(" + StrArray(sts) + ", false, false, true);");
        }
        /// It opens a file chooser dialog, and when the user selects a file, it opens the file as an
        /// OME image, and adds it to the currently selected viewer
        /// 
        /// @param sender The object that sent the event.
        /// @param EventArgs The event arguments.
        /// 
        /// @return The response type of the filechooser dialog.
        protected async void addOMEImagesToTabClick(object sender, EventArgs a)
        {
            filechooser = new FileChooserDialog("Choose OME file to add to current tab.", this, FileChooserAction.Open, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            string[] sts = filechooser.Filenames;
            foreach (string item in filechooser.Filenames)
            {
                StartProgress("Add Image to Tab", "Opening");
                await BioImage.OpenAsync(item, true, false, true, 0);
                BioImage im = Images.GetImage(item);
                AddTab(im, item);
                StopProgress();
            }
            this.Show();
            BioLib.Recorder.Record("BioImage.OpenAsync(" + StrArray(sts) + ", true, false, true);");
        }
        private static int progressRunId;
        private static Progress progress;

        private readonly record struct ProgressState(double? Percent, string Status, string? Phase = null);

        private static string FormatProgressTiming(TimeSpan elapsed, double? percent, TimeSpan? eta, bool isPhaseEstimate)
        {
            string elapsedText = $"Elapsed: {FormatDuration(elapsed)}";
            if (!percent.HasValue)
                return elapsedText;
            if (percent >= 100)
                return $"{elapsedText}   Finishing…";
            if (!eta.HasValue)
                return $"{elapsedText}   Estimating…";
            string label = isPhaseEstimate ? "Phase ETA" : "Approx. ETA";
            return $"{elapsedText}   {label}: {FormatDuration(eta.Value)}";
        }
        private static string FormatDuration(TimeSpan span)
        {
            if (span.TotalHours >= 1)
                return $"{(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
            return span.ToString(@"mm\:ss");
        }

        private static string? GetMeasuredProgressPhase(string status)
        {
            // These statuses accompany counted work, so the ETA can use
            // the current phase's rate once it has enough observations.
            if (status is "Reading image planes." or "Reading tiles." or "Saving OME Image Metadata." or
                "Writing OME-TIFF pixels" or "Writing Zarr tiles" or "Writing Zarr v2 tiles")
                return status;

            if (status.StartsWith("Extracting ", StringComparison.Ordinal))
            {
                int planeIndex = status.LastIndexOf(" plane T", StringComparison.Ordinal);
                if (planeIndex >= 0)
                    return status[..planeIndex];
            }

            return null;
        }
        private static int StartProgress(string title, string status, System.Action? requestCancel = null,
            Func<ProgressState>? readProgress = null)
        {
            int runId = Interlocked.Increment(ref progressRunId);
            if (readProgress == null)
            {
                BioImage.Progress = 0;
                BioImage.Status = status;
            }
            var stopwatch = Stopwatch.StartNew();
            var timing = new ProgressEta();
            Gtk.Application.Invoke(delegate
            {
                if (runId != Volatile.Read(ref progressRunId))
                    return;

                progress.Title = title;
                progress.SetCancellation(requestCancel);
                var initial = readProgress?.Invoke() ?? new ProgressState(0, status);
                progress.UpdateSnapshot(initial.Percent, initial.Status, FormatProgressTiming(TimeSpan.Zero, initial.Percent, null, false));
                progress.ShowAll();

                GLib.Timeout.Add(250, () =>
                {
                    if (runId != Volatile.Read(ref progressRunId))
                        return false;

                    var current = readProgress?.Invoke() ?? ReadImageProgress();
                    TimeSpan elapsed = stopwatch.Elapsed;
                    var (eta, isPhaseEstimate) = current.Percent is double percent
                        ? timing.Update(elapsed.TotalSeconds, percent, current.Phase) : (null, false);
                    progress.UpdateSnapshot(current.Percent, current.Status,
                        FormatProgressTiming(elapsed, current.Percent, eta, isPhaseEstimate));
                    return true;
                });
            });
            return runId;

            ProgressState ReadImageProgress()
            {
                double percent = Volatile.Read(ref BioImage.Progress);
                string currentStatus = BioImage.Status;
                if (string.IsNullOrEmpty(currentStatus))
                    currentStatus = status;
                return new ProgressState(double.IsFinite(percent) ? percent : 0, currentStatus, GetMeasuredProgressPhase(currentStatus));
            }
        }

        private static async Task FlushGtkEventsAsync()
        {
            await Task.Yield();
            while (Gtk.Application.EventsPending())
                Gtk.Application.RunIteration(false);
            await Task.Delay(50);
            while (Gtk.Application.EventsPending())
                Gtk.Application.RunIteration(false);
        }

        private static void StopProgress(int? expectedRun = null)
        {
            int runId;
            if (expectedRun is int expected)
            {
                runId = unchecked(expected + 1);
                if (Interlocked.CompareExchange(ref progressRunId, runId, expected) != expected)
                    return;
            }
            else
                runId = Interlocked.Increment(ref progressRunId);
            Gtk.Application.Invoke(delegate
            {
                if (runId != Volatile.Read(ref progressRunId))
                    return;
                progress.SetCancellation(null);
                progress.Hide();
            });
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

        // Older BioLib packages can still prepare exports with OpenZarrAsync.
        private static readonly Func<string, string?, CancellationToken, Task<BioImage>>? StreamZarrForOmeTiff =
            typeof(ZarrConversion).GetMethod("OpenForOmeTiffAsync", [typeof(string), typeof(string), typeof(CancellationToken)])
                ?.CreateDelegate<Func<string, string?, CancellationToken, Task<BioImage>>>();

        private static readonly Action<BioImage[], string, bool, CancellationToken>? WriteCancelableOmeSeries =
            typeof(BioImage).GetMethod(nameof(BioImage.SaveOMESeries),
                [typeof(BioImage[]), typeof(string), typeof(bool), typeof(CancellationToken)])
                ?.CreateDelegate<Action<BioImage[], string, bool, CancellationToken>>();

        private static async Task<(BioImage Image, bool IsTemporary)> GetOmeExportImageAsync(BioImage image, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image == null)
                return (null, false);

            if (!image.IsZarrSource)
                return (image, false);

            string source = image.SourceFile;
            var preparation = StreamZarrForOmeTiff?.Invoke(source, image.ID, cancellationToken)
                ?? BioImage.OpenZarrAsync(source, 0, 0, image.ID, cancellationToken);
            BioImage exportImage = await preparation.ConfigureAwait(false);
            return (exportImage, true);
        }

        private static void WriteOmeExport(BioImage[] images, string destination, bool savePlanes, CancellationToken cancellationToken)
        {
            if (WriteCancelableOmeSeries is { } write)
                write(images, destination, savePlanes, cancellationToken);
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                BioImage.SaveOMESeries(images, destination, savePlanes);
            }
        }

        private static void ReleaseTemporaryExportImage(BioImage image)
        {
            if (image == null)
                return;

            Images.images.Remove(image);
            image.Dispose();
        }

        /// It creates a file chooser dialog, and if the user selects a file, it saves the selected
        /// image to that file
        /// 
        /// @param sender The object that triggered the event.
        /// @param EventArgs This is the event that is being passed to the method.
        /// 
        /// @return The response type of the dialog.
        protected async void saveSelectedTiffClick(object sender, EventArgs a)
        {
            if (App.viewer == null || ImageView.SelectedImage == null) return;
            App.tools?.FinishAnnotationGesture();
            using var filechooser = new FileChooserDialog("Save Selected Image To TIFF", this, FileChooserAction.Save, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            string destination = filechooser.Filename;
            filechooser.Hide();
            BioImage[] savedImages = [ImageView.SelectedImage];
            var revisions = savedImages.Select(DocumentChanges.Current).ToArray();
            using var saveLock = DocumentChanges.LockSaving(savedImages);
            StartProgress("Save Selected Tiff","Saving");
            try
            {
                var savedAnnotations = savedImages.Select(image => AnnotationArchive.Capture(image, image.SourceFile)).ToArray();
                await BioImage.SaveAsync(destination, savedImages[0].Filename, 0, false);
                var annotationPaths = await WorkspaceRecovery.WriteTiffAnnotationsAsync(savedAnnotations, destination);
                await InvokeOnGtkThreadAsync(() =>
                {
                    for (int i = 0; i < savedImages.Length; i++)
                        WorkspaceRecovery.MarkSaved(savedImages[i], revisions[i], destination, series: i, annotationPath: annotationPaths[i]);
                });
            }
            catch (Exception error) { await InvokeOnGtkThreadAsync(() => ShowImageExportFailure("TIFF Save Failed", error)); }
            finally { StopProgress(); }
        }
        /// This function saves the selected image in the OME-TIFF format
        /// 
        /// @param sender The object that triggered the event.
        /// @param EventArgs This is the event that is being called.
        /// 
        /// @return The response type of the filechooser dialog.
        protected async void saveSelectedOMEClick(object sender, EventArgs a)
        {
            using var chooser = new FileChooserDialog("Save Selected OME Image to File", this,
                FileChooserAction.Save, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            if (chooser.Run() != (int)ResponseType.Accept)
                return;

            chooser.Hide();
            var viewer = App.viewer;
            var image = ImageView.SelectedImage;
            if (image != null)
                await SaveOmeImagesAsync(viewer, [image], chooser.Filename, BioImage.Planes);
        }

        protected async void saveTabOMEClick(object sender, EventArgs a)
        {
            using var chooser = new FileChooserDialog("Save Tab as an OME image.", this,
                FileChooserAction.Save, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            if (chooser.Run() != (int)ResponseType.Accept)
                return;

            chooser.Hide();
            var viewer = App.viewer;
            if (viewer != null)
                await SaveOmeImagesAsync(viewer, viewer.Images.ToArray(), chooser.Filename, true);
        }

        internal async Task<bool> SaveOmeImagesAsync(ImageView? viewer, BioImage[] sources, string destination, bool savePlanes)
        {
            App.tools?.FinishAnnotationGesture();
            if (sources.Length == 0)
                return false;

            var revisions = sources.Select(DocumentChanges.Current).ToArray();
            using var saveLock = DocumentChanges.LockSaving(sources);
            bool succeeded = false;
            using var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var cancellationLock = new object();
            bool saving = true;
            int run = StartProgress("Save OME-TIFF", "Preparing OME-TIFF",
                requestCancel: WriteCancelableOmeSeries != null ? RequestCancel : null);
            var exportImages = new BioImage[sources.Length];
            var temporaryImages = new List<BioImage>();
            try
            {
                if (viewer != null)
                    await Task.WhenAll(sources.Select(viewer.EnsureZarrLabelOverlaysAsync)).WaitAsync(token).ConfigureAwait(false);

                for (int i = 0; i < sources.Length; i++)
                {
                    var source = sources[i];
                    var (exportImage, isTemporary) = await GetOmeExportImageAsync(source, token).ConfigureAwait(false);
                    if (isTemporary)
                        temporaryImages.Add(exportImage);

                    await InvokeOnGtkThreadAsync(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (viewer != null && !viewer.Images.Contains(source))
                            throw new OperationCanceledException();
                        PreserveSourceAnnotations(source, exportImage, preserveAnnotationPixels: true,
                            labelOverlays: isTemporary ? viewer?.GetZarrLabelOverlaysForImage(source) : null);
                        NormalizeMasksForOmeExport(exportImage);
                    }).ConfigureAwait(false);
                    exportImages[i] = exportImage;
                }

                await Task.Run(() => WriteOmeExport(exportImages, destination, savePlanes, token), token).ConfigureAwait(false);
                await InvokeOnGtkThreadAsync(() =>
                {
                    for (int i = 0; i < sources.Length; i++)
                        WorkspaceRecovery.MarkSaved(sources[i], revisions[i], destination, series: i);
                }).ConfigureAwait(false);
                succeeded = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await InvokeOnGtkThreadAsync(() => ShowImageExportFailure("OME-TIFF Export Failed", ex)).ConfigureAwait(false);
            }
            finally
            {
                lock (cancellationLock)
                    saving = false;
                StopProgress(run);
                if (temporaryImages.Count > 0)
                {
                    await InvokeOnGtkThreadAsync(() =>
                    {
                        foreach (var image in temporaryImages)
                            ReleaseTemporaryExportImage(image);
                    }).ConfigureAwait(false);
                }
            }

            return succeeded;

            void RequestCancel()
            {
                lock (cancellationLock)
                {
                    if (!saving)
                        return;
                    BioImage.Status = "Canceling OME-TIFF export…";
                    cancellation.Cancel();
                }
            }
        }

        private void ShowImageExportFailure(string title, Exception failure)
        {
            using var dialog = new MessageDialog(this, DialogFlags.Modal, MessageType.Error, ButtonsType.Ok, "{0}", failure.Message);
            dialog.Title = title;
            dialog.Run();
            dialog.Destroy();
        }
        /// It saves the current tab as a tiff file
        /// 
        /// @param sender The object that sent the event.
        /// @param EventArgs 
        /// 
        /// @return The response type of the filechooser dialog.
        protected async void saveTabTiffMenuClick(object sender, EventArgs a)
        {
            if (App.viewer == null || ImageView.SelectedImage == null) return;
            App.tools?.FinishAnnotationGesture();
            using var filechooser = new FileChooserDialog("Save Tab as an image.", this, FileChooserAction.Save, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            string destination = filechooser.Filename;
            filechooser.Hide();
            BioImage[] savedImages = App.viewer.Images.ToArray();
            var revisions = savedImages.Select(DocumentChanges.Current).ToArray();
            using var saveLock = DocumentChanges.LockSaving(savedImages);
            StartProgress("Save Selected Tiff", "Saving");
            try
            {
                var savedAnnotations = savedImages.Select(image => AnnotationArchive.Capture(image, image.SourceFile)).ToArray();
                await BioImage.SaveSeriesAsync(savedImages, destination, false);
                var annotationPaths = await WorkspaceRecovery.WriteTiffAnnotationsAsync(savedAnnotations, destination);
                await InvokeOnGtkThreadAsync(() =>
                {
                    for (int i = 0; i < savedImages.Length; i++)
                        WorkspaceRecovery.MarkSaved(savedImages[i], revisions[i], destination, series: i, annotationPath: annotationPaths[i]);
                });
            }
            catch (Exception error) { await InvokeOnGtkThreadAsync(() => ShowImageExportFailure("TIFF Save Failed", error)); }
            finally { StopProgress(); }
        }
        /// This function is called when the user clicks the "Save Series" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        protected async void saveSeriesMenuClick(object sender, EventArgs a)
        {
            if (App.viewer == null || ImageView.SelectedImage == null) return;
            App.tools?.FinishAnnotationGesture();
            using var filechooser = new FileChooserDialog("Save TIFF series.", this, FileChooserAction.Save, "Cancel", ResponseType.Cancel, "OK", ResponseType.Accept);
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            string destination = filechooser.Filename;
            filechooser.Hide();
            BioImage[] savedImages = App.viewer.Images.ToArray();
            var revisions = savedImages.Select(DocumentChanges.Current).ToArray();
            using var saveLock = DocumentChanges.LockSaving(savedImages);
            StartProgress("Save Selected Tiff", "Saving");
            try
            {
                var savedAnnotations = savedImages.Select(image => AnnotationArchive.Capture(image, image.SourceFile)).ToArray();
                await BioImage.SaveSeriesAsync(savedImages, destination, true);
                var annotationPaths = await WorkspaceRecovery.WriteTiffAnnotationsAsync(savedAnnotations, destination);
                await InvokeOnGtkThreadAsync(() =>
                {
                    for (int i = 0; i < savedImages.Length; i++)
                        WorkspaceRecovery.MarkSaved(savedImages[i], revisions[i], destination, series: i, annotationPath: annotationPaths[i]);
                });
            }
            catch (Exception error) { await InvokeOnGtkThreadAsync(() => ShowImageExportFailure("TIFF Save Failed", error)); }
            finally { StopProgress(); }
        }
        /// This function is called when the user clicks the "Images to Stack" button
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        protected void imagesToStackClick(object sender, EventArgs a)
        {
            Gtk.FileChooserDialog filechooser =
    new Gtk.FileChooserDialog("Choose images to convert to stack.",
        this,
        FileChooserAction.Save,
        "Cancel", ResponseType.Cancel,
        "Save", ResponseType.Accept);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Accept)
                return;
            filechooser.Hide();
            string[] sts = filechooser.Filenames;
            BioImage b = BioImage.ImagesToStack(sts, true);
            AddGeneratedTab(b);
        }

        /// If the tools window is not open, open it
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        protected void toolsMenuClick(object sender, EventArgs a)
        {
            if(App.tools == null)
            App.tools = Tools.Create();
            App.tools.Show();
            App.tools.Present();
        }
        /// This function is called when the user clicks on the "Tools" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void setToolMenuClick(object sender, EventArgs a)
        {
            App.setTool = SetTool.Create();
            App.setTool.Show();
            App.setTool.Present();
        }

        /// This function is called when the user clicks on the ROI Manager menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the class that contains the event data.
        protected void roiManagerMenuClick(object sender, EventArgs a)
        {
            App.roiManager = ROIManager.Create();   
            App.roiManager.Show();
            App.roiManager.Present();
        }

        /// This function is called when the user clicks on the "Export ROIs to CSV" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        protected void exportROIsToCSVMenuClick(object sender, EventArgs a)
        {
            Gtk.FileChooserDialog filechooser = new Gtk.FileChooserDialog("Set filename for export.",
           this,
           FileChooserAction.Save,
           "Cancel", ResponseType.Cancel,
           "Ok", ResponseType.Ok);
            filechooser.SelectMultiple = false;
            if (filechooser.Run() != (int)ResponseType.Ok)
                return;
            BioImage.ExportROIsCSV(filechooser.Filename, ImageView.SelectedImage.Annotations);
            filechooser.Hide();
            BioLib.Recorder.Record("BioImage.ExportROIsCSV(" + Q(filechooser.Filename) + ", ImageView.SelectedImage.Annotations);");
        }
        /// This function is called when the user clicks on the "Import ROIs from CSV" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        protected void importROIsFromCSVMenuClick(object sender, EventArgs a)
        {
            Gtk.FileChooserDialog filechooser = new Gtk.FileChooserDialog("Choose the file to open.",
          this,
          FileChooserAction.Open,
          "Cancel", ResponseType.Cancel,
          "Ok", ResponseType.Ok);
            filechooser.SelectMultiple = true;
            if (filechooser.Run() != (int)ResponseType.Ok)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(ImageView.SelectedImage, "import annotations");
            string[] sts = filechooser.Filenames;
            foreach (string item in filechooser.Filenames)
            {
                ImageView.SelectedImage.Annotations.AddRange(BioImage.ImportROIsCSV(item));
            }
            filechooser.Hide();
            BioLib.Recorder.Record("BioImage.ImportROIsCSV(" + StrArray(sts) + ");");
        }
        /// This function is called when the user clicks on the "Export ROIs of Folder of Images" menu
        /// item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        protected void exportROIsOfFolderOfImagesMenuClick(object sender, EventArgs a)
        {
            Gtk.FileChooserDialog folderchooser = new Gtk.FileChooserDialog("Set folder of images for export.",
          this,
          FileChooserAction.SelectFolder,
          "Cancel", ResponseType.Cancel,
          "Ok", ResponseType.Ok);
            folderchooser.SelectMultiple = true;
            if (folderchooser.Run() != (int)ResponseType.Ok)
                return;
            string folder = folderchooser.Filename;
            folderchooser.Destroy();
            Gtk.FileChooserDialog filechooser = new Gtk.FileChooserDialog("Set filename for CSV to export.",
           this,
           FileChooserAction.Save,
           "Cancel", ResponseType.Cancel,
           "Ok", ResponseType.Ok);
            filechooser.SelectMultiple = false;
            if (filechooser.Run() != (int)ResponseType.Ok)
                return;
            string file = filechooser.Filename;
            filechooser.Hide();
            BioImage.ExportROIFolder(folder, file);
            BioLib.Recorder.Record("BioImage.ExportROIFolder(" + Q(folder) + ", " + Q(file) + ");");
        }

        /// This function is called when the user clicks on the "Auto Threshold All" menu item.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        protected void autoThresholdAllMenuClick(object sender, EventArgs a)
        {
            BioImage.AutoThreshold(ImageView.SelectedImage, true);
            if (ImageView.SelectedImage.bitsPerPixel > 8)
                ImageView.SelectedImage.StackThreshold(true);
            else
                ImageView.SelectedImage.StackThreshold(false);
            App.viewer.RefreshPyramidalTiles();
            App.viewer.UpdateImage();
            App.viewer.UpdateView();
        }
        /// It creates a new instance of the ChannelsTool class, and then shows it
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        protected void channelsToolMenuClick(object sender, EventArgs a)
        {
            if (App.viewer == null)
                return;
            App.channelsTool = ChannelsTool.Create();
            App.channelsTool.Show();
            App.channelsTool.Present();
        }
        /// This function is called when the user clicks on the "Switch Red and Blue" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        protected void switchRedBlueMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "switch red and blue", () =>
            {
                foreach (AForge.Bitmap bf in ImageView.SelectedImage.Buffers)
                {
                    bf.SwitchRedBlue();
                }
            });
        }

        /// This function is called when the user clicks on the stack tool menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        protected void stackToolMenuClick(object sender, EventArgs a)
        {
            App.stack = StackTools.Create();
            App.stack.Show();
            App.stack.Present();
        }

        /// The function is called when the user clicks on the "To 8-bit" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void to8BitMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to 8-bit", () => ImageView.SelectedImage.To8Bit());
        }
        /// This function converts the selected image to 16 bit
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void to16BitMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to 16-bit", () => ImageView.SelectedImage.To16Bit());
        }
        /// This function converts the selected image to 24 bit
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void to24BitMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to 24-bit", () => ImageView.SelectedImage.To24Bit());
        }
        /// It converts the selected image to 32 bit
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void to32BitMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to 32-bit", () => ImageView.SelectedImage.To32Bit());
        }
        /// This function converts the selected image to 48 bit
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void to48BitMenuClick(object sender, EventArgs a)
        {
            ImageCommandHistory.Run(ImageView.SelectedImage, "convert to 48-bit", () => ImageView.SelectedImage.To48Bit());
        }

        /// It shows the filters menu.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        protected void filtersMenuClick(object sender, EventArgs a)
        {
            App.filters = FiltersView.Create();
            App.filters.Show();
            App.filters.Present();
        }

        /// This function is called when the user clicks on the functions tool menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        protected void functionsToolMenuClick(object sender, EventArgs a)
        {
            App.funcs = Functions.Create();
            App.funcs.Show();
            App.funcs.Present();
        }
        /// This function is called when the user clicks on the console menu button
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments that are passed to the event handler.
        protected void consoleMenuClick(object sender, EventArgs a)
        {
            App.console = BioConsole.Create();
            App.console.Show();
            App.console.Present();
        }
        /// It's a function that runs when the user clicks on the "Script Runner" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs This is the event arguments.
        protected void scriptRunnerMenuClick(object sender, EventArgs a)
        {
            App.scripting = Scripting.Create();
            App.scripting.Show();
            App.scripting.Present();
        }

        /// It creates a new instance of the About class, and then shows it
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        protected void AboutClick(object sender, EventArgs a)
        {
            App.about = About.Create();
            App.about.Show();
            App.about.Present();
        }

        /// This function removes a tab from the tab control
        /// 
        /// @param tabName The name of the tab to remove.
        public void RemoveTab(string tabName)
        {
            string shortName = System.IO.Path.GetFileName(tabName);
            for (int i = tabsView.NPages - 1; i >= 0; i--)
            {
                Widget page = tabsView.GetNthPage(i);
                // Check the visible tab label (the one the user sees)
                Widget tabLabelWidget = tabsView.GetTabLabel(page);
                string tabText = null;
                if (tabLabelWidget is Gtk.Label tl)
                    tabText = tl.Text;

                // Also check the page content widget (a hidden dummy Label
                // whose Text holds the full path)
                string pageText = null;
                if (page is Gtk.Label pl)
                    pageText = pl.Text;

                bool match = (tabText != null && (tabText == tabName || tabText == shortName))
                          || (pageText != null && (pageText == tabName
                              || System.IO.Path.GetFileName(pageText) == shortName));

                if (match)
                {
                    tabsView.RemovePage(i);
                    App.nodeView.UpdateItems();
                    return;
                }
            }
        }
        /// Open's a file in a new tab.
        /// 
        /// @param tabName The filename of the image to add to tabcontrol
        public async void Open(string file)
        {
            await OpenPyramidRootsAsViewsAsync(file, true);
        }
        #endregion

    }
}
