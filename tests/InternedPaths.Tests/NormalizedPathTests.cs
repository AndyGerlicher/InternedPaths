using System.Text;

namespace InternedPaths.Tests;

public class NormalizedPathTests
{
    private readonly PathTable _table = new(PathStyle.Windows, ignoreCase: true);

    [Fact]
    public void ParseNavigateAndFormat()
    {
        NormalizedPath file = NormalizedPath.Parse(@"c:/src//repo/./file.cs", _table);

        Assert.Equal(@"C:\src\repo\file.cs", file.ToString());
        Assert.Equal(@"C:\src\repo", file.Parent.ToString());
        Assert.Equal(@"C:\", file.Root.ToString());
        Assert.True(file.Root.IsRoot);
        Assert.True(file.Root.Parent.IsEmpty);
        Assert.Equal(".cs", file.Extension);
        Assert.Equal(file, file.Parent / "file.cs");
        Assert.Equal(file, file.Root.Combine("src", "repo", "FILE.CS"));
        Assert.Equal(@"repo\file.cs", file.GetRelativePathFrom(file.Parent.Parent));
        Assert.Equal($"[{file}]", $"[{file}]");
    }

    [Fact]
    public void EqualityIsPerTable()
    {
        var other = new PathTable(PathStyle.Windows, ignoreCase: true);
        NormalizedPath a = NormalizedPath.Parse(@"C:\x", _table);
        NormalizedPath b = NormalizedPath.Parse(@"c:\X\", _table);
        NormalizedPath c = NormalizedPath.Parse(@"C:\x", other);

        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.Throws<ArgumentException>(() => a.IsWithin(c));
        Assert.Throws<ArgumentException>(() => a.CompareTo(c));
    }

    [Fact]
    public void EmptyPathIsSafe()
    {
        NormalizedPath empty = default;

        Assert.True(empty.IsEmpty);
        Assert.Equal(string.Empty, empty.ToString());
        Assert.True(empty.Parent.IsEmpty);
        Assert.Empty(empty.Children);
        Assert.Empty(empty.Descendants);
        Assert.True(empty < NormalizedPath.Parse(@"C:\", _table));
        Assert.Throws<InvalidOperationException>(() => empty.Combine("x"));
    }

    [Fact]
    public void FormatsToUtf8()
    {
        NormalizedPath path = NormalizedPath.Parse(@"C:\naïve\file", _table);
        Span<byte> buffer = stackalloc byte[64];

        Assert.True(path.TryFormat(buffer, out int written, default, null));
        Assert.Equal(Encoding.UTF8.GetBytes(@"C:\naïve\file"), buffer[..written].ToArray());
    }

    [Fact]
    public void SupportsGenericParsing()
    {
        NormalizedPath parsed = ParseAs<NormalizedPath>(OperatingSystem.IsWindows() ? @"C:\generic" : "/generic");

        Assert.Same(PathTable.Default, parsed.Table);
        Assert.Equal(OperatingSystem.IsWindows() ? @"C:\generic" : "/generic", parsed.ToString());
    }

    [Fact]
    public void EnumeratesChildren()
    {
        NormalizedPath dir = NormalizedPath.Parse(@"C:\dir", _table);
        _ = dir / "a";
        _ = dir / @"b\c";

        Assert.Equal([@"C:\dir\a", @"C:\dir\b"], dir.Children.Select(p => p.ToString()).Order());
        Assert.Equal(3, dir.Descendants.Count());
    }

    private static T ParseAs<T>(string text)
        where T : ISpanParsable<T> => T.Parse(text.AsSpan(), null);
}
