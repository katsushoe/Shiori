namespace Shiori.Cli;

/// <summary>
/// Reads the per-workspace lock that the native engine holds while it builds an index.
/// The path matches <c>build_lock_path</c> in the engine's <c>database.rs</c>.
/// </summary>
internal static class IndexBuildLock
{
    internal static string GetPath(string dataRoot, string workspaceId) =>
        Path.Combine(dataRoot, "locks", $"index-{workspaceId}.lock");

    /// <summary>
    /// Returns <see langword="true"/> while another process is building the workspace index,
    /// <see langword="false"/> when no build is running, and <see langword="null"/> when this
    /// platform cannot tell.
    /// </summary>
    internal static bool? IsHeld(string dataRoot, string workspaceId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var path = GetPath(dataRoot, workspaceId);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            // The engine locks the whole file; a one-byte range conflicts with it.
            stream.Lock(0, 1);
            stream.Unlock(0, 1);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
