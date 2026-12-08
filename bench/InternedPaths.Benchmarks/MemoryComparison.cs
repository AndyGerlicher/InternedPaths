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
