using System.Globalization;

namespace Shiori.Tray;

internal static class TrayArguments
{
    internal static int ParsePort(string[] args)
    {
        if (args.Length == 0)
        {
            return 39473;
        }
        if (args.Length == 2 && args[0] == "--port" &&
            int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
            port is >= 1 and <= 65535)
        {
            return port;
        }
        throw new ArgumentException("Usage: Shiori.Tray.exe [--port 1..65535]");
    }
}
