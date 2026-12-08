using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace InternedPaths.Benchmarks;

/// <summary>
/// Root-relative path scenarios from a build engine, each against the string-based code it would replace:
/// repo-relative hash lookups, formatting paths relative to the enlistment or a named root, and resolving relative text.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class RootedPathBenchmarks
{
    private const int FileCount = 10_000;

    private readonly char[] _buffer = new char[512];
    private string _root = string.Empty;
    private string[] _relative = [];
    private string[] _absolute = [];
    private FrozenDictionary<string, byte[]> _stringHashes = null!;
    private PathTable _table = null!;
    private PathId _rootId;
    private PathId[] _ids = [];
    private PathMap<Sha1> _hashes = null!;
    private PathTokenizer _tokenizer = null!;
    private string[] _tokenized = [];
    private HashSet<string> _stringSet = null!;
    private PathSet _pathSet = null!;
    private int _next;

    [GlobalSetup]
    public void Setup()
    {
        _root = SamplePaths.Root;
        _absolute = SamplePaths.Create(FileCount);
        _relative = [.. _absolute.Select(p => p[(_root.Length + 1)..])];
        _stringHashes = _relative.ToFrozenDictionary(p => p, _ => new byte[20], StringComparer.OrdinalIgnoreCase);

        _table = new PathTable();
        _rootId = _table.GetOrAdd(_root);
        _ids = [.. _relative.Select(p => _table.Combine(_rootId, p))];
        _hashes = new PathMap<Sha1>(_table);
        foreach (PathId id in _ids)
        {
            _hashes[id] = default;
        }

        PathId output = _table.Combine(_rootId, "src/Component7");
        _tokenizer = new PathTokenizer(_table, [new("", _rootId), new("Out", output)]);
        _tokenized = [.. _ids.Select(_tokenizer.GetString)];

        // Every other file is in the set (for example, modified files).
        _stringSet = new HashSet<string>(_relative.Where((_, i) => i % 2 == 0), StringComparer.OrdinalIgnoreCase);
        _pathSet = new PathSet(_table);
        for (int i = 0; i < _ids.Length; i += 2)
        {
            _pathSet.Add(_ids[i]);
        }
    }

    private int Next() => _next = (_next + 1) % FileCount;

    [Benchmark(Baseline = true, Description = "string: FrozenDictionary<string, byte[]>.TryGetValue(relative)")]
    [BenchmarkCategory("LookupRelative")]
    public bool StringLookupRelative() => _stringHashes.TryGetValue(_relative[Next()], out _);

    [Benchmark(Description = "PathTable: TryGet(root, relative) + PathMap")]
    [BenchmarkCategory("LookupRelative")]
    public bool TableLookupRelative() => _table.TryGet(_rootId, _relative[Next()], out PathId id) && _hashes.ContainsKey(id);

    [Benchmark(Baseline = true, Description = "string: absolute.Substring(root.Length + 1)")]
    [BenchmarkCategory("FormatRelative")]
    public string StringFormatRelative() => _absolute[Next()][(_root.Length + 1)..];

    [Benchmark(Description = "PathTable: GetRelativePath")]
    [BenchmarkCategory("FormatRelative")]
    public string TableFormatRelative() => _table.GetRelativePath(_rootId, _ids[Next()]);

    [Benchmark(Description = "PathTable: TryFormatRelative (no alloc)")]
    [BenchmarkCategory("FormatRelative")]
    public int TableTryFormatRelative()
    {
        _table.TryFormatRelative(_rootId, _ids[Next()], _buffer, out int written);
        return written;
    }

    [Benchmark(Description = "PathTokenizer: TryFormat (no alloc)")]
    [BenchmarkCategory("FormatRelative")]
    public int TokenizerTryFormat()
    {
        _tokenizer.TryFormat(_ids[Next()], _buffer, out int written);
        return written;
    }

    [Benchmark(Baseline = true, Description = "string: Path.GetFullPath(Path.Combine(root, relative))")]
    [BenchmarkCategory("ResolveRelative")]
    public string StringResolveRelative() => Path.GetFullPath(Path.Combine(_root, _relative[Next()]));

    [Benchmark(Description = "PathTable: Combine(root, relative)")]
    [BenchmarkCategory("ResolveRelative")]
    public PathId TableResolveRelative() => _table.Combine(_rootId, _relative[Next()]);

    [Benchmark(Description = "PathTokenizer: TryGet(tokenized)")]
    [BenchmarkCategory("ResolveRelative")]
    public PathId TokenizerResolve()
    {
        _tokenizer.TryGet(_tokenized[Next()], out PathId id);
        return id;
    }

    [Benchmark(Baseline = true, Description = "string: HashSet<string>.Contains(relative)")]
    [BenchmarkCategory("SetContains")]
    public bool StringSetContains() => _stringSet.Contains(_relative[Next()]);

    [Benchmark(Description = "PathSet: Contains(PathId)")]
    [BenchmarkCategory("SetContains")]
    public bool PathSetContains() => _pathSet.Contains(_ids[Next()]);

    [InlineArray(20)]
    private struct Sha1
    {
        private byte _element0;
    }
}
