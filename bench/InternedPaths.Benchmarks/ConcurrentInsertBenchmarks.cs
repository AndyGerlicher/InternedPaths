using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;

namespace InternedPaths.Benchmarks;

/// <summary>
/// Interns 100,000 distinct paths into an empty collection from several threads at once, as a build engine does when
/// it fills a path tree in parallel. Measures how insertion scales with contention.
/// </summary>
[MemoryDiagnoser]
public class ConcurrentInsertBenchmarks
{
    private const int FileCount = 100_000;

    private string[] _paths = [];

    [Params(1, 4, 8)]
    public int Threads { get; set; }

    [GlobalSetup]
    public void Setup() => _paths = SamplePaths.Create(FileCount);

    [Benchmark(Baseline = true, OperationsPerInvoke = FileCount, Description = "ConcurrentDictionary<string, byte> (per path)")]
    public int StringConcurrentSet()
    {
        var set = new ConcurrentDictionary<string, byte>(Threads, FileCount, StringComparer.OrdinalIgnoreCase);
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, worker =>
        {
            for (int i = worker; i < _paths.Length; i += Threads)
            {
                set.TryAdd(_paths[i], 0);
            }
        });

        return set.Count;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathTable.GetOrAdd (per path)")]
    public int TableConcurrentInsert()
    {
        var table = new PathTable();
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, worker =>
        {
            for (int i = worker; i < _paths.Length; i += Threads)
            {
                table.GetOrAdd(_paths[i]);
            }
        });

        return table.Count;
    }
}
