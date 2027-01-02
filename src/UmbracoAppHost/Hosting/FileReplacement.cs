namespace UmbracoAppHost.Hosting;

internal static class FileReplacement
{
    /// <summary>Moves a finished file over the one it replaces. Windows refuses while a virus scanner or a backup reads the earlier file, which takes a moment.</summary>
    internal static void Move(string temporary, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { File.Move(temporary, target, overwrite: true); return; }
            catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}
