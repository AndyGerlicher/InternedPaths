using System.Diagnostics;

namespace InternedPaths;

/// <summary>
/// An interned path component, such as a file or directory name.
/// </summary>
/// <remarks>
/// Components are compared using the owning table's case sensitivity. Within one table, two atoms are equal exactly
/// when the components are equal, so <see cref="Equals(PathAtom)"/> is an integer comparison.
/// </remarks>
[DebuggerDisplay("{ToString(),nq}")]
public readonly struct PathAtom : IEquatable<PathAtom>, ISpanFormattable, IUtf8SpanFormattable
{
    private readonly PathTable? _table;
    private readonly int _id;

    internal PathAtom(PathTable table, int id)
    {
        _table = table;
        _id = id;
    }

    /// <summary>Gets whether this value refers to no component.</summary>
    public bool IsEmpty => _table is null;

    /// <summary>Gets the length of the component in characters.</summary>
    public int Length => _table is null ? 0 : _table.Atoms.GetLength(_id);

    /// <summary>
    /// Determines whether the component equals <paramref name="text"/> using the owning table's case sensitivity.
    /// </summary>
    public bool Equals(ReadOnlySpan<char> text) => _table is null ? text.IsEmpty : _table.Atoms.Equals(_id, text);

    /// <inheritdoc/>
    public bool Equals(PathAtom other) => _id == other._id && ReferenceEquals(_table, other._table);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PathAtom other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _table is null ? 0 : _table.Atoms.GetHashCode(_id);

    /// <inheritdoc/>
    public override string ToString() => _table is null ? string.Empty : _table.Atoms.GetString(_id);

    /// <inheritdoc/>
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <summary>Copies the component into <paramref name="destination"/>.</summary>
    public bool TryFormat(Span<char> destination, out int charsWritten)
    {
        int length = Length;
        if (destination.Length < length)
        {
            charsWritten = 0;
            return false;
        }

        charsWritten = length == 0 ? 0 : _table!.Atoms.CopyTo(_id, destination);
        return true;
    }

    /// <inheritdoc/>
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider) =>
        TryFormat(destination, out charsWritten);

    /// <inheritdoc/>
    public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        int length = _table is null ? 0 : _table.Atoms.GetUtf8Length(_id);
        if (utf8Destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        bytesWritten = length == 0 ? 0 : _table!.Atoms.CopyToUtf8(_id, utf8Destination);
        return true;
    }

    /// <summary>Compares two atoms for equality.</summary>
    public static bool operator ==(PathAtom left, PathAtom right) => left.Equals(right);

    /// <summary>Compares two atoms for inequality.</summary>
    public static bool operator !=(PathAtom left, PathAtom right) => !left.Equals(right);
}
