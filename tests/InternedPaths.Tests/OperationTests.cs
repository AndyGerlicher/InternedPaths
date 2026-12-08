namespace InternedPaths.Tests;

public class OperationTests
{
    private readonly PathTable _windows = new(PathStyle.Windows, ignoreCase: true);
    private readonly PathTable _unix = new(PathStyle.Unix, ignoreCase: false);

    [Fact]
    public void NavigationProperties()
    {
        PathId file = _windows.GetOrAdd(@"C:\src\repo\file.cs");
        PathId repo = _windows.GetParent(file);

        Assert.Equal(@"C:\src\repo", _windows.GetString(repo));
        Assert.Equal(@"C:\", _windows.GetString(_windows.GetRoot(file)));
        Assert.Equal(4, _windows.GetDepth(file));
        Assert.Equal(@"C:\src\repo\file.cs".Length, _windows.GetLength(file));
        Assert.Equal("file.cs", _windows.GetName(file).ToString());
        Assert.True(_windows.GetName(file).Equals("FILE.CS"));
        Assert.True(_windows.IsRoot(_windows.GetRoot(file)));
        Assert.False(_windows.GetParent(_windows.GetRoot(file)).IsValid);
    }

    [Fact]
    public void IsWithinAndCommonAncestor()
    {
        PathId a = _windows.GetOrAdd(@"C:\src\a\x.cs");
        PathId b = _windows.GetOrAdd(@"C:\src\b\y.cs");
        PathId src = _windows.GetOrAdd(@"C:\src");
        PathId other = _windows.GetOrAdd(@"D:\src");

        Assert.True(_windows.IsWithin(a, src));
        Assert.True(_windows.IsWithin(src, src));
        Assert.False(_windows.IsWithin(src, a));
        Assert.False(_windows.IsWithin(other, src));
        Assert.Equal(src, _windows.GetCommonAncestor(a, b));
        Assert.Equal(PathId.Invalid, _windows.GetCommonAncestor(a, other));
    }

    [Theory]
    [InlineData(@"C:\a\b", @"C:\a\b\c\d", @"c\d")]
    [InlineData(@"C:\a\b\c", @"C:\a\x", @"..\..\x")]
    [InlineData(@"C:\a\b", @"C:\a", @"..")]
    [InlineData(@"C:\a", @"C:\a", ".")]
    [InlineData(@"C:\", @"C:\a\b", @"a\b")]
    [InlineData(@"C:\a\b", @"C:\", @"..\..")]
    [InlineData(@"C:\a", @"D:\b", @"D:\b")]
    public void RelativePaths(string from, string to, string expected)
    {
        Assert.Equal(expected, _windows.GetRelativePath(_windows.GetOrAdd(from), _windows.GetOrAdd(to)));
    }

    [Theory]
    [InlineData(@"C:\a\b", @"c\d", @"C:\a\b\c\d")]
    [InlineData(@"C:\a\b", @"..\..\..\x", @"C:\x")]
    [InlineData(@"C:\a\b", @"\x", @"C:\x")]
    [InlineData(@"\\s\sh\a", @"\x", @"\\s\sh\x")]
    [InlineData(@"C:\a\b", @"D:\x", @"D:\x")]
    [InlineData(@"C:\a\b", @"", @"C:\a\b")]
    [InlineData(@"C:\a\b", @"./c/../d/", @"C:\a\b\d")]
    public void CombineResolvesAgainstBase(string basePath, string relative, string expected)
    {
        PathId result = _windows.Combine(_windows.GetOrAdd(basePath), relative);

        Assert.Equal(expected, _windows.GetString(result));
    }

    [Fact]
    public void CombineRejectsDriveRelativePaths()
    {
        Assert.False(_windows.TryCombine(_windows.GetOrAdd(@"C:\a"), "D:foo", out _));
    }

    [Fact]
    public void IgnoreCaseOrderingMatchesOrdinalIgnoreCase()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: true);
        string[] names = ["a", "A", "b", "B_", "b_", "_", "[", "`", "{", "z", "Z", "aa", "aB", "Ab", "a.cs", "A.CS", "é", "É", "ab", "abc", "ABD", "~", "@"];
        PathId[] ids = [.. names.Select(n => table.GetOrAdd("/" + n))];

        foreach (PathId x in ids)
        {
            foreach (PathId y in ids)
            {
                string nameX = table.GetName(x).ToString();
                string nameY = table.GetName(y).ToString();
                Assert.Equal(Math.Sign(string.Compare(nameX, nameY, StringComparison.OrdinalIgnoreCase)), Math.Sign(table.Compare(x, y)));
            }
        }
    }

    [Fact]
    public void ComparisonIsComponentWise()
    {
        string[] paths = ["/b", "/a-b", "/a/b", "/a", "/a/a/z", "/A", "/a/c"];
        PathId[] ids = [.. paths.Select(p => _unix.GetOrAdd(p))];

        Array.Sort(ids, _unix.Comparer);

        // A directory sorts immediately before its descendants, unlike ordinal string order where "/a-b" < "/a/b".
        Assert.Equal(["/A", "/a", "/a/a/z", "/a/b", "/a/c", "/a-b", "/b"], ids.Select(_unix.GetString));
    }

    [Fact]
    public void Extensions()
    {
        PathId file = _windows.GetOrAdd(@"C:\a\archive.tar.gz");
        PathId dotFile = _windows.GetOrAdd(@"C:\a\.gitignore");
        PathId none = _windows.GetOrAdd(@"C:\a\README");

        Assert.Equal(".gz", _windows.GetExtension(file));
        Assert.Equal(".gitignore", _windows.GetExtension(dotFile));
        Assert.Equal(string.Empty, _windows.GetExtension(none));
        Assert.True(_windows.HasExtension(file, ".GZ"));
        Assert.True(_windows.HasExtension(file, "gz"));
        Assert.False(_windows.HasExtension(file, ".tar.gz"));
        Assert.True(_windows.HasExtension(none, ""));
        Assert.Equal(@"C:\a\archive.tar.zip", _windows.GetString(_windows.ChangeExtension(file, ".zip")));
        Assert.Equal(@"C:\a\archive.tar", _windows.GetString(_windows.ChangeExtension(file, "")));
        Assert.Equal(@"C:\a\README.md", _windows.GetString(_windows.ChangeExtension(none, "md")));
        Assert.Throws<ArgumentException>(() => _windows.ChangeExtension(_windows.GetRoot(file), ".x"));
    }

    [Fact]
    public void GetOrAddChildValidatesComponent()
    {
        PathId root = _windows.GetOrAdd(@"C:\");

        Assert.Equal(@"C:\x", _windows.GetString(_windows.GetOrAddChild(root, "x")));
        Assert.Throws<ArgumentException>(() => _windows.GetOrAddChild(root, @"a\b"));
        Assert.Throws<ArgumentException>(() => _windows.GetOrAddChild(root, ".."));
        Assert.Throws<ArgumentException>(() => _windows.GetOrAddChild(root, ""));
        Assert.Throws<ArgumentException>(() => _windows.GetOrAddChild(root, "trailing."));
        Assert.True(_windows.TryGetChild(root, "X", out PathId child));
        Assert.Equal(@"C:\x", _windows.GetString(child));
        Assert.False(_windows.TryGetChild(root, "y", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SortedChildrenMatchComparerOrder(bool ignoreCase)
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase);
        string[] ascii = ["b", "B_", "a.cs", "A.CS2", "_x", "[", "`", "{", "Zed", "zed2", "file10", "file9", "File1", "LongCommonPrefixB", "longcommonprefix", "LONGCOMMONPREFIXa", "LongCommo"];
        foreach (string name in ascii)
        {
            table.GetOrAdd("/ascii/" + name);
            table.GetOrAdd("/mixed/" + name);
        }

        table.GetOrAdd("/mixed/é");
        table.GetOrAdd("/mixed/Ünï");

        foreach (string dir in new[] { "/ascii", "/mixed" })
        {
            PathId parent = table.GetOrAdd(dir);
            PathId[] expected = [.. table.EnumerateChildren(parent)];
            Array.Sort(expected, table.Comparer);

            Assert.Equal(expected, table.GetSortedChildren(parent));
        }

        Assert.Empty(table.GetSortedChildren(table.GetOrAdd("/ascii/b")));
    }

    [Fact]
    public void EnumeratesChildrenAndDescendants()
    {
        string[] paths = ["/r/a/1", "/r/a/2", "/r/b", "/r/c/d/e", "/s/x"];
        foreach (string path in paths)
        {
            _unix.GetOrAdd(path);
        }

        PathId r = _unix.GetOrAdd("/r");

        var children = new List<string>();
        foreach (PathId child in _unix.EnumerateChildren(r))
        {
            children.Add(_unix.GetString(child));
        }

        var descendants = new List<string>();
        foreach (PathId descendant in _unix.EnumerateDescendants(r))
        {
            descendants.Add(_unix.GetString(descendant));
        }

        Assert.Equal(["/r/a", "/r/b", "/r/c"], children.Order());
        Assert.Equal(["/r/a", "/r/a/1", "/r/a/2", "/r/b", "/r/c", "/r/c/d", "/r/c/d/e"], descendants.Order());
        Assert.Empty(_unix.EnumerateDescendants(_unix.GetOrAdd("/r/b")));
        Assert.Single(_unix.EnumerateRoots());
    }

    [Fact]
    public void ConcurrentInsertsConverge()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        string[] paths = [.. Enumerable.Range(0, 20_000).Select(i => $@"C:\root\d{i % 97}\s{i % 13}\file{i}.cs")];
        var results = new PathId[Environment.ProcessorCount][];

        Parallel.For(0, results.Length, worker =>
        {
            var ids = new PathId[paths.Length];
            for (int n = 0; n < paths.Length; n++)
            {
                int rotated = (n + (worker * 1237)) % paths.Length;
                int i = worker % 2 == 0 ? rotated : paths.Length - 1 - rotated;
                ids[i] = table.GetOrAdd(worker % 2 == 0 ? paths[i] : paths[i].ToUpperInvariant());
            }

            results[worker] = ids;
        });

        foreach (PathId[] ids in results)
        {
            Assert.Equal(results[0], ids);
        }

        for (int i = 0; i < paths.Length; i++)
        {
            Assert.Equal(paths[i], table.GetString(results[0][i]), ignoreCase: true);
        }

        // C:\, root, 97 d*, every distinct (d, s) pair, and one node per file.
        int pairs = paths.Select((_, i) => (i % 97, i % 13)).Distinct().Count();
        Assert.Equal(2 + 97 + pairs + paths.Length, table.Count);
    }

    [Fact]
    public void ManyPathsGrowStorage()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        var ids = new PathId[200_000];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = table.GetOrAdd($"/data/{i % 1000}/item-{i}");
        }

        for (int i = 0; i < ids.Length; i++)
        {
            Assert.True(table.TryGet($"/data/{i % 1000}/item-{i}", out PathId found));
            Assert.Equal(ids[i], found);
        }

        Assert.Equal($"/data/{199_999 % 1000}/item-199999", table.GetString(ids[^1]));
        PathTableStatistics stats = table.GetStatistics();
        Assert.Equal(table.Count, stats.PathCount);
        Assert.True(stats.AllocatedBytes > stats.AtomTextBytes);
    }
}
