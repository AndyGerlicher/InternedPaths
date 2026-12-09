using System.Collections.Frozen;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace InternedPaths.Benchmarks;

/// <summary>
/// A build engine's source hasher answering "is this repo-relative path a known file?" for many strings against a large
/// repository, without adding the queried paths. Queries come in listing order (a build step's inputs share directories)
/// or shuffled.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory, BenchmarkLogicalGroupRule.ByParams)]
[CategoriesColumn]
public class RelativeTextLookupBenchmarks
{
    private const int FileCount = 400_000;

    private string[] _queries = [];
    private FrozenDictionary<string, int> _dictionary = null!;
    private PathTable _table = null!;
    private PathId _root;

    /// <summary>Order in which the files are queried.</summary>
    public enum QueryOrder
    {
        Listing,
        Shuffled,
    }

    [Params(QueryOrder.Listing, QueryOrder.Shuffled)]
    public QueryOrder Order { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        string[] files = SamplePaths.CreateRepository(FileCount);
        _dictionary = files.Select((path, i) => (path, i)).ToFrozenDictionary(p => p.path, p => p.i, StringComparer.OrdinalIgnoreCase);
        _table = new PathTable();
        _root = _table.GetOrAdd(SamplePaths.Root);
        PathInserter inserter = _table.CreateInserter(_root);
        foreach (string file in files)
        {
            inserter.Add(file);
        }

        _queries = files;
        if (Order == QueryOrder.Shuffled)
        {
            new Random(3).Shuffle(_queries);
        }
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = FileCount, Description = "string: FrozenDictionary<string, int>.ContainsKey(relative)")]
    [BenchmarkCategory("LookupRelativeText")]
    public int StringContainsKey()
    {
        int found = 0;
        foreach (string query in _queries)
        {
            found += _dictionary.ContainsKey(query) ? 1 : 0;
        }

        return found;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathTable: TryGet(root, relative)")]
    [BenchmarkCategory("LookupRelativeText")]
    public int TableTryGet()
    {
        int found = 0;
        foreach (string query in _queries)
        {
            found += _table.TryGet(_root, query, out _) ? 1 : 0;
        }

        return found;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathLookup: TryGet(relative)")]
    [BenchmarkCategory("LookupRelativeText")]
    public int LookupTryGet()
    {
        PathLookup lookup = _table.CreateLookup(_root);
        int found = 0;
        foreach (string query in _queries)
        {
            found += lookup.TryGet(query, out _) ? 1 : 0;
        }

        return found;
    }
}
