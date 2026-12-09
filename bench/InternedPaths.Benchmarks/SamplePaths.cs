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

    /// <summary>
    /// Creates <paramref name="count"/> distinct repo-relative file paths shaped like a large real repository: a few
    /// top-level directories hold most files, files are mostly 7 to 10 components deep, about 9 per directory, about
    /// 95 characters long, and mostly uniquely named. Paths use the host separator and are in ordinal (listing) order.
    /// </summary>
    public static string[] CreateRepository(int count, int seed = 11)
    {
        string[] words =
        [
            "Core", "Client", "Service", "Data", "Model", "Test", "Util", "Common", "Http", "Auth", "Cache", "Graph", "Store",
            "Index", "Query", "Build", "Engine", "Search", "Mail", "Calendar", "Contracts", "Runtime", "Storage", "Protocol",
        ];
        string[] extensions = [".cs", ".cs", ".cs", ".csproj", ".json", ".xml", ".ts", ".md", ".resx", ".config"];
        var random = new Random(seed);
        var paths = new List<string>(count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        char s = Separator;
        string Word() => words[random.Next(words.Length)];

        // Splits the directory's file budget over its subdirectories with skewed weights, so that a few subtrees are large.
        void Fill(string directory, int depth, int budget)
        {
            int files = budget <= 30 || depth >= 10 ? budget : Math.Min(budget, depth < 5 ? random.Next(0, 3) : random.Next(0, 20));
            names.Clear();
            for (int i = 0; i < files; i++)
            {
                string name;
                do
                {
                    name = $"{Word()}{Word()}{random.Next(1000)}{extensions[random.Next(extensions.Length)]}";
                }
                while (!names.Add(name));

                paths.Add(directory.Length == 0 ? name : $"{directory}{s}{name}");
            }

            budget -= files;
            if (budget == 0)
            {
                return;
            }

            double[] weights = new double[depth < 4 ? random.Next(2, 6) : random.Next(4, 13)];
            for (int i = 0; i < weights.Length; i++)
            {
                double w = random.NextDouble();
                weights[i] = depth < 4 ? Math.Pow(w, 5) : w;
            }

            double total = weights.Sum();
            int[] shares = [.. weights.Select(w => (int)(budget * w / total))];
            shares[0] += budget - shares.Sum();
            names.Clear();
            foreach (int share in shares)
            {
                string name;
                do
                {
                    name = depth < 4 ? $"{Word()}.{Word()}" : $"{Word()}{random.Next(10)}";
                }
                while (!names.Add(name));

                if (share > 0)
                {
                    Fill(directory.Length == 0 ? name : $"{directory}{s}{name}", depth + 1, share);
                }
            }
        }

        Fill(string.Empty, 1, count);
        string[] result = [.. paths];
        Array.Sort(result, StringComparer.Ordinal);
        return result;
    }
}
