using System;
using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

internal static class StartupHook
{
    public static void Initialize()
    {
        var gtk = Assembly.Load("GtkSharp");
        var windows = gtk.GetType("Gtk.Window", true)!.GetMethod("ListToplevels", Type.EmptyTypes)!;
        RegisterPoll(() =>
        {
            foreach (object window in (IEnumerable)windows.Invoke(null, null)!)
            {
                var type = window.GetType();
                if (Equals(type.GetProperty("Title")!.GetValue(window), "BioGTK - NodeView") &&
                    type.GetProperty("Visible")!.GetValue(window) is true)
                {
                    _ = OpenImage(Assembly.Load("BioGTK"));
                    return false;
                }
            }
            return true;
        });
    }

    private static void RegisterPoll(Func<bool> poll)
    {
        var timeout = Assembly.Load("GLibSharp").GetType("GLib.Timeout", true)!;
        var add = Array.Find(timeout.GetMethods(), method => method.Name == "Add" &&
            method.GetParameters().Length == 2 && method.GetParameters()[0].ParameterType == typeof(uint))!;
        var handler = Delegate.CreateDelegate(add.GetParameters()[1].ParameterType, poll.Target, poll.Method);
        add.Invoke(null, new object[] { 100u, handler });
    }

    private static Task OpenFromFileMenu(object tabs, string path)
    {
        var gtk = Assembly.Load("GtkSharp");
        var windows = gtk.GetType("Gtk.Window", true)!.GetMethod("ListToplevels", Type.EmptyTypes)!;
        var chooser = gtk.GetType("Gtk.FileChooserDialog", true)!;
        var message = gtk.GetType("Gtk.MessageDialog", true)!;
        var responseType = gtk.GetType("Gtk.ResponseType", true)!;
        var viewers = tabs.GetType().GetMethod("GetViewerCount", Type.EmptyTypes)!;
        int originalViewers = (int)viewers.Invoke(tabs, null)!;
        object accept = Enum.Parse(responseType, "Accept");

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expires = DateTime.UtcNow.AddSeconds(35);
        bool selected = false;
        bool Poll()
        {
            try
            {
                if (DateTime.UtcNow > expires)
                    throw new TimeoutException($"The File menu did not open '{Path.GetFileName(path)}'.");
                foreach (object window in (IEnumerable)windows.Invoke(null, null)!)
                {
                    if (window.GetType().GetProperty("Visible")!.GetValue(window) is not true)
                        continue;
                    if (message.IsInstanceOfType(window) &&
                        Equals(window.GetType().GetProperty("Title")!.GetValue(window), "Open Image Failed"))
                        throw new IOException((string?)message.GetProperty("Text")!.GetValue(window));
                    if (selected || !chooser.IsInstanceOfType(window))
                        continue;
                    if (!Array.Exists((string[])chooser.GetProperty("Filenames")!.GetValue(window)!, name => name == path))
                    {
                        chooser.GetMethod("SetFilename", new[] { typeof(string) })!.Invoke(window, new object[] { path });
                        continue;
                    }
                    selected = true;
                    chooser.GetMethod("Respond", new[] { responseType })!.Invoke(window, new[] { accept });
                }
                if (!selected || (int)viewers.Invoke(tabs, null)! <= originalViewers)
                    return true;

                completed.TrySetResult();
            }
            catch (Exception error)
            {
                completed.TrySetException(error);
            }
            return false;
        }

        string menu = Directory.Exists(path) ? "openZarr" :
            path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) ? "openOMEImagesMenu" : "openImagesMenu";
        var item = tabs.GetType().GetField(menu, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tabs)!;
        tabs.GetType().GetMethod("ShowAll", Type.EmptyTypes)!.Invoke(tabs, null);
        RegisterPoll(Poll);
        item.GetType().GetMethod("Activate", Type.EmptyTypes)!.Invoke(item, null);
        return completed.Task;
    }

    private static async Task OpenImage(Assembly biogtk)
    {
        string path = Environment.GetEnvironmentVariable("BIOGTK_OPEN_PROBE_PATH")
            ?? throw new InvalidOperationException("Missing input image path.");
        string expected = Environment.GetEnvironmentVariable("BIOGTK_OPEN_PROBE_EXPECTED") ?? "";
        try
        {
            var app = biogtk.GetType("BioGTK.App", true)!;
            var tabs = app.GetField("tabsView", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                .GetValue(null)!;
            await OpenFromFileMenu(tabs, path);

            var view = biogtk.GetType("BioGTK.ImageView", true)!;
            var image = view.GetProperty("SelectedImage", BindingFlags.Static | BindingFlags.Public)!
                .GetValue(null) ?? throw new InvalidOperationException("The image was not selected in its tab.");
            var type = image.GetType();
            int depth = (int)type.GetProperty("SizeZ")!.GetValue(image)!;
            bool pyramid = (bool)type.GetProperty("isPyramidal")!.GetValue(image)!;
            if (expected == "zarr")
            {
                if (!pyramid || ((IList)type.GetField("Resolutions")!.GetValue(image)!).Count != 2)
                    throw new InvalidOperationException("The Zarr image opened without its two pyramid levels.");
                await VerifyZarrRegistration(app, tabs, image, Path.GetFileName(path));
            }
            else if (expected == "rgb48")
            {
                if (!pyramid)
                    throw new InvalidOperationException("The RGB48 fixture did not open as a pyramid.");
                // Give GTK time to finish the initial preview before starting the AWT toolkit.
                await Task.Delay(TimeSpan.FromMilliseconds(750));
                await VerifyRgb48ProcessingAsync(biogtk, type, image);
            }
            else if (expected is "pyramid" or "svs")
            {
                if (expected == "pyramid" && !pyramid)
                    throw new InvalidOperationException("The whole-slide image opened without its pyramid.");
                var buffers = (IList)type.GetField("Buffers")!.GetValue(image)!;
                if (buffers.Count == 0 || buffers[0] is null)
                    throw new InvalidOperationException("The whole-slide image contains no decoded preview.");
                var bitmap = buffers[0]!;
                var pixels = (byte[])bitmap.GetType().GetProperty("Bytes")!.GetValue(bitmap)!;
                if (Array.TrueForAll(pixels, value => value == 0))
                    throw new InvalidOperationException("The whole-slide image preview is empty.");
                if (expected == "svs" && type.GetProperty("OpenSlideBase")!.GetValue(image) is null)
                    throw new InvalidOperationException("The JPEG Aperio sample did not use bundled OpenSlide.");
                Console.WriteLine($"Decoded {pixels.Length} slide preview bytes.");
            }
            else if (expected == "czi")
            {
                int channels = (int)type.GetProperty("SizeC")!.GetValue(image)!;
                int frames = (int)type.GetProperty("SizeT")!.GetValue(image)!;
                var buffers = (IList)type.GetField("Buffers")!.GetValue(image)!;
                if (depth != 5 || channels != 2 || frames != 3 || buffers.Count != 30)
                    throw new InvalidOperationException($"Unexpected CZI stack Z={depth}, C={channels}, T={frames}, {buffers.Count} buffers.");
                var bitmap = buffers[0]!;
                var pixels = (byte[])bitmap.GetType().GetProperty("Bytes")!.GetValue(bitmap)!;
                if (pixels.Length == 0 || Array.TrueForAll(pixels, value => value == 0))
                    throw new InvalidOperationException("The CZI did not decode its pixel data.");
            }
            else if (expected is "sharpen-single" or "sharpen-stack")
            {
                int expectedDepth = expected == "sharpen-stack" ? 2 : 1;
                if (depth != expectedDepth || pyramid)
                    throw new InvalidOperationException($"Expected {expectedDepth} Sharpen input planes, got Z={depth}, pyramid={pyramid}.");
                await VerifySharpenFromMenu(tabs, view, image, expectedDepth);
            }
            else
            {
                if (depth != 2 || pyramid)
                    throw new InvalidOperationException($"Expected a 2-plane stack, got Z={depth}, pyramid={pyramid}.");
                var pixel = type.GetMethod("GetValue", new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) })!;
                int first = Convert.ToInt32(pixel.Invoke(image, new object[] { 0, 0, 0, 4, 4 }));
                int second = Convert.ToInt32(pixel.Invoke(image, new object[] { 1, 0, 0, 4, 4 }));
                if ($"{first},{second}" != expected)
                    throw new InvalidOperationException($"Expected stack pixels {expected}, got {first},{second}.");
            }

            Console.WriteLine($"Opened {Path.GetFileName(path)}: Z={depth}, pyramid={pyramid}.");
            Environment.Exit(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
                cause.GetType().GetMethod("printStackTrace", Type.EmptyTypes)?.Invoke(cause, null);
            Environment.Exit(1);
        }
    }

    private static async Task VerifyRgb48ProcessingAsync(Assembly biogtk, Type imageType, object source)
    {
        var commands = biogtk.GetType("BioGTK.ImageJCommands", true)!;
        var run = commands.GetMethod("RunAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var operation = (Task)run.Invoke(null, new object[] {
            source, "run(\"Multiply...\", \"value=2 stack\");", true, true, false, true, string.Empty
        })!;
        await operation;
        using var result = (IDisposable?)operation.GetType().GetProperty("Result")!.GetValue(operation);
        if (result == null || ReferenceEquals(result, source))
            throw new InvalidOperationException("Fiji did not produce a separate RGB48 result.");

        await VerifyRgb48PixelsAsync(imageType, source, 1);
        await VerifyRgb48PixelsAsync(imageType, result, 2);
        Console.WriteLine("RGB48 command passed through BioGTK’s packaged Fiji runtime on both Zarr levels. All 16-bit RGB samples and the source image were preserved.");
    }

    private static async Task VerifyRgb48PixelsAsync(Type imageType, object image, int multiplier)
    {
        if (imageType.GetProperty("SizeC")!.GetValue(image) is not 2 ||
            imageType.GetField("Resolutions")!.GetValue(image) is not IList { Count: 2 })
            throw new InvalidOperationException("The image lost its pyramid levels or logical RGB channels.");
        var getTile = Array.Find(imageType.GetMethods(), method => method.Name == "GetTile" && method.GetParameters().Length == 8)!;
        var coord = Nullable.GetUnderlyingType(getTile.GetParameters()[6].ParameterType)!;
        for (int level = 0; level < 2; level++)
        for (int channel = 0; channel < 2; channel++)
        {
            object position = Activator.CreateInstance(coord, 0, channel, 0)!;
            var task = (Task)getTile.Invoke(image, new object[] { 0, level, 0, 0, 2, 2, position, true })!;
            await task;
            using var bitmap = (IDisposable?)task.GetType().GetProperty("Result")!.GetValue(task)
                ?? throw new InvalidOperationException("BioGTK did not return an RGB48 tile.");
            var type = bitmap.GetType();
            if (type.GetProperty("PixelFormat")!.GetValue(bitmap)?.ToString() != "Format48bppRgb")
                throw new InvalidOperationException("The command returned a tile without 48-bit RGB pixels.");
            byte[] bytes = (byte[])type.GetProperty("Bytes")!.GetValue(bitmap)!;
            for (int component = 0; component < 3; component++)
            {
                int expected = (500 + (2 - component) * 7000 + level * 100 + channel * 1000) * multiplier;
                int actual = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(component * 2));
                if (actual != expected)
                    throw new InvalidOperationException($"Level {level}, channel {channel}, component {component} returned {actual}, expected {expected}.");
            }
        }
    }

    private static Task VerifyZarrRegistration(Type app, object tabs, object image, string name)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisterPoll(() =>
        {
            try
            {
                var registry = (IList)Assembly.Load("BioLib").GetType("BioLib.Images", true)!
                    .GetField("images")!.GetValue(null)!;
                if (!registry.Contains(image))
                    throw new InvalidOperationException("The opened Zarr is missing from the Images registry.");

                var notebook = tabs.GetType().GetField("tabsView", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(tabs)!;
                var page = notebook.GetType().GetMethod("GetNthPage")!.Invoke(notebook, new object[] { 0 });
                if (page == null || page.GetType().GetProperty("Visible")!.GetValue(page) is not true)
                    throw new InvalidOperationException("The Zarr tab is missing or hidden.");
                var label = notebook.GetType().GetMethod("GetTabLabel")!.Invoke(notebook, new[] { page })!;
                if (!Equals(label.GetType().GetProperty("Text")!.GetValue(label), name))
                    throw new InvalidOperationException($"The tab is missing the Zarr filename '{name}'.");

                var node = app.GetField("nodeView")!.GetValue(null)!;
                var tree = node.GetType().GetField("tree", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(node)!;
                var model = tree.GetType().GetProperty("Model")!.GetValue(tree)!;
                var iter = new object?[] { null };
                if (model.GetType().GetMethod("GetIterFirst")!.Invoke(model, iter) is not true ||
                    !Equals(model.GetType().GetMethod("GetValue", new[] { iter[0]!.GetType(), typeof(int) })!
                        .Invoke(model, new[] { iter[0], 0 }), name))
                    throw new InvalidOperationException($"NodeView is missing the Zarr row '{name}'.");

                Console.WriteLine($"Open Zarr registered {name}, displayed its tab and added its NodeView row.");
                completed.TrySetResult();
            }
            catch (Exception error) { completed.TrySetException(error); }
            return false;
        });
        return completed.Task;
    }

    private static Task VerifySharpenFromMenu(object tabs, Type view, object source, int expectedDepth)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool activated = false;
        bool confirmedStack = false;
        int ticksAfterActivation = 0;
        var deadline = DateTime.UtcNow.AddSeconds(35);
        var selected = view.GetProperty("SelectedImage", BindingFlags.Static | BindingFlags.Public)!;
        var getPixel = source.GetType().GetMethod("GetValue", new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) })!;
        var commandMenu = tabs.GetType().GetField("commandsMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tabs)!;
        var gtk = Assembly.Load("GtkSharp");
        var gtkWindows = gtk.GetType("Gtk.Window", true)!.GetMethod("ListToplevels", Type.EmptyTypes)!;
        var responseType = gtk.GetType("Gtk.ResponseType", true)!;

        RegisterPoll(() =>
        {
            try
            {
                if (!activated)
                {
                    var item = FindMenuItem(commandMenu, "Sharpen") ?? throw new InvalidOperationException("Sharpen is missing from Commands.");
                    Console.WriteLine("Activating Sharpen from the GTK menu.");
                    item.GetType().GetMethod("Activate", Type.EmptyTypes)!.Invoke(item, null);
                    Console.WriteLine("The Sharpen menu signal returned to GTK.");
                    activated = true;
                    return true;
                }

                foreach (object window in (IEnumerable)gtkWindows.Invoke(null, null)!)
                {
                    var type = window.GetType();
                    if (type.GetProperty("Visible")!.GetValue(window) is not true)
                        continue;
                    var title = type.GetProperty("Title")!.GetValue(window);
                    if (Equals(title, "ImageJ Command Failed"))
                        throw new InvalidOperationException((string?)type.GetProperty("Text")?.GetValue(window));
                    if (!confirmedStack && expectedDepth > 1 && Equals(title, "Sharpen Stack"))
                    {
                        type.GetMethod("Respond", new[] { responseType })!.Invoke(window, new[] { Enum.Parse(responseType, "Yes") });
                        confirmedStack = true;
                    }
                }

                ticksAfterActivation++;
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Sharpen did not display a result. GTK processed {ticksAfterActivation} timer ticks after activation.");

                var result = selected.GetValue(null);
                if (result == null || ReferenceEquals(result, source))
                    return true;

                var resultName = (string)result.GetType().GetProperty("Filename")!.GetValue(result)!;
                if (expectedDepth == 1 && resultName != "Sharpen-2.tif")
                    throw new InvalidOperationException($"Expected the first Sharpen result to be Sharpen-2.tif, got {resultName}.");
                int resultDepth = (int)result.GetType().GetProperty("SizeZ")!.GetValue(result)!;
                int sourcePixel = Convert.ToInt32(getPixel.Invoke(source, new object[] { 0, 0, 0, 4, 4 }));
                int resultPixel = Convert.ToInt32(getPixel.Invoke(result, new object[] { 0, 0, 0, 4, 4 }));
                if (resultDepth != expectedDepth || sourcePixel != 128 || resultPixel <= sourcePixel)
                    throw new InvalidOperationException($"Sharpen returned Z={resultDepth}, source pixel {sourcePixel}, result pixel {resultPixel}.");
                if (expectedDepth > 1 && (!confirmedStack ||
                    Convert.ToInt32(getPixel.Invoke(result, new object[] { 1, 0, 0, 4, 4 })) != resultPixel))
                    throw new InvalidOperationException("Sharpen did not confirm stack scope and process both planes.");

                Console.WriteLine($"Commands > Sharpen displayed a {resultDepth}-plane result with center pixel {resultPixel}; GTK stayed responsive.");
                completed.TrySetResult();
            }
            catch (Exception error)
            {
                completed.TrySetException(error);
            }
            return false;
        });
        return completed.Task;
    }

    private static object? FindMenuItem(object item, string label)
    {
        if (Equals(item.GetType().GetProperty("Label")?.GetValue(item), label))
            return item;
        var submenu = item.GetType().GetProperty("Submenu")?.GetValue(item);
        if (submenu?.GetType().GetProperty("Children")?.GetValue(submenu) is IEnumerable children)
            foreach (object child in children)
                if (FindMenuItem(child, label) is { } match)
                    return match;
        return null;
    }

}
