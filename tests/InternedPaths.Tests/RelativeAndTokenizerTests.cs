using System.Text;

namespace InternedPaths.Tests;

public class RelativeAndTokenizerTests
{
    [Theory]
    [InlineData(PathStyle.Windows, true)]
    [InlineData(PathStyle.Unix, false)]
    public void RelativeFormattingAgreesAndRoundTrips(PathStyle style, bool ignoreCase)
    {
        var table = new PathTable(style, ignoreCase);
        string[] roots = style == PathStyle.Windows ? [@"C:\", @"D:\", @"\\srv\share\"] : ["/"];
        string[] names = ["a", "b", "ünï", "c.d", "日本"];
        var random = new Random(3);
        var ids = new List<PathId>();
        for (int i = 0; i < 400; i++)
        {
            string path = roots[random.Next(roots.Length)] + string.Join(table.Separator, Enumerable.Range(0, random.Next(0, 5)).Select(_ => names[random.Next(names.Length)]));
            ids.Add(table.GetOrAdd(path));
        }

        Span<char> chars = stackalloc char[512];
        Span<byte> bytes = stackalloc byte[1024];
        foreach (PathId from in ids)
        {
            foreach (PathId to in ids.Take(60))
            {
                string relative = table.GetRelativePath(from, to);

                Assert.Equal(relative.Length, table.GetRelativeLength(from, to));
                Assert.True(table.TryFormatRelative(from, to, chars, out int written));
                Assert.Equal(relative, chars[..written].ToString());
                Assert.True(table.TryFormatRelativeUtf8(from, to, bytes, out written));
                Assert.Equal(Encoding.UTF8.GetBytes(relative), bytes[..written].ToArray());
                Assert.Equal(to, table.Combine(from, relative));
                Assert.True(table.TryGet(from, relative, out PathId found));
                Assert.Equal(to, found);

                if (style == PathStyle.Windows)
                {
                    string slashed = table.GetRelativePath(from, to, '/');
                    Assert.Equal(relative.Replace('\\', '/'), slashed);
                    Assert.True(table.TryFormatRelativeUtf8(from, to, bytes, out written, '/'));
                    Assert.Equal(Encoding.UTF8.GetBytes(slashed), bytes[..written].ToArray());
                }
            }
        }
    }

    [Fact]
    public void RelativeFormattingReportsShortBuffersAndRejectsBadSeparators()
    {
        var unix = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId root = unix.GetOrAdd("/r");
        PathId file = unix.GetOrAdd("/r/a/b");

        Assert.False(unix.TryFormatRelative(root, file, new char[2], out int written));
        Assert.Equal(0, written);
        Assert.False(unix.TryFormatRelativeUtf8(root, file, new byte[2], out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => unix.GetRelativePath(root, file, '\\'));
    }

    [Fact]
    public void RelativeLookupNeverAdds()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathId root = table.GetOrAdd(@"C:\repo");
        PathId file = table.GetOrAdd(@"C:\repo\src\a.cs");
        int count = table.Count;

        Assert.True(table.TryGet(root, "SRC/./x/../A.CS", out PathId found));
        Assert.Equal(file, found);
        Assert.True(table.TryGet(root, "src/a.cs"u8, out found));
        Assert.Equal(file, found);
        Assert.False(table.TryGet(root, @"src\missing\a.cs", out _));
        Assert.False(table.TryGet(root, @"src\a|b", out _));
        Assert.Equal(count, table.Count);
    }

    [Fact]
    public void GetAncestorWalksToDepth()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId file = table.GetOrAdd("/cache/pkg/1.0/lib/a.dll");

        Assert.Equal("/", table.GetString(table.GetAncestor(file, 1)));
        Assert.Equal("/cache/pkg", table.GetString(table.GetAncestor(file, 3)));
        Assert.Equal(file, table.GetAncestor(file, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetAncestor(file, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetAncestor(file, 7));
    }

    [Fact]
    public void TokenizedTextIsPortableAcrossMachines()
    {
        // Two "machines" with the same logical roots in different places.
        var machineA = new PathTable(PathStyle.Windows, ignoreCase: true);
        var machineB = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathTokenizer a = Create(machineA, @"C:\e1", @"C:\e1\out", @"C:\Users\me\.nuget\packages");
        PathTokenizer b = Create(machineB, @"D:\work\enlistment", @"D:\work\enlistment\out", @"E:\nuget");

        (string A, string B, string Text)[] cases =
        [
            (@"C:\e1\src\Foo.cs", @"D:\work\enlistment\src\Foo.cs", @"src\Foo.cs"),
            (@"C:\e1\out\bin\Foo.dll", @"D:\work\enlistment\out\bin\Foo.dll", @"%Out%\bin\Foo.dll"),
            (@"C:\Users\me\.nuget\packages\xunit\2.0", @"E:\nuget\xunit\2.0", @"%NuGet%\xunit\2.0"),
            (@"C:\e1", @"D:\work\enlistment", "."),
            (@"C:\e1\out", @"D:\work\enlistment\out", "%Out%"),
            (@"C:\Windows\notepad.exe", @"C:\Windows\notepad.exe", @"C:\Windows\notepad.exe"),
        ];

        foreach ((string pathA, string pathB, string text) in cases)
        {
            PathId idA = machineA.GetOrAdd(pathA);
            Assert.Equal(text, a.GetString(idA));
            Assert.Equal(text, b.GetString(machineB.GetOrAdd(pathB)));
            Assert.Equal(text.Length, a.GetLength(idA));
            Assert.Equal(idA, a.Parse(text));
            Assert.Equal(pathB, machineB.GetString(b.Parse(text)), ignoreCase: true);

            byte[] utf8 = new byte[256];
            Assert.True(a.TryFormatUtf8(idA, utf8, out int written));
            Assert.Equal(Encoding.UTF8.GetBytes(text), utf8[..written]);
            Assert.Equal(idA, a.Parse(utf8.AsSpan(0, written)));
        }

        Assert.True(a.TryGetRoot(machineA.GetOrAdd(@"C:\e1\out\x"), out PathRoot root));
        Assert.Equal("Out", root.Name);
        Assert.False(a.TryGetRoot(machineA.GetOrAdd(@"C:\Windows"), out _));
    }

    [Fact]
    public void TokenizerParsingIsLenientAboutCaseSeparatorsAndDots()
    {
        var table = new PathTable(PathStyle.Windows, ignoreCase: true);
        PathTokenizer tokenizer = Create(table, @"C:\e1", @"C:\e1\out", @"C:\nuget");
        PathId file = table.GetOrAdd(@"C:\e1\out\bin\a.dll");

        Assert.Equal(file, tokenizer.Parse(@"%OUT%/bin\.\x\..\A.DLL"));
        Assert.Equal(file, tokenizer.Parse(@"%Out%\\bin\a.dll"));
        Assert.Equal(file, tokenizer.Parse(@"out\bin\a.dll"));
        Assert.Equal(file, tokenizer.Parse(@"C:/e1/out/bin/a.dll"));

        var slashed = new PathTokenizer(table, [new("", table.GetOrAdd(@"C:\e1")), new("Out", table.GetOrAdd(@"C:\e1\out"))], separator: '/');
        Assert.Equal("%Out%/bin/a.dll", slashed.GetString(file));
        Assert.Equal("src/x.cs", slashed.GetString(table.GetOrAdd(@"C:\e1\src\x.cs")));
        Assert.Equal(file, slashed.Parse("%Out%/bin/a.dll"));
    }

    [Fact]
    public void TokenizerRejectsInvalidTextAndNeverAddsOnLookup()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathTokenizer tokenizer = new(table, [new("Src", table.GetOrAdd("/src"))]);
        int count = table.Count;

        Assert.False(tokenizer.TryParse("%Unknown%/a", out _));
        Assert.False(tokenizer.TryParse("%Src", out _));
        Assert.False(tokenizer.TryParse("%Src%a", out _));
        Assert.False(tokenizer.TryParse("relative/without/default", out _));
        Assert.False(tokenizer.TryParse([0xFF], out _));
        Assert.Throws<ArgumentException>(() => tokenizer.Parse("%Unknown%"));
        Assert.False(tokenizer.TryGet("%Src%/new/file", out _));
        Assert.Equal(count, table.Count);
        Assert.True(tokenizer.TryParse("%src%/new/file"u8, out PathId added));
        Assert.Equal("/src/new/file", table.GetString(added));
        Assert.True(tokenizer.TryGet("%Src%/new/file", out PathId found));
        Assert.Equal(added, found);
    }

    [Fact]
    public void TokenizerValidatesRoots()
    {
        var table = new PathTable(PathStyle.Unix, ignoreCase: false);
        PathId x = table.GetOrAdd("/x");
        PathId y = table.GetOrAdd("/y");

        Assert.Throws<ArgumentException>(() => new PathTokenizer(table, [new("A", x), new("a", y)]));
        Assert.Throws<ArgumentException>(() => new PathTokenizer(table, [new("A", x), new("B", x)]));
        Assert.Throws<ArgumentException>(() => new PathTokenizer(table, [new("", x), new("", y)]));
        Assert.Throws<ArgumentException>(() => new PathTokenizer(table, [new("A%B", x)]));
        Assert.Throws<ArgumentException>(() => new PathTokenizer(table, [new("A", new PathId(999))]));
        Assert.Equal("/y/z", new PathTokenizer(table, []).GetString(table.GetOrAdd("/y/z")));
    }

    private static PathTokenizer Create(PathTable table, string enlistment, string output, string nuget) =>
        new(table, [new("", table.GetOrAdd(enlistment)), new("Out", table.GetOrAdd(output)), new("NuGet", table.GetOrAdd(nuget))]);
}
