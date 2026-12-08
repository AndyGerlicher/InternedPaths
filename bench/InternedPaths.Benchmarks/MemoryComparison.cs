using System.Diagnostics;

namespace InternedPaths.Benchmarks;

/// <summary>
/// Measures the retained heap needed to hold a set of paths as strings versus in a <see cref="PathTable"/>.
/// </summary>
internal static class MemoryComparison
{
    public static void Run(int count)
    {
        RunScenario(count, sharedNames: false);
        Console.WriteLine();
        RunScenario(count, sharedNames: true);
        Console.WriteLine();
        RunHashScenario(count);
    }

    /// <summary>
    /// A build engine's source hashes: repo-relative path to 20-byte content hash, plus the folder tree used for
    /// directory queries.
    /// </summary>
    private static void RunHashScenario(int count)
    {
        string root = SamplePaths.Root;
        Console.WriteLine($"{count:N0} repo-relative paths with 20-byte content hashes (file names shared across directories)");

        long dictionaryBytes = Measure(() =>
        {
            var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in SamplePaths.Create(count, sharedNames: true))
            {
                hashes[path[(root.Length + 1)..]] = new byte[20];
            }

            return hashes;
        });

        long dictionaryAndTreeBytes = Measure(() =>
        {
            var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var tree = new HasherScenarioBenchmarks.StringTree();
            foreach (string path in SamplePaths.Create(count, sharedNames: true))
            {
                string relative = path[(root.Length + 1)..];
                byte[] hash = new byte[20];
                hashes[relative] = hash;
                tree.AddFile(relative, hash);
            }

            return (hashes, tree);
        });

        long tableBytes = Measure(() =>
        {
            var table = new PathTable();
            PathInserter inserter = table.CreateInserter(table.GetOrAdd(root));
            var hashes = new PathMap<Sha1>(table);
            foreach (string path in SamplePaths.Create(count, sharedNames: true))
            {
                hashes[inserter.Add(path.AsSpan(root.Length + 1))] = default;
            }

            return (table, hashes);
        });

        Console.WriteLine($"  Dictionary<string, byte[]>          : {Format(dictionaryBytes),9}  ({(double)dictionaryBytes / count:N0} B/file)");
        Console.WriteLine($"  ...plus a folder tree for queries   : {Format(dictionaryAndTreeBytes),9}  ({(double)dictionaryAndTreeBytes / count:N0} B/file)");
        Console.WriteLine($"  PathTable + PathMap<20-byte hash>   : {Format(tableBytes),9}  ({(double)tableBytes / count:N0} B/file, " +
            $"{(double)dictionaryBytes / tableBytes:F1}x smaller than the dictionary, {(double)dictionaryAndTreeBytes / tableBytes:F1}x smaller than both)");

        // A set holding every tenth file (such as modified files), on top of paths that already exist.
        string[] relative = [.. SamplePaths.Create(count, sharedNames: true).Select(p => p[(root.Length + 1)..])];
        var setTable = new PathTable();
        PathInserter setInserter = setTable.CreateInserter(setTable.GetOrAdd(root));
        PathId[] ids = [.. relative.Select(p => setInserter.Add(p))];
        long hashSetBytes = Measure(() => new HashSet<string>(relative.Where((_, i) => i % 10 == 0), StringComparer.OrdinalIgnoreCase));
        long pathSetBytes = Measure(() =>
        {
            var set = new PathSet(setTable);
            for (int i = 0; i < ids.Length; i += 10)
            {
                set.Add(ids[i]);
            }

            return set;
        });
        GC.KeepAlive(relative);
        Console.WriteLine($"  Set of every 10th file, strings already held: HashSet<string> {Format(hashSetBytes)}, PathSet {Format(pathSetBytes)} " +
            $"({(double)hashSetBytes / pathSetBytes:F0}x smaller)");
    }

    [System.Runtime.CompilerServices.InlineArray(20)]
    private struct Sha1
    {
        private byte _element0;
    }

    private static void RunScenario(int count, bool sharedNames)
    {
        string[] sample = SamplePaths.Create(count, sharedNames);
        Console.WriteLine($"{count:N0} paths, {(sharedNames ? "file names shared across directories" : "every file name unique")} (e.g. {sample[^1]})");

        long stringBytes = Measure(() =>
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in SamplePaths.Create(count, sharedNames))
            {
                set.Add(path);
            }

            return set;
        });

        PathTableStatistics stats = default;
        long tableBytes = Measure(() =>
        {
            var table = new PathTable();
            var ids = new PathId[count];
            string[] paths = SamplePaths.Create(count, sharedNames);
            for (int i = 0; i < paths.Length; i++)
            {
                ids[i] = table.GetOrAdd(paths[i]);
            }

            stats = table.GetStatistics();
            return (table, ids);
        });

        Console.WriteLine($"  HashSet<string>              : {Format(stringBytes),9}  ({(double)stringBytes / count:N0} B/path)");
        Console.WriteLine($"  PathTable + PathId[] handles : {Format(tableBytes),9}  ({(double)tableBytes / count:N0} B/path, {(double)stringBytes / tableBytes:F1}x smaller)");
        Console.WriteLine($"    distinct paths incl. prefixes: {stats.PathCount:N0}; distinct components: {stats.AtomCount:N0} ({Format(stats.AtomTextBytes)} of text)");

        var table = new PathTable();
        var stopwatch = Stopwatch.StartNew();
        foreach (string path in sample)
        {
            table.GetOrAdd(path);
        }

        TimeSpan insert = stopwatch.Elapsed;
        stopwatch.Restart();
        foreach (string path in sample)
        {
            table.TryGet(path, out _);
        }

        TimeSpan lookup = stopwatch.Elapsed;
        Console.WriteLine($"  Single thread: insert {insert.TotalMilliseconds:N0} ms ({insert.TotalNanoseconds / count:N0} ns/path), " +
            $"look up existing {lookup.TotalMilliseconds:N0} ms ({lookup.TotalNanoseconds / count:N0} ns/path)");
    }

    private static long Measure<T>(Func<T> build)
    {
        long before = RetainedBytes();
        T value = build();
        long after = RetainedBytes();
        GC.KeepAlive(value);
        return after - before;
    }

    private static long RetainedBytes()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static string Format(long bytes) => $"{bytes / (1024.0 * 1024.0):N1} MB";
}
