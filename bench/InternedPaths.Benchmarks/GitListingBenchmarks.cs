using System.Runtime.CompilerServices;
using System.Text;
using BenchmarkDotNet.Attributes;

namespace InternedPaths.Benchmarks;

/// <summary>
/// Builds a path-to-content-hash map from <c>git ls-files -z -s</c> output (<c>mode hash stage\tpath\0</c>, UTF-8,
/// sorted by path), the usual starting point for a build graph.
/// </summary>
[MemoryDiagnoser]
public class GitListingBenchmarks
{
    private const int FileCount = 100_000;

    private byte[] _listing = [];
    private string _root = string.Empty;

    /// <summary>Whether directories reuse the same file names (typical) or every name is unique (worst case).</summary>
    [Params(false, true)]
    public bool SharedNames { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _root = SamplePaths.Root;
        var random = new Random(7);
        var hash = new byte[20];
        string[] paths = new string[FileCount];
        for (int i = 0; i < FileCount; i++)
        {
            int directory = i / 40;
            string name = SharedNames ? $"File{i % 40}.cs" : $"File{i}.cs";
            paths[i] = $"src/Component{directory % 211}/Area{directory / 211}/{name}";
        }

        Array.Sort(paths, StringComparer.Ordinal);
        var listing = new StringBuilder();
        foreach (string path in paths)
        {
            random.NextBytes(hash);
            listing.Append("100644 ").Append(Convert.ToHexStringLower(hash)).Append(" 0\t").Append(path).Append('\0');
        }

        _listing = Encoding.UTF8.GetBytes(listing.ToString());
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = FileCount, Description = "Dictionary<string, byte[]> (per file)")]
    public int StringDictionary()
    {
        var hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<byte> remaining = _listing;
        while (TryReadEntry(ref remaining, out ReadOnlySpan<byte> hex, out ReadOnlySpan<byte> path))
        {
            string key = Path.Combine(_root, Encoding.UTF8.GetString(path).Replace('/', Path.DirectorySeparatorChar));
            byte[] value = new byte[20];
            Convert.FromHexString(hex, value, out _, out _);
            hashes[key] = value;
        }

        return hashes.Count;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathTable.Combine + PathMap (per file)")]
    public int TableCombine()
    {
        var table = new PathTable();
        PathId root = table.GetOrAdd(_root);
        var hashes = new PathMap<Sha1>(table);
        ReadOnlySpan<byte> remaining = _listing;
        while (TryReadEntry(ref remaining, out ReadOnlySpan<byte> hex, out ReadOnlySpan<byte> path))
        {
            ref Sha1 value = ref hashes.GetValueRefOrAddDefault(table.Combine(root, path), out _);
            Convert.FromHexString(hex, value, out _, out _);
        }

        return hashes.Count;
    }

    [Benchmark(OperationsPerInvoke = FileCount, Description = "PathInserter + PathMap (per file)")]
    public int TableInserter()
    {
        var table = new PathTable();
        PathInserter inserter = table.CreateInserter(table.GetOrAdd(_root));
        var hashes = new PathMap<Sha1>(table);
        ReadOnlySpan<byte> remaining = _listing;
        while (TryReadEntry(ref remaining, out ReadOnlySpan<byte> hex, out ReadOnlySpan<byte> path))
        {
            ref Sha1 value = ref hashes.GetValueRefOrAddDefault(inserter.Add(path), out _);
            Convert.FromHexString(hex, value, out _, out _);
        }

        return hashes.Count;
    }

    private static bool TryReadEntry(ref ReadOnlySpan<byte> remaining, out ReadOnlySpan<byte> hex, out ReadOnlySpan<byte> path)
    {
        int end = remaining.IndexOf((byte)0);
        if (end < 0)
        {
            hex = path = default;
            return false;
        }

        ReadOnlySpan<byte> entry = remaining[..end];
        remaining = remaining[(end + 1)..];
        int tab = entry.IndexOf((byte)'\t');
        hex = entry.Slice(entry.IndexOf((byte)' ') + 1, 40);
        path = entry[(tab + 1)..];
        return true;
    }

    [InlineArray(20)]
    private struct Sha1
    {
        private byte _element0;
    }
}
