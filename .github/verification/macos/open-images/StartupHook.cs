using System;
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

        string menu = path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) ? "openOMEImagesMenu" : "openImagesMenu";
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
            if (expected is "pyramid" or "svs")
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
}
