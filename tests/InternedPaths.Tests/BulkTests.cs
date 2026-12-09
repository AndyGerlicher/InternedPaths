using System.Text;

namespace InternedPaths.Tests;

public class BulkTests
{
    [Theory]
    [InlineData(PathStyle.Windows, true)]
    [InlineData(PathStyle.Unix, false)]
    public void InserterMatchesCombine(PathStyle style, bool ignoreCase)
    {
        var table = new PathTable(style, ignoreCase);
        var reference = new PathTable(style, ignoreCase);
        string root = style == PathStyle.Windows ? @"C:\repo" : "/repo";
        PathInserter inserter = table.CreateInserter(table.GetOrAdd(root));
        PathId referenceBase = reference.GetOrAdd(root);
        string[] parts = ["src", "Src", "a", "b.cs", ".", "..", "", "x.", "é", "c:"];
        string[] prefixes = ["", "", "", "/", style == PathStyle.Windows ? @"D:\" : "/abs/"];
        var random = new Random(42);
        var inputs = new List<string>();
        for (int i = 0; i < 5_000; i++)
        {
            int count = random.Next(0, 6);
            var builder = new StringBuilder(prefixes[random.Next(prefixes.Length)]);
            for (int j = 0; j < count; j++)
            {
                builder.Append(parts[random.Next(parts.Length)]).Append(j < count - 1 || random.Next(4) == 0 ? "/" : "");
            }

            inputs.Add(builder.ToString());
        }

        // Unsorted, then sorted (where prefix reuse kicks in), then sorted again (every path already exists).
        string[] sorted = [.. inputs.Order(StringComparer.Ordinal)];
        foreach (IEnumerable<string> pass in new IEnumerable<string>[] { inputs, sorted, sorted })
        {
            foreach (string input in pass)
            {
                bool expectedOk = reference.TryCombine(referenceBase, input, out PathId expected);
                bool actualOk = inserter.TryAdd(input, out PathId actual);

                Assert.Equal(expectedOk, actualOk);
                Assert.Equal(expectedOk ? reference.GetString(expected) : "", actualOk ? table.GetString(actual) : "");
            }
        }

        Assert.Equal(reference.Count, table.Count);
    }

    [Fact]
    public void InserterAddsNothingForRejectedInput()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathInserter inserter = table.CreateInserter(table.GetOrAdd("/r"));
        inserter.Add("a/b");
        int count = table.Count;

        Assert.False(inserter.TryAdd("a/new/" + new string('z', PathTable.MaxPathLength), out _));
        Assert.Throws<PathTooLongException>(() => inserter.Add("a/new/" + new string('z', PathTable.MaxPathLength)));
        Assert.False(inserter.TryAdd("a/new/x\0y", out _));
        Assert.Equal("/r/a/c", table.GetString(inserter.Add("a/skipped/../c")));
        Assert.Equal(count + 1, table.Count);
        Assert.False(table.TryGet("/r/a/skipped", out _));
    }

    [Fact]
    public void Utf8InputMatchesUtf16()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        const string Path = @"C:\Ünïcödé\日本語\file😀.txt";
        byte[] utf8 = Encoding.UTF8.GetBytes(Path);
        PathId id = table.GetOrAdd(Path);

        Assert.Equal(id, table.GetOrAdd(utf8));
        Assert.True(table.TryGet(Encoding.UTF8.GetBytes(Path.ToUpperInvariant()), out PathId found));
        Assert.Equal(id, found);
        Assert.Equal(id, table.Combine(table.GetOrAdd(@"C:\"), "Ünïcödé/日本語/file😀.txt"u8));
        Assert.Equal(id, table.CreateInserter(table.GetOrAdd(@"C:\Ünïcödé")).Add("日本語/file😀.txt"u8));
        string hostPath = OperatingSystem.IsWindows() ? @"C:\Ünïcödé\file😀.txt" : "/Ünïcödé/file😀.txt";
        Assert.Equal(hostPath, ParseUtf8<NormalizedPath>(Encoding.UTF8.GetBytes(hostPath)).ToString());

        byte[] invalid = [(byte)'C', (byte)':', (byte)'\\', 0xFF];
        Assert.False(table.TryGetOrAdd(invalid, out _));
        Assert.False(table.CreateInserter(id).TryAdd(invalid.AsSpan(3), out _));
        Assert.Throws<ArgumentException>(() => table.GetOrAdd(invalid));
    }

    [Theory]
    [InlineData(PathStyle.Windows, true)]
    [InlineData(PathStyle.Windows, false)]
    [InlineData(PathStyle.Unix, false)]
    public void LookupMatchesTryGet(PathStyle style, bool ignoreCase)
    {
        var table = new PathTable(style, ignoreCase);
        string root = style == PathStyle.Windows ? @"C:\repo" : "/repo";
        PathId rootId = table.GetOrAdd(root);
        string[] parts = ["src", "Src", "ab", "abc", "AB", "d", "x.cs", ".", "..", "", "x.", "x ", "...", "é", "É", "c:", "a\0b", "a\\b", "missing"];
        string[] prefixes = ["", "", "", "", "/", "\\", root + "/", style == PathStyle.Windows ? @"D:\" : "/abs/", @"\\?\C:\repo\", "C:"];
        var random = new Random(42);
        var inputs = new List<string>();
        for (int i = 0; i < 5_000; i++)
        {
            int count = random.Next(0, 6);
            var builder = new StringBuilder(prefixes[random.Next(prefixes.Length)]);
            for (int j = 0; j < count; j++)
            {
                builder.Append(parts[random.Next(parts.Length)]);
                if (j < count - 1 || random.Next(4) == 0)
                {
                    builder.Append(random.Next(2) == 0 ? '/' : '\\');
                }
            }

            inputs.Add(builder.ToString());
        }

        // Half of the inputs exist, so lookups hit and miss in every order.
        for (int i = 0; i < inputs.Count; i += 2)
        {
            table.TryCombine(rootId, inputs[i], out _);
        }

        string[] sorted = [.. inputs.Order(StringComparer.Ordinal)];
        AssertLookupMatches(table, rootId, [.. inputs, .. sorted, .. sorted.Reverse(), .. sorted]);
    }

    [Fact]
    public void LookupMatchesTryGetForAdversarialSequences()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId rootId = table.GetOrAdd(@"C:\repo");
        foreach (string path in new[] { @"src\ab", @"src\abc\d", @"src\abc\d\e.cs", @"src\x\y", @"out\bin\a.dll" })
        {
            table.Combine(rootId, path);
        }

        AssertLookupMatches(table, rootId,
        [
            @"src\ab", @"src\abc\d", @"src\abc", @"src\ab", @"src\a", @"src\abc\d\e.cs", @"src\abc\d\e.c", @"src\abc\d\e.csx",
            @"SRC\ABC\D", @"src\ABC\d\E.CS", @"Src\abc\d", @"src/abc/d", @"src\\abc//d\", @"src\abc\.\d", @"src\abc.\d ",
            @"src\abc\..\ab", @"src\abc\d\..\..\x\y", @"src\abc\missing\..\d", @"src\missing\..\abc\d", @"src\abc\d\..\..\..\..",
            @"src\abc\missing", @"src\abc\missing\deeper\file", @"src\abc\d", @"src\abc\missing\..", @"src\abc\miss",
            @"src\abc\d\e.cs", @"src\abc\", @"src\abc\d\e.cs\", @"src", @"", @".", @"..", @"src\abc\d|", @"src\abc\d\e:cs",
            @"\repo\src\ab", @"C:\repo\src\ab", @"c:/REPO/src/abc", @"C:src", @"\\?\C:\repo\src\x\y", @"src\x\y", @"src\x",
            @"out\bin\b.dll", @"out\bin\a.dll", @"out\obj\a.dll", @"out\bin\a.dll", @"out\bin", @"out\bin\a.dll\x",
            @"src\abc\d\" + new string('z', PathTable.MaxPathLength), @"src\abc\d\e.cs",
        ]);
    }

    [Fact]
    public void LookupFindsPathsAddedAfterAMiss()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId rootId = table.GetOrAdd("/repo");
        PathId existing = table.Combine(rootId, "src/a/b.cs");
        PathLookup lookup = table.CreateLookup(rootId);

        Assert.True(lookup.TryGet("src/a/b.cs", out PathId found));
        Assert.Equal(existing, found);
        Assert.False(lookup.TryGet("src/a/new/c.cs", out _));
        Assert.False(lookup.TryGet("src/a/new/c.cs", out _));
        Assert.False(lookup.TryGet("src/a/new/d.cs", out _));

        PathId added = table.Combine(rootId, "src/a/new/c.cs");
        Assert.True(lookup.TryGet("src/a/new/c.cs", out found));
        Assert.Equal(added, found);
        Assert.True(lookup.TryGet("src/a/new", out found));
        Assert.Equal(table.GetParent(added), found);
        Assert.False(lookup.TryGet("src/a/new/d.cs", out _));

        added = table.Combine(rootId, "src/a/new/d.cs");
        Assert.True(lookup.TryGet("src/a/new/d.cs"u8, out found));
        Assert.Equal(added, found);
    }

    [Fact]
    public void LookupUtf8MatchesUtf16()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId rootId = table.GetOrAdd(@"C:\Ünïcödé");
        PathId id = table.Combine(rootId, "日本語/file😀.txt");
        int count = table.Count;
        PathLookup lookup = table.CreateLookup(rootId);

        Assert.True(lookup.TryGet("日本語/file😀.txt"u8, out PathId found));
        Assert.Equal(id, found);
        Assert.True(lookup.TryGet(Encoding.UTF8.GetBytes(@"日本語\FILE😀.TXT"), out found));
        Assert.Equal(id, found);
        Assert.False(lookup.TryGet([.. "日本語/"u8, 0xFF], out found));
        Assert.Equal(default, found);
        Assert.False(lookup.TryGet([.. "日本語/file"u8, 0xF0, 0x9F], out _));
        Assert.True(lookup.TryGet("日本語/file😀.txt"u8, out found));
        Assert.Equal(id, found);
        Assert.Equal(count, table.Count);
    }

    /// <summary>
    /// Checks every input against <see cref="PathTable.TryGet(PathId, ReadOnlySpan{char}, out PathId)"/> in order, with
    /// one lookup for UTF-16 and one for UTF-8 input, and checks that nothing is added.
    /// </summary>
    private static void AssertLookupMatches(PathTable table, PathId basePath, IEnumerable<string> inputs)
    {
        int count = table.Count;
        PathLookup lookup = table.CreateLookup(basePath);
        PathLookup utf8Lookup = table.CreateLookup(basePath);
        foreach (string input in inputs)
        {
            bool expectedOk = table.TryGet(basePath, input, out PathId expected);
            bool actualOk = lookup.TryGet(input, out PathId actual);
            bool utf8Ok = utf8Lookup.TryGet(Encoding.UTF8.GetBytes(input), out PathId utf8Actual);

            Assert.True(expectedOk == actualOk && expected == actual, $"UTF-16 '{input}': expected {expectedOk} {expected}, got {actualOk} {actual}");
            Assert.True(expectedOk == utf8Ok && expected == utf8Actual, $"UTF-8 '{input}': expected {expectedOk} {expected}, got {utf8Ok} {utf8Actual}");
        }

        Assert.Equal(count, table.Count);
    }

    [Fact]
    public void PathMapStoresValuesByPath()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        var map = new PathMap<int>(table);
        PathId[] ids = [.. Enumerable.Range(0, 3 * PathMap<int>.ChunkSize).Select(i => table.GetOrAdd($"/f{i}"))];

        // Leave the middle chunk empty to exercise enumeration across a missing chunk.
        PathId[] selected = [ids[0], ids[5], ids[^1], ids[^2]];
        foreach (PathId id in selected)
        {
            map[id] = id.Value * 10;
        }

        Assert.False(map.TryAdd(ids[5], 1));
        Assert.True(map.TryAdd(ids[6], 60));
        Assert.True(map.Remove(ids[6]));
        Assert.False(map.Remove(ids[6]));
        Assert.Equal(4, map.Count);
        Assert.Equal(ids[5].Value * 10, map[ids[5]]);
        Assert.False(map.ContainsKey(ids[1]));
        Assert.Throws<KeyNotFoundException>(() => map[ids[1]]);
        Assert.Equal(selected.Order(Comparer<PathId>.Create((x, y) => x.Value.CompareTo(y.Value))), map.Keys);
        Assert.All(map, entry => Assert.Equal(entry.Key.Value * 10, entry.Value));

        ref int value = ref map.GetValueRefOrAddDefault(ids[1], out bool exists);
        Assert.False(exists);
        value = 7;
        Assert.Equal(7, map[ids[1]]);

        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (KeyValuePair<PathId, int> entry in map)
            {
                map[ids[2]] = 0;
            }
        });
        Assert.Throws<ArgumentException>(() => map[new PathId(table.Count + 1)] = 1);
    }

    [Fact]
    public void PathSetTracksMembership()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        var set = new PathSet(table);
        PathId[] ids = [.. Enumerable.Range(0, 3 * PathSet.ChunkSize).Select(i => table.GetOrAdd($"/f{i}"))];

        // The middle chunk stays empty so enumeration skips a missing chunk.
        PathId[] selected = [ids[^1], ids[0], ids[63], ids[64], ids[^2]];
        foreach (PathId id in selected)
        {
            Assert.True(set.Add(id));
        }

        Assert.False(set.Add(ids[0]));
        Assert.Equal(5, set.Count);
        Assert.True(set.Contains(ids[64]));
        Assert.False(set.Contains(ids[65]));
        Assert.Equal(selected.OrderBy(id => id.Value), set);
        Assert.True(set.Remove(ids[63]));
        Assert.False(set.Remove(ids[63]));
        Assert.False(set.Contains(ids[63]));
        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (PathId id in set)
            {
                set.Add(ids[1]);
            }
        });
        Assert.Throws<ArgumentException>(() => set.Add(new PathId(table.Count + 1)));
        set.Clear();
        Assert.Empty(set);
    }

    private static T ParseUtf8<T>(byte[] text)
        where T : IUtf8SpanParsable<T> => T.Parse(text, null);
}
