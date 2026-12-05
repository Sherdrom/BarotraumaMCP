namespace BarotraumaMCP;

internal static class Paths
{
    // Validate every component. Checking only the final file misses linked parent directories.
    internal static string Within(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Split('/', '\\').Any(s => s is ".." or "." or ""))
            throw new ArgumentException("Expected a relative path inside " + root);
        string path = Path.GetFullPath(root);
        foreach (string part in relative.Split('/', '\\'))
        {
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget != null)
                throw new ArgumentException("Symbolic links are not allowed: " + path);
        }
        return path;
    }
}
