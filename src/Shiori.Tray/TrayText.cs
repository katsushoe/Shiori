using System.Globalization;
using System.Resources;

namespace Shiori.Tray;

internal static class TrayText
{
    private static readonly ResourceManager Resources = new("Shiori.Tray.Resources.Messages", typeof(TrayText).Assembly);

    internal static string Get(string key) => Resources.GetString(key, CultureInfo.CurrentUICulture)
        ?? throw new MissingManifestResourceException(key);
}
