using System.Diagnostics;

namespace InternedPaths;

/// <summary>
/// Compact 4-byte handle to a path in a <see cref="PathTable"/>.
/// </summary>
/// <remarks>
/// A <see cref="PathId"/> is only meaningful together with the table that produced it. Use it for dense storage
/// (arrays, dictionary keys, graph nodes); use <see cref="NormalizedPath"/> when the table should travel with the value.
/// Within one table, two ids are equal exactly when the normalized paths are equal.
/// </remarks>
[DebuggerDisplay("PathId({Value})")]
public readonly struct PathId : IEquatable<PathId>
{
    /// <summary>
    /// Creates a handle from a raw value previously obtained from <see cref="Value"/>.
    /// </summary>
    public PathId(int value) => Value = value;

    /// <summary>Gets the handle that refers to no path.</summary>
    public static PathId Invalid => default;

    /// <summary>Gets the raw value of the handle.</summary>
    public int Value { get; }

    /// <summary>Gets whether the handle can refer to a path.</summary>
    public bool IsValid => Value > 0;

    /// <inheritdoc/>
    public bool Equals(PathId other) => Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PathId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Value;

    /// <inheritdoc/>
    public override string ToString() => $"PathId({Value})";

    /// <summary>Compares two handles for equality.</summary>
    public static bool operator ==(PathId left, PathId right) => left.Value == right.Value;

    /// <summary>Compares two handles for inequality.</summary>
    public static bool operator !=(PathId left, PathId right) => left.Value != right.Value;
}
