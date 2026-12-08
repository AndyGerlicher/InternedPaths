using System.Collections.Frozen;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace InternedPaths.Benchmarks;

/// <summary>
/// A build engine's source hasher: given repo-relative file paths with content hashes, build a folder tree and answer
/// "all files under a folder matching a wildcard, recursively, in name order" queries.
/// </summary>
/// <remarks>
/// The string baseline mirrors a typical implementation: a frozen <c>OrdinalIgnoreCase</c> dictionary of relative paths,
/// copied into a tree of per-folder <c>Folders</c>/<c>Files</c> dictionaries with a lock per folder, filled in parallel.
/// With a <see cref="PathTable"/>, the tree is the table itself and the hashes live in a <see cref="PathMap{TValue}"/>.
/// </remarks>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class HasherScenarioBenchmarks
{
    private const int FileCount = 100_000;

    private string[] _relative = [];
    private FrozenDictionary<string, byte[]> _hashes = null!;
    private StringTree _stringTree = null!;
    private PathTable _table = null!;
    private PathId _root;
    private PathMap<byte[]> _tableHashes = null!;
    private string _queryFolder = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        string root = SamplePaths.Root;
        _relative = [.. SamplePaths.Create(FileCount, sharedNames: true).Select(p => p[(root.Length + 1)..])];
        var random = new Random(5);
        _hashes = _relative.ToFrozenDictionary(p => p, _ => { var h = new byte[20]; random.NextBytes(h); return h; }, StringComparer.OrdinalIgnoreCase);
        _stringTree = StringTreeBuild();
        (_table, _root, _tableHashes) = BuildTable();
        _queryFolder = Path.Combine("src", "Component7");
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = FileCount, Description = "string: parallel folder-tree fill (per file)")]
    [BenchmarkCategory("Build")]
    public StringTree StringTreeBuild()
    {
        var tree = new StringTree();
        Parallel.ForEach(_hashes, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount * 3 / 4) }, pair => tree.AddFile(pair.Key, pair.Value));
        return tree;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathTable: PathInserter + PathMap (per file)")]
    [BenchmarkCategory("Build")]
    public int TableBuild() => BuildTable().Hashes.Count;

    [Benchmark(Baseline = true, Description = "string: folder query (*.cs, recursive, sorted)")]
    [BenchmarkCategory("FolderQuery")]
    public int StringFolderQuery()
    {
        StringTree.Node? node = _stringTree.Locate(_queryFolder);
        return node is null ? 0 : StringTree.Aggregate(node, ".cs");
    }

    [Benchmark(Description = "PathTable: folder query (*.cs, recursive, sorted)")]
    [BenchmarkCategory("FolderQuery")]
    public int TableFolderQuery() =>
        _table.TryGet(_root, _queryFolder, out PathId folder) ? AggregateTable(folder) : 0;

    private (PathTable Table, PathId Root, PathMap<byte[]> Hashes) BuildTable()
    {
        var table = new PathTable();
        PathId root = table.GetOrAdd(SamplePaths.Root);
        PathInserter inserter = table.CreateInserter(root);
        var hashes = new PathMap<byte[]>(table);
        foreach (KeyValuePair<string, byte[]> pair in _hashes)
        {
            hashes[inserter.Add(pair.Key)] = pair.Value;
        }

        return (table, root, hashes);
    }

    private int AggregateTable(PathId folder)
    {
        PathId[] children = _table.GetSortedChildren(folder);
        int result = 0;

        // Files first, then folders, both in name order, as the string tree does.
        foreach (PathId child in children)
        {
            if (_tableHashes.TryGetValue(child, out byte[]? hash) && _table.HasExtension(child, ".cs"))
            {
                result = (result * 31) + hash[0];
            }
        }

        foreach (PathId child in children)
        {
            if (!_tableHashes.ContainsKey(child))
            {
                result = (result * 31) + AggregateTable(child);
            }
        }

        return result;
    }

    /// <summary>A folder tree with per-folder dictionaries and locks.</summary>
    public sealed class StringTree
    {
        private static readonly char[] Separators = ['\\', '/'];

        public Node Root { get; } = new();

        public void AddFile(string relativePath, byte[] hash)
        {
            string[] segments = relativePath.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            Node node = Root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                Node? child;
                lock (node)
                {
                    if (!node.Folders.TryGetValue(segments[i], out child))
                    {
                        child = new Node();
                        node.Folders.Add(segments[i], child);
                    }
                }

                node = child;
            }

            lock (node)
            {
                node.Files[segments[^1]] = hash;
            }
        }

        public Node? Locate(string relativePath)
        {
            Node? node = Root;
            foreach (string segment in relativePath.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!node.Folders.TryGetValue(segment, out node))
                {
                    return null;
                }
            }

            return node;
        }

        public static int Aggregate(Node node, string extension)
        {
            int result = 0;
            foreach (KeyValuePair<string, byte[]> file in node.Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (file.Key.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    result = (result * 31) + file.Value[0];
                }
            }

            foreach (KeyValuePair<string, Node> folder in node.Folders.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                result = (result * 31) + Aggregate(folder.Value, extension);
            }

            return result;
        }

        public sealed class Node
        {
            public Dictionary<string, Node> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}
