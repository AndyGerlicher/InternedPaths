using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace InternedPaths.Benchmarks;

/// <summary>
/// Compares common path operations on interned paths against the string-based equivalents.
/// Each category pairs a string baseline with its <see cref="PathTable"/> counterpart.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class PathBenchmarks
{
    private const int PathCount = 10_000;

    private readonly char[] _buffer = new char[512];
    private string[] _paths = [];
    private string[] _messyPaths = [];
    private PathTable _table = null!;
    private PathId[] _ids = [];
    private Dictionary<string, int> _stringIndex = null!;
    private StringComparer _stringComparer = null!;
    private string _directory = string.Empty;
    private PathId _directoryId;
    private string[] _sortStrings = [];
    private PathId[] _sortIds = [];
    private int _next;

    [GlobalSetup]
    public void Setup()
    {
        _paths = SamplePaths.Create(PathCount);
        char s = SamplePaths.Separator;
        _messyPaths = [.. _paths.Select(p => p.Replace($"{s}src{s}", $"{s}src{s}.{s}x{s}..{s}{s}").ToUpperInvariant())];
        _table = new PathTable();
        _ids = [.. _paths.Select(p => _table.GetOrAdd(p))];
        _stringComparer = _table.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _stringIndex = new Dictionary<string, int>(_stringComparer);
        for (int i = 0; i < _paths.Length; i++)
        {
            _stringIndex[_paths[i]] = i;
        }

        _directory = Path.Combine(SamplePaths.Root, "src", "Component3");
        _directoryId = _table.GetOrAdd(_directory);
        _sortStrings = new string[PathCount];
        _sortIds = new PathId[PathCount];
    }

    private int Next() => _next = (_next + 1) % PathCount;

    [Benchmark(Baseline = true, Description = "string: GetFullPath + dictionary lookup")]
    [BenchmarkCategory("Lookup")]
    public int StringNormalizeAndLookup() => _stringIndex[Path.GetFullPath(_messyPaths[Next()])];

    [Benchmark(Description = "PathTable: TryGet (normalizes)")]
    [BenchmarkCategory("Lookup")]
    public PathId TableLookup()
    {
        _table.TryGet(_messyPaths[Next()], out PathId id);
        return id;
    }

    [Benchmark(Baseline = true, Description = "string: Equals(OrdinalIgnoreCase)")]
    [BenchmarkCategory("Equality")]
    public bool StringEquality()
    {
        int i = Next();
        return string.Equals(_paths[i], _paths[(i + 1) % PathCount], StringComparison.OrdinalIgnoreCase);
    }

    [Benchmark(Description = "PathId: ==")]
    [BenchmarkCategory("Equality")]
    public bool IdEquality()
    {
        int i = Next();
        return _ids[i] == _ids[(i + 1) % PathCount];
    }

    [Benchmark(Baseline = true, Description = "string: StartsWith(dir + sep)")]
    [BenchmarkCategory("IsWithin")]
    public bool StringIsWithin()
    {
        string path = _paths[Next()];
        return path.Length > _directory.Length
            && path[_directory.Length] == SamplePaths.Separator
            && path.StartsWith(_directory, StringComparison.OrdinalIgnoreCase);
    }

    [Benchmark(Description = "PathTable: IsWithin")]
    [BenchmarkCategory("IsWithin")]
    public bool TableIsWithin() => _table.IsWithin(_ids[Next()], _directoryId);

    [Benchmark(Baseline = true, Description = "string: Path.GetDirectoryName")]
    [BenchmarkCategory("Parent")]
    public string? StringParent() => Path.GetDirectoryName(_paths[Next()]);

    [Benchmark(Description = "PathTable: GetParent")]
    [BenchmarkCategory("Parent")]
    public PathId TableParent() => _table.GetParent(_ids[Next()]);

    [Benchmark(Baseline = true, Description = "PathTable: GetString")]
    [BenchmarkCategory("Format")]
    public string TableToString() => _table.GetString(_ids[Next()]);

    [Benchmark(Description = "PathTable: TryFormat (no alloc)")]
    [BenchmarkCategory("Format")]
    public int TableTryFormat()
    {
        _table.TryFormat(_ids[Next()], _buffer, out int written);
        return written;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = PathCount, Description = "string: HashSet.Add (per path)")]
    [BenchmarkCategory("Build")]
    public int StringBuildSet()
    {
        var set = new HashSet<string>(_stringComparer);
        foreach (string path in _paths)
        {
            set.Add(path);
        }

        return set.Count;
    }

    [Benchmark(OperationsPerInvoke = PathCount, Description = "PathTable: GetOrAdd into new table (per path)")]
    [BenchmarkCategory("Build")]
    public int TableBuild()
    {
        var table = new PathTable();
        foreach (string path in _paths)
        {
            table.GetOrAdd(path);
        }

        return table.Count;
    }

    [Benchmark(Baseline = true, Description = "string: Array.Sort (OrdinalIgnoreCase)")]
    [BenchmarkCategory("Sort")]
    public string[] StringSort()
    {
        _paths.CopyTo(_sortStrings, 0);
        Array.Sort(_sortStrings, _stringComparer);
        return _sortStrings;
    }

    [Benchmark(Description = "PathTable: Array.Sort (Comparer)")]
    [BenchmarkCategory("Sort")]
    public PathId[] TableSort()
    {
        _ids.CopyTo(_sortIds, 0);
        Array.Sort(_sortIds, _table.Comparer);
        return _sortIds;
    }
}
