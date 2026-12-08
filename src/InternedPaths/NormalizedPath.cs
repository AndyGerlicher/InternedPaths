using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace InternedPaths;

/// <summary>
/// A normalized absolute path interned in a <see cref="PathTable"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the ergonomic counterpart of <see cref="PathId"/>: it carries its table, so it formats, navigates and
/// compares without a table argument. Equality and hashing are O(1) integer operations; parent, depth and length are O(1).
/// </para>
/// <para>
/// Paths from different tables are never equal, and operations that relate two paths require them to share a table.
/// <see langword="default"/> is the empty path, which formats as an empty string.
/// </para>
/// </remarks>
[DebuggerDisplay("{ToString(),nq}")]
public readonly struct NormalizedPath :
    IEquatable<NormalizedPath>,
    IComparable<NormalizedPath>,
    IComparable,
    ISpanFormattable,
    IUtf8SpanFormattable,
    ISpanParsable<NormalizedPath>,
    IUtf8SpanParsable<NormalizedPath>,
    IEqualityOperators<NormalizedPath, NormalizedPath, bool>,
    IComparisonOperators<NormalizedPath, NormalizedPath, bool>
{
    private readonly PathTable? _table;
    private readonly int _id;

    /// <summary>
    /// Creates a path from a table and a handle obtained from that table.
    /// </summary>
    public NormalizedPath(PathTable table, PathId id)
    {
        ArgumentNullException.ThrowIfNull(table);
        _id = table.Validate(id);
        _table = table;
    }

    private NormalizedPath(PathTable table, int id)
    {
        _table = table;
        _id = id;
    }

    /// <summary>Gets the owning table, or <see langword="null"/> for the empty path.</summary>
    public PathTable? Table => _table;

    /// <summary>Gets the compact handle of this path in <see cref="Table"/>.</summary>
    public PathId Id => new(_id);

    /// <summary>Gets whether this is the empty path.</summary>
    public bool IsEmpty => _table is null;

    /// <summary>Gets whether this path is a root such as <c>C:\</c>, <c>\\server\share\</c> or <c>/</c>.</summary>
    public bool IsRoot => _table is not null && _table.IsRoot(Id);

    /// <summary>Gets the parent path, or the empty path for a root.</summary>
    public NormalizedPath Parent => Wrap(_table is null ? 0 : _table.GetParentIndex(_id));

    /// <summary>Gets the root of this path.</summary>
    public NormalizedPath Root => _table is null ? default : new(_table, _table.GetRoot(Id).Value);

    /// <summary>Gets the final component. For a root, this is the root text.</summary>
    public PathAtom Name => _table is null ? default : _table.GetName(Id);

    /// <summary>Gets the number of components; a root has depth 1.</summary>
    public int Depth => _table is null ? 0 : _table.GetDepth(Id);

    /// <summary>Gets the length of the formatted path in characters.</summary>
    public int Length => _table is null ? 0 : _table.GetLength(Id);

    /// <summary>Gets the extension of the final component including the period, or an empty string.</summary>
    public string Extension => _table is null ? string.Empty : _table.GetExtension(Id);

    /// <summary>Enumerates the known immediate children of this path.</summary>
    public ChildEnumerable Children => new(_table, _id);

    /// <summary>Enumerates all known descendants of this path, depth first.</summary>
    public DescendantEnumerable Descendants => new(_table, _id);

    /// <summary>Parses an absolute path into <see cref="PathTable.Default"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is not a valid absolute path.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public static NormalizedPath Parse(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Parse(path.AsSpan(), PathTable.Default);
    }

    /// <summary>Parses an absolute path into <paramref name="table"/> (or <see cref="PathTable.Default"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is not a valid absolute path.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public static NormalizedPath Parse(ReadOnlySpan<char> path, PathTable? table = null)
    {
        table ??= PathTable.Default;
        return new(table, table.GetOrAdd(path).Value);
    }

    /// <summary>Parses an absolute path into <paramref name="table"/> (or <see cref="PathTable.Default"/>).</summary>
    public static bool TryParse(ReadOnlySpan<char> path, out NormalizedPath result, PathTable? table = null)
    {
        table ??= PathTable.Default;
        if (table.TryGetOrAdd(path, out PathId id))
        {
            result = new(table, id.Value);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Finds an existing path in <paramref name="table"/> without adding anything.</summary>
    public static bool TryGet(ReadOnlySpan<char> path, PathTable table, out NormalizedPath result)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.TryGet(path, out PathId id))
        {
            result = new(table, id.Value);
            return true;
        }

        result = default;
        return false;
    }

    /// <inheritdoc/>
    static NormalizedPath IParsable<NormalizedPath>.Parse(string s, IFormatProvider? provider) => Parse(s);

    /// <inheritdoc/>
    static bool IParsable<NormalizedPath>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out NormalizedPath result)
    {
        if (s is null)
        {
            result = default;
            return false;
        }

        return TryParse(s.AsSpan(), out result);
    }

    /// <inheritdoc/>
    static NormalizedPath ISpanParsable<NormalizedPath>.Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => Parse(s);

    /// <inheritdoc/>
    static bool ISpanParsable<NormalizedPath>.TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out NormalizedPath result) =>
        TryParse(s, out result);

    /// <summary>Parses an absolute UTF-8 path into <paramref name="table"/> (or <see cref="PathTable.Default"/>).</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Path"/> is not valid UTF-8 or not a valid absolute path.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public static NormalizedPath Parse(ReadOnlySpan<byte> utf8Path, PathTable? table = null)
    {
        table ??= PathTable.Default;
        return new(table, table.GetOrAdd(utf8Path).Value);
    }

    /// <summary>Parses an absolute UTF-8 path into <paramref name="table"/> (or <see cref="PathTable.Default"/>).</summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8Path, out NormalizedPath result, PathTable? table = null)
    {
        table ??= PathTable.Default;
        if (table.TryGetOrAdd(utf8Path, out PathId id))
        {
            result = new(table, id.Value);
            return true;
        }

        result = default;
        return false;
    }

    /// <inheritdoc/>
    static NormalizedPath IUtf8SpanParsable<NormalizedPath>.Parse(ReadOnlySpan<byte> utf8Text, IFormatProvider? provider) => Parse(utf8Text);

    /// <inheritdoc/>
    static bool IUtf8SpanParsable<NormalizedPath>.TryParse(ReadOnlySpan<byte> utf8Text, IFormatProvider? provider, out NormalizedPath result) =>
        TryParse(utf8Text, out result);

    /// <summary>
    /// Resolves a relative or absolute path against this path, like <see cref="Path.GetFullPath(string, string)"/>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is invalid.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public NormalizedPath Combine(ReadOnlySpan<char> path) => new(RequireTable(), _table!.Combine(Id, path).Value);

    /// <summary>Resolves several relative or absolute paths in turn against this path.</summary>
    public NormalizedPath Combine(params ReadOnlySpan<string> paths)
    {
        NormalizedPath result = this;
        foreach (string path in paths)
        {
            ArgumentNullException.ThrowIfNull(path, nameof(paths));
            result = result.Combine(path.AsSpan());
        }

        return result;
    }

    /// <summary>Adds a single child component.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a single valid component.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public NormalizedPath GetChild(ReadOnlySpan<char> name) => new(RequireTable(), _table!.GetOrAddChild(Id, name).Value);

    /// <summary>Determines whether this path equals <paramref name="ancestor"/> or is below it.</summary>
    public bool IsWithin(NormalizedPath ancestor)
    {
        if (_table is null || ancestor._table is null)
        {
            return false;
        }

        RequireSameTable(ancestor);
        return _table.IsWithin(Id, ancestor.Id);
    }

    /// <summary>Gets the deepest path containing both paths, or the empty path if the roots differ.</summary>
    public NormalizedPath GetCommonAncestor(NormalizedPath other)
    {
        RequireSameTable(other);
        return Wrap(_table!.GetCommonAncestor(Id, other.Id).Value);
    }

    /// <summary>
    /// Gets this path relative to <paramref name="relativeTo"/>, like <see cref="Path.GetRelativePath(string, string)"/>.
    /// </summary>
    public string GetRelativePathFrom(NormalizedPath relativeTo)
    {
        RequireSameTable(relativeTo);
        return _table!.GetRelativePath(relativeTo.Id, Id);
    }

    /// <summary>Determines whether the final component has <paramref name="extension"/> (with or without a period).</summary>
    public bool HasExtension(ReadOnlySpan<char> extension) => _table is not null && _table.HasExtension(Id, extension);

    /// <summary>Replaces the extension of the final component; an empty extension removes it.</summary>
    public NormalizedPath ChangeExtension(ReadOnlySpan<char> extension) =>
        new(RequireTable(), _table!.ChangeExtension(Id, extension).Value);

    /// <inheritdoc/>
    public override string ToString() => _table is null ? string.Empty : _table.GetString(Id);

    /// <inheritdoc/>
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <summary>Formats the path into <paramref name="destination"/>.</summary>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        if (_table is null)
        {
            charsWritten = 0;
            return true;
        }

        return _table.TryFormat(Id, destination, out charsWritten);
    }

    /// <inheritdoc/>
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider) =>
        TryFormat(destination, out charsWritten);

    /// <inheritdoc/>
    public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        if (_table is null)
        {
            bytesWritten = 0;
            return true;
        }

        return _table.TryFormatUtf8(Id, utf8Destination, out bytesWritten);
    }

    /// <inheritdoc/>
    public bool Equals(NormalizedPath other) => _id == other._id && ReferenceEquals(_table, other._table);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is NormalizedPath other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _id;

    /// <summary>
    /// Orders paths component by component using the table's case sensitivity; the empty path sorts first.
    /// </summary>
    /// <exception cref="ArgumentException">The paths belong to different tables.</exception>
    public int CompareTo(NormalizedPath other)
    {
        if (_table is null || other._table is null)
        {
            return _table is null ? (other._table is null ? 0 : -1) : 1;
        }

        RequireSameTable(other);
        return _table.Compare(Id, other.Id);
    }

    /// <inheritdoc/>
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        NormalizedPath other => CompareTo(other),
        _ => throw new ArgumentException($"Object must be of type {nameof(NormalizedPath)}.", nameof(obj)),
    };

    /// <summary>Resolves <paramref name="right"/> against <paramref name="left"/>.</summary>
    public static NormalizedPath operator /(NormalizedPath left, string right)
    {
        ArgumentNullException.ThrowIfNull(right);
        return left.Combine(right.AsSpan());
    }

    /// <inheritdoc/>
    public static bool operator ==(NormalizedPath left, NormalizedPath right) => left.Equals(right);

    /// <inheritdoc/>
    public static bool operator !=(NormalizedPath left, NormalizedPath right) => !left.Equals(right);

    /// <inheritdoc/>
    public static bool operator <(NormalizedPath left, NormalizedPath right) => left.CompareTo(right) < 0;

    /// <inheritdoc/>
    public static bool operator <=(NormalizedPath left, NormalizedPath right) => left.CompareTo(right) <= 0;

    /// <inheritdoc/>
    public static bool operator >(NormalizedPath left, NormalizedPath right) => left.CompareTo(right) > 0;

    /// <inheritdoc/>
    public static bool operator >=(NormalizedPath left, NormalizedPath right) => left.CompareTo(right) >= 0;

    private NormalizedPath Wrap(int id) => id == 0 ? default : new(_table!, id);

    private PathTable RequireTable() =>
        _table ?? throw new InvalidOperationException("The operation is not valid on an empty path.");

    private void RequireSameTable(NormalizedPath other)
    {
        if (!ReferenceEquals(RequireTable(), other._table))
        {
            throw new ArgumentException("The paths belong to different tables.", nameof(other));
        }
    }

    /// <summary>Enumerable over the immediate children of a path.</summary>
    public readonly struct ChildEnumerable : IEnumerable<NormalizedPath>
    {
        private readonly PathTable? _table;
        private readonly int _id;

        internal ChildEnumerable(PathTable? table, int id)
        {
            _table = table;
            _id = id;
        }

        /// <summary>Gets an enumerator.</summary>
        public Enumerator GetEnumerator() => new(_table, _table is null ? default : _table.EnumerateChildren(new PathId(_id)));

        IEnumerator<NormalizedPath> IEnumerable<NormalizedPath>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Enumerator over the immediate children of a path.</summary>
        public struct Enumerator : IEnumerator<NormalizedPath>
        {
            private readonly PathTable? _table;
            private PathTable.ChildEnumerator _inner;

            internal Enumerator(PathTable? table, PathTable.ChildEnumerator inner)
            {
                _table = table;
                _inner = inner;
            }

            /// <inheritdoc/>
            public readonly NormalizedPath Current => new(_table!, _inner.Current.Value);

            readonly object IEnumerator.Current => Current;

            /// <inheritdoc/>
            public bool MoveNext() => _table is not null && _inner.MoveNext();

            /// <inheritdoc/>
            public readonly void Reset() => throw new NotSupportedException();

            /// <inheritdoc/>
            public readonly void Dispose()
            {
            }
        }
    }

    /// <summary>Enumerable over all descendants of a path.</summary>
    public readonly struct DescendantEnumerable : IEnumerable<NormalizedPath>
    {
        private readonly PathTable? _table;
        private readonly int _id;

        internal DescendantEnumerable(PathTable? table, int id)
        {
            _table = table;
            _id = id;
        }

        /// <summary>Gets an enumerator.</summary>
        public Enumerator GetEnumerator() => new(_table, _table is null ? default : _table.EnumerateDescendants(new PathId(_id)));

        IEnumerator<NormalizedPath> IEnumerable<NormalizedPath>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Enumerator over all descendants of a path.</summary>
        public struct Enumerator : IEnumerator<NormalizedPath>
        {
            private readonly PathTable? _table;
            private PathTable.DescendantEnumerator _inner;

            internal Enumerator(PathTable? table, PathTable.DescendantEnumerator inner)
            {
                _table = table;
                _inner = inner;
            }

            /// <inheritdoc/>
            public readonly NormalizedPath Current => new(_table!, _inner.Current.Value);

            readonly object IEnumerator.Current => Current;

            /// <inheritdoc/>
            public bool MoveNext() => _table is not null && _inner.MoveNext();

            /// <inheritdoc/>
            public readonly void Reset() => throw new NotSupportedException();

            /// <inheritdoc/>
            public readonly void Dispose()
            {
            }
        }
    }
}
