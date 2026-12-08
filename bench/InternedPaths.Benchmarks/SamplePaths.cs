namespace InternedPaths.Benchmarks;

/// <summary>
/// Deterministic, repository-shaped absolute paths for the host OS.
/// </summary>
internal static class SamplePaths
{
    public static string Root => OperatingSystem.IsWindows() ? @"C:\repo" : "/repo";

    public static char Separator => Path.DirectorySeparatorChar;

    /// <summary>
    /// Creates <paramref name="count"/> distinct file paths, 40 per directory.
    /// </summary>
    /// <param name="count">Number of paths.</param>
    /// <param name="sharedNames">
    /// If <see langword="true"/>, every directory reuses the same 40 file names (typical of source and output trees).
    /// Otherwise every file name is unique, the worst case for component sharing.
    /// </param>
    public static string[] Create(int count, bool sharedNames = false)
    {
        var paths = new string[count];
        char s = Separator;
        for (int i = 0; i < count; i++)
        {
            int directory = i / 40;
            string name = sharedNames ? $"File{i % 40}.cs" : $"File{i}.cs";
            paths[i] = $"{Root}{s}src{s}Component{directory % 211}{s}Area{directory / 211}{s}{name}";
        }

        return paths;
    }
}
