using System.Text;

namespace InternedPaths.Tests;

public class ParsingTests
{
    [Theory]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData(@"c:/a//b/", @"C:\a\b")]
    [InlineData(@"C:\a\.\b\..\c", @"C:\a\c")]
    [InlineData(@"C:\..\..\a", @"C:\a")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\a\..", @"C:\")]
    [InlineData(@"\\server\share\dir\", @"\\server\share\dir")]
    [InlineData(@"//server/share", @"\\server\share\")]
    [InlineData(@"\\server\share\..\..", @"\\server\share\")]
    [InlineData(@"\\?\C:\a\b", @"C:\a\b")]
    [InlineData(@"\??\C:\a", @"C:\a")]
    [InlineData(@"\\.\C:\a", @"C:\a")]
    [InlineData(@"\\?\UNC\server\share\x", @"\\server\share\x")]
    [InlineData(@"C:\a\b. . ", @"C:\a\b")]
    [InlineData(@"C:\a\b.\", @"C:\a\b")]
    [InlineData(@"C:\a. \...\b", @"C:\a\b")]
    [InlineData(@"C:\a\b\..", @"C:\a")]
    public void WindowsPathsAreNormalized(string input, string expected)
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);

        PathId id = table.GetOrAdd(input);

        Assert.Equal(expected, table.GetString(id));
        Assert.Equal(id, table.GetOrAdd(expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"a\b")]
    [InlineData("C:")]
    [InlineData("C:foo")]
    [InlineData(@"\foo")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"\\server\\share")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"\\?\Volume{0}\x")]
    [InlineData(@"C:\a|b")]
    [InlineData(@"C:\a:b")]
    [InlineData("C:\\a\0b")]
    public void InvalidWindowsPathsAreRejected(string input)
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);

        Assert.False(table.TryGetOrAdd(input, out PathId id));
        Assert.False(id.IsValid);
        Assert.Throws<ArgumentException>(() => table.GetOrAdd(input));
    }

    [Theory]
    [InlineData("/a//b/./c/../d/", "/a/b/d")]
    [InlineData("/", "/")]
    [InlineData("//", "/")]
    [InlineData("/..", "/")]
    [InlineData(@"/a\b", @"/a\b")]
    [InlineData("/a/b. ", "/a/b. ")]
    [InlineData("/a:b|c", "/a:b|c")]
    public void UnixPathsAreNormalized(string input, string expected)
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);

        Assert.Equal(expected, table.GetString(table.GetOrAdd(input)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData(@"C:\a")]
    [InlineData("/a\0b")]
    public void InvalidUnixPathsAreRejected(string input)
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);

        Assert.False(table.TryGetOrAdd(input, out _));
    }

    [Fact]
    public void CaseInsensitiveTablePreservesFirstCasing()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);

        PathId first = table.GetOrAdd(@"C:\Foo\Bar.TXT");
        PathId second = table.GetOrAdd(@"c:\FOO\bar.txt");

        Assert.Equal(first, second);
        Assert.Equal(@"C:\Foo\Bar.TXT", table.GetString(second));
        Assert.Equal(3, table.Count);
    }

    [Fact]
    public void CaseSensitiveTableKeepsDistinctCasings()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);

        Assert.NotEqual(table.GetOrAdd("/Foo"), table.GetOrAdd("/foo"));
    }

    [Theory]
    [InlineData("i", "\u0131")]
    [InlineData("k", "\u212A")]
    [InlineData("s", "\u017F")]
    [InlineData("\u00E9", "\u00C9")]
    [InlineData("a", "A")]
    public void IgnoreCaseEqualityMatchesOrdinalIgnoreCase(string ascii, string other)
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: true);

        PathId x = table.GetOrAdd("/" + ascii);
        PathId y = table.GetOrAdd("/" + other);

        Assert.Equal(string.Equals(ascii, other, StringComparison.OrdinalIgnoreCase), x == y);
    }

    [Fact]
    public void NonAsciiComponentsRoundTrip()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        const string Path = @"C:\Ünïcödé\日本語\file😀.txt";

        PathId id = table.GetOrAdd(Path);

        Assert.Equal(Path, table.GetString(id));
        Assert.Equal(id, table.GetOrAdd(@"c:\üNÏCÖDÉ\日本語\FILE😀.TXT"));

        var utf8 = new byte[table.GetUtf8Length(id)];
        Assert.True(table.TryFormatUtf8(id, utf8, out int written));
        Assert.Equal(Encoding.UTF8.GetBytes(Path), utf8[..written]);
    }

    [Fact]
    public void LongComponentsRoundTrip()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        string ascii = "/" + new string('a', 10_000) + "/x";
        string utf16 = "/" + new string('é', 5_000);

        Assert.Equal(ascii, table.GetString(table.GetOrAdd(ascii)));
        Assert.Equal(utf16, table.GetString(table.GetOrAdd(utf16)));
    }

    [Fact]
    public void OverlongPathsAreRejected()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId parent = table.GetOrAdd("/" + new string('a', PathTable.MaxPathLength - 3));

        Assert.Equal("/" + new string('a', PathTable.MaxPathLength - 3) + "/b", table.GetString(table.GetOrAddChild(parent, "b")));
        Assert.Throws<PathTooLongException>(() => table.GetOrAddChild(parent, "bc"));
    }

    [Fact]
    public void OverlongPathsAddNothing()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId root = table.GetOrAdd(@"C:\");
        string overlong = @"C:\keep\" + new string('z', PathTable.MaxPathLength);
        PathTableStatistics before = table.GetStatistics();

        Assert.False(table.TryGetOrAdd(overlong, out PathId id));
        Assert.False(id.IsValid);
        Assert.False(table.TryCombine(root, overlong.AsSpan(3), out _));
        Assert.Throws<PathTooLongException>(() => table.GetOrAdd(overlong));
        Assert.Throws<PathTooLongException>(() => table.Combine(root, overlong.AsSpan(3)));
        Assert.Throws<PathTooLongException>(() => table.GetOrAddChild(root, new string('z', PathTable.MaxPathLength)));
        Assert.False(table.TryGetOrAdd(@"\\" + new string('s', PathTable.MaxPathLength) + @"\share", out _));
        Assert.Equal(before, table.GetStatistics());

        // ".." is resolved before the length check.
        Assert.True(table.TryGetOrAdd(overlong + @"\..", out PathId keep));
        Assert.Equal(@"C:\keep", table.GetString(keep));
    }

    [Fact]
    public void ManySegmentsAndLongRootsRoundTrip()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        string deep = @"C:\" + string.Join(@"\", Enumerable.Range(0, 301).Select(i => i % 7 == 6 ? ".." : "d" + i));
        string expected = @"C:\" + string.Join(@"\", Enumerable.Range(0, 301).Where(i => i % 7 < 5).Select(i => "d" + i));
        string unc = @"\\" + new string('s', 200) + @"\" + new string('h', 200) + @"\x";

        PathId deepId = table.GetOrAdd(deep);

        Assert.Equal(expected, table.GetString(deepId));
        Assert.True(table.TryGet(deep, out PathId found));
        Assert.Equal(deepId, found);
        Assert.Equal(unc, table.GetString(table.GetOrAdd(unc)));
    }

    [Theory]
    [InlineData(@"C:\a\x\..\b")]
    [InlineData(@"C:\a\x\y\..\..\b")]
    [InlineData(@"C:\x\..\a\b\c\..")]
    [InlineData(@"C:\..\x\..\a\.\b")]
    public void LookupResolvesDotDotThroughMissingComponents(string query)
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId existing = table.GetOrAdd(@"C:\a\b");

        Assert.True(table.TryGet(query, out PathId found));
        Assert.Equal(existing, found);
        Assert.Equal(existing, table.Combine(table.GetOrAdd(@"C:\"), query.AsSpan(3)));
        Assert.Equal(3, table.Count);
        Assert.False(table.TryGet(@"C:\a\x\y\..\b", out _));
    }

    [Fact]
    public void LookupDoesNotInsert()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId existing = table.GetOrAdd(@"C:\a\b");

        Assert.True(table.TryGet(@"c:/A/b/", out PathId found));
        Assert.Equal(existing, found);
        Assert.False(table.TryGet(@"C:\a\c", out _));
        Assert.False(table.TryGet(@"D:\a", out _));
        Assert.Equal(3, table.Count);
    }

    [Fact]
    public void DotDotDoesNotInsertSkippedComponents()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);

        table.GetOrAdd(@"C:\a\..\b");

        Assert.False(table.TryGet(@"C:\a", out _));
        Assert.Equal(2, table.Count);
    }

    [Fact]
    public void TryFormatReportsShortBuffer()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId id = table.GetOrAdd("/abc/def");

        Assert.False(table.TryFormat(id, new char[7], out int written));
        Assert.Equal(0, written);

        var buffer = new char[8];
        Assert.True(table.TryFormat(id, buffer, out written));
        Assert.Equal("/abc/def", new string(buffer, 0, written));
    }

    [Fact]
    public void ForeignIdsAreRejected()
    {
        var small = new PathTable(PathStyle.Unix, ignoreCase: false);
        var large = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId foreign = large.GetOrAdd("/a/b/c/d");

        Assert.Throws<ArgumentException>(() => small.GetString(foreign));
        Assert.Throws<ArgumentException>(() => small.GetParent(new PathId(-1)));
        Assert.Throws<ArgumentException>(() => small.TryFormatUtf8(new PathId(-1), new byte[16], out _));
        Assert.Throws<ArgumentException>(() => small.Compare(new PathId(-1), PathId.Invalid));
        Assert.Throws<ArgumentException>(() => small.Compare(foreign, foreign));
        Assert.Equal(string.Empty, small.GetString(PathId.Invalid));
        Assert.Equal(0, small.Compare(PathId.Invalid, PathId.Invalid));
    }
}
