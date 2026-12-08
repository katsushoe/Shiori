using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Shiori.Tray;

/// <summary>Builds the notification-area icon: the application icon with the server state lamp in the lower-right corner.</summary>
internal static partial class TrayIcons
{
    internal const string ApplicationResource = "Shiori.Tray.Icon";

    // The same palette as the Itoguruma, Hataori, Moyai, Githubie and Kugutsu tray lamps.
    internal static readonly Color RunningColor = Color.FromArgb(40, 190, 70);
    internal static readonly Color CheckingColor = Color.FromArgb(240, 170, 30);
    internal static readonly Color ErrorColor = Color.FromArgb(215, 50, 45);
    internal static readonly Color StoppedColor = Color.FromArgb(150, 150, 150);

    /// <summary>Returns the lamp color for a server state, shared by the tray icon and the menu.</summary>
    internal static Color LampColor(ServerState state) => state switch
    {
        ServerState.Running => RunningColor,
        ServerState.Stopped => StoppedColor,
        ServerState.Checking => CheckingColor,
        _ => ErrorColor,
    };

    /// <summary>Loads the embedded application icon image used as the base of the tray icon.</summary>
    internal static Bitmap LoadApplicationImage()
    {
        using var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream(ApplicationResource)
            ?? throw new InvalidOperationException("The embedded icon resource is missing: " + ApplicationResource);
        using var icon = new Icon(stream);
        return icon.ToBitmap();
    }

    /// <summary>Returns a new tray icon of the given size with the lamp for <paramref name="state"/>.</summary>
    internal static Icon Create(Image application, Size size, ServerState state)
    {
        using var bitmap = DrawWithLamp(application, size, LampColor(state));
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    /// <summary>
    /// Draws the application image and a white-ringed lamp in the lower-right corner, as the other products do:
    /// the diameter is half the icon width (at least 7 px) and the white ring is a seventh of it (at least 1 px).
    /// </summary>
    internal static Bitmap DrawWithLamp(Image application, Size size, Color lamp)
    {
        var bitmap = new Bitmap(size.Width, size.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Transparent);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.DrawImage(application, new Rectangle(Point.Empty, size));
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var diameter = LampDiameter(size);
        var area = new RectangleF(size.Width - diameter, size.Height - diameter, diameter, diameter);
        using (var ring = new SolidBrush(Color.White))
        {
            graphics.FillEllipse(ring, area);
        }
        var inset = Math.Max(1f, diameter / 7f);
        area.Inflate(-inset, -inset);
        using (var fill = new SolidBrush(lamp))
        {
            graphics.FillEllipse(fill, area);
        }
        return bitmap;
    }

    /// <summary>The lamp diameter including the white ring: half the icon width, at least 7 px.</summary>
    internal static float LampDiameter(Size size) => Math.Max(7f, size.Width * 0.5f);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
