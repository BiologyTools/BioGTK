extern alias BioFormats;
using Gdk;
using Gtk;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BioGTK
{
   
    /* It's a window that displays the version of the program and the author */
    public class About : Gtk.Window
    {
        #region Properties
        Pixbuf pixbuf;
        private Builder _builder;
#pragma warning disable 649
        [Builder.Object]
        private Gtk.DrawingArea image;
        [Builder.Object]
        private Gtk.Label label;
#pragma warning restore 649
        #endregion

        #region Constructors / Destructors
        
        /// It creates a new instance of the About class.
        /// 
        /// @return A new instance of the About class.
        public static About Create()
        {
            using var gladeStream = new FileStream(System.IO.Path.GetDirectoryName(Environment.ProcessPath) + "/" + "Glade/About.glade", FileMode.Open, FileAccess.Read, FileShare.Read);
            Builder builder = new Builder(gladeStream);
            return new About(builder, builder.GetObject("about").Handle);
        }

        
        /* It's the constructor of the class. */
        protected About(Builder builder, IntPtr handle) : base(handle)
        {
            _builder = builder;
            builder.Autoconnect(this);
            string s = System.IO.Path.GetDirectoryName(Environment.ProcessPath) + "/";
            pixbuf = new Pixbuf(s + "Images/banner.jpg");
            // Reading FormatTools.VERSION runs Bio-Formats' Java static initializers. Keep the
            // About window independent of IKVM initialization so an optional version label can
            // never prevent the application from starting.
            string bioFormatsVersion = typeof(BioFormats::loci.formats.FormatTools)
                .Assembly.GetName().Version?.ToString(3) ?? "unknown";
            string bioGtkVersion = System.Reflection.Assembly.GetExecutingAssembly()
                .GetName().Version?.ToString() ?? "unknown";
            label.Text = $"Bio-Formats version: {bioFormatsVersion}, BioGTK {bioGtkVersion} by Erik Repo, Github.com/BiologyTools/BioGTK.";
            image.Drawn += Image_Drawn;
            this.DeleteEvent += About_DeleteEvent;
            App.ApplyStyles(this);
        }

        private void About_DeleteEvent(object o, DeleteEventArgs args)
        {
            // The macOS GTK backend requires delete-event to be handled when a
            // reusable utility window is hidden instead of destroyed.  Without
            // this, the native title-bar close request can be ignored or race
            // with GTK's default destroy behavior.
            args.RetVal = true;
            Hide();
        }

        /// The function resizes an image and draws it onto a Cairo context.
        /// 
        /// @param o The "o" parameter is the object that triggered the event. In this case, it is the
        /// object that the event handler is attached to.
        /// @param DrawnArgs DrawnArgs is an event argument class that contains information about the
        /// drawing event. It typically includes a Cairo context (Cr) that can be used to perform
        /// drawing operations, such as setting the source image and painting/stroking on the context.
        private void Image_Drawn(object o, DrawnArgs e)
        {
            Pixbuf pf = pixbuf.ScaleSimple(image.AllocatedWidth, image.AllocatedHeight, InterpType.Bilinear);
            Gdk.CairoHelper.SetSourcePixbuf(e.Cr,pf,0,0);
            e.Cr.Paint();
            e.Cr.Stroke();
        }

        #endregion

    }
}
