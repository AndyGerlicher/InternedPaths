# InternedPaths

What would it look like if .NET had a built-in, highly efficient **normalized path** type?

`InternedPaths` interns absolute paths into a shared, append-only tree. A path is a 4-byte handle: equality is an
integer comparison, the parent, depth and length are O(1), and the text of every shared prefix and repeated file name is
stored once. The library targets .NET 11 and has no dependencies.

Inspired by the `PathTable`, `StringTable` and `HierarchicalNameTable` in [BuildXL](https://github.com/microsoft/buildxl),
reimplemented with modern .NET primitives.

```csharp
NormalizedPath file = NormalizedPath.Parse(@"c:/src//repo/./lib/../File.cs");   // C:\src\repo\File.cs
NormalizedPath repo = file.Parent;                                             // O(1), no allocation
bool inside = file.IsWithin(repo);                                             // walks only the depth difference
NormalizedPath obj = repo / "obj" / "Debug";                                   // interned, normalized
string rel = obj.GetRelativePathFrom(file.Parent);                             // obj\Debug
NormalizedPath cs = file.ChangeExtension(".g.cs");

// Dense storage: keep 4-byte PathIds and one table.
var table = new PathTable(PathStyle.Unix, ignoreCase: false);
PathId id = table.GetOrAdd("/usr/local/bin/../lib");                           // /usr/local/lib
Span<char> buffer = stackalloc char[table.GetLength(id)];
table.TryFormat(id, buffer, out _);                                            // zero-allocation formatting

// Bulk ingestion: UTF-8 input, directory reuse across sorted paths, and per-path values.
PathInserter inserter = table.CreateInserter(table.GetOrAdd("/repo"));
var hashes = new PathMap<byte[]>(table);
hashes[inserter.Add("src/lib/a.cs"u8)] = hashA;                                // /repo/src/lib/a.cs
hashes[inserter.Add("src/lib/b.cs"u8)] = hashB;                                // resolves only "b.cs"
```

## Types

| Type | Size | Purpose |
|------|------|---------|
| `PathTable` | class | Thread-safe intern table for one path style and case sensitivity. `PathTable.Default` uses host conventions. |
| `PathId` | 4 bytes | Handle relative to a table, for arrays, dictionary keys and graph nodes. |
| `NormalizedPath` | 16 bytes | Table plus id. Formats, navigates and compares without a table argument. Implements `ISpanFormattable`, `IUtf8SpanFormattable`, `ISpanParsable<T>`, `IUtf8SpanParsable<T>`, and comparison operators. |
| `PathAtom` | 16 bytes | An interned component, such as a file name. |
| `PathInserter` | class | Resolves many paths against a base path, reusing the previous path's directories. Built for sorted listings such as `git ls-files`. |
| `PathMap<TValue>` | class | Dictionary keyed by `PathId` with dense, chunked storage, for per-path data such as content hashes. |

## Semantics

* **Absolute paths only.** Relative input is resolved with `Combine` against a base path. Drive-relative `C:foo` is
  rejected because a lexical table cannot know the per-drive current directory.
* **Lexical normalization**, like `Path.GetFullPath` without the file system: `/` and `\` are accepted on Windows, while on
  Unix `\` is an ordinary file name character. Repeated separators, `.` and trailing separators are removed. `..` is
  resolved and never climbs above the root. Symbolic links are not resolved.
* **Roots** are canonical: `C:\` (drive letter uppercased), `\\server\share\`, or `/`. `\\?\`, `\??\` and `\\.\`
  prefixes are accepted for drive and UNC paths and normalized like ordinary paths. Other device paths are rejected.
* **Windows trailing periods and spaces** are trimmed from every component. Win32 trims only the final segment, but that
  rule makes normalization non-idempotent (`C:\a\b.\` → `C:\a\b.` → `C:\a\b`). Trimming every component keeps the output
  a fixed point, and such names cannot be created through Win32 anyway.
* **Case sensitivity** is a table property, defaulting to the host (Windows and macOS ignore case). Equality follows
  `StringComparison.OrdinalIgnoreCase` exactly. The first casing inserted is the one preserved.
* **Ordering** is component-wise: a directory sorts immediately before its descendants. A comparison does at most
  one component compare and never formats a path.
* **Limits:** paths of up to 65,535 characters (above Windows' 32,767 and Linux's `PATH_MAX`) and up to about 800 million paths per table (the hash index holds at most 2³⁰ slots at a 3/4 load factor).
  Paths are never removed.

## Design

```text
 PathTable                                       AtomTable (components)
 ┌──────────────────────────────────────┐        ┌───────────────────────────────────────────┐
 │ nodes: chunked Node[] (20 B each)    │        │ entries: chunked { Hash, Location, Len }  │
 │   Parent | Atom | Depth:16 Length:16 │──Atom─▶│ pages: 64 KB byte[]; ASCII = 1 B/char,    │
 │   FirstChild | NextSibling           │        │        otherwise UTF-16                    │
 │ index: int[] open addressing over    │        │ index: int[] open addressing over Hash    │
 │   hash(parent, componentHash)        │        └───────────────────────────────────────────┘
 └──────────────────────────────────────┘
```

* **Shared prefixes.** Each path is one node, `(parent, component)`, so `C:\src\a.cs` and `C:\src\b.cs` share
  `C:\` and `C:\src`. Each component's text is stored once per table.
* **Integer keys.** In a case-insensitive table, case variants collapse to a single atom id, so two paths are equal
  exactly when their ids are equal.
* **Single-pass lookup.** An existing path is resolved by probing the node index with `(parent, component text)`, so
  the atom index is never touched and nothing is allocated. Because a lookup adds nothing, `..` simply moves to the
  parent. Only paths that are actually new take the two-pass route, which collects segments first so that `a\..\b`
  never inserts `a`.
* **Cached depth and length.** Formatting fills an exactly sized buffer from the end in one walk, and `IsWithin` or
  `Compare` walk only the depth difference.
* **Concurrency.** Reads are lock-free. Inserts take a short per-table lock. Storage is chunked and never moves, so
  references stay valid without coordination, and a resized hash index is published as a new array.
* **Child and sibling links** support enumerating children and descendants. Descendants are walked depth first with
  constant state rather than a stack.

### Modern .NET used

`System.Threading.Lock`, generic `allows ref struct` matchers (span keys with zero allocation), `SearchValues<char>`,
vectorized `System.Text.Ascii` (narrowing, widening and case-insensitive compare), `string.GetHashCode(span, comparison)`,
`string.Create`, `IUtf8SpanFormattable` (ASCII components are copied directly as UTF-8), `ISpanParsable<T>`, generic-math
operator interfaces, `params ReadOnlySpan<T>`, `[SkipLocalsInit]`, and `IsAotCompatible`. The rest is plain code that
.NET 11's JIT optimizes well, such as bounds-check elimination and struct promotion.

### Relationship to BuildXL

| Kept (concept) | Changed | Dropped |
|---|---|---|
| Interned components with compact ASCII/UTF-16 storage | Case folding is done once per component, at the atom level, so nodes are keyed by integers | Serialization, file envelopes, freezing and invalidation |
| Hierarchical node table with parent pointers | No `StringId[]` allocation per parse, and `..` is resolved before interning | Overflow and large-string buffers, `StringTableExhaustedException` |
| Child and sibling links with stackless descendant enumeration | Depth and expanded length are cached per node | Debug tags in ids, `NameFlags` and `ExtendedNameFlags`, `NameExpander` |
| Lock-free reads, append-only growth | Path style is a table property rather than the host OS, so `\` is a valid character on Unix | `ContractsLight`, `ConcurrentBigSet`/`BigBuffer`, custom char helpers, object pools and hash helpers (replaced by the BCL) |
| Expanded-order comparer with at most one component compare | Canonical roots instead of an empty-string Unix root sentinel | `RelativePath`/`FullSymbol`/`SymbolTable`, `Import`, and the lossy insertion cache |
| | The ergonomic `NormalizedPath` carries its table, so callers don't pass a table everywhere | |

## Performance

All numbers below were measured on .NET 11.0.1, x64 (AVX2), single-threaded.

### Memory (retained heap, 1,000,000 file paths)

`dotnet run -c Release --project bench/InternedPaths.Benchmarks -- memory`

| Shape | `HashSet<string>` | `PathTable` + `PathId[]` |
|---|---|---|
| Every file name unique (worst case) | 134 MB (140 B/path) | 63 MB (66 B/path), **2.1x smaller** |
| File names shared across directories (typical tree) | 126 MB (132 B/path) | 32 MB (33 B/path), **4.0x smaller** |

### Operations (BenchmarkDotNet, 10,000 paths)

`dotnet run -c Release --project bench/InternedPaths.Benchmarks -- --filter "*"`

| Operation | String-based | InternedPaths |
|---|---|---|
| Normalize and look up a non-canonical path (`.`, `..`, `//`, case) | `GetFullPath` + dictionary: 110 ns, 108 B | `TryGet`: 132 ns, 0 B |
| Intern a new canonical path (10,000 into an empty set) | `HashSet<string>.Add`: 45 ns | `GetOrAdd`: 182 ns |
| Build a path → SHA-1 map from `git ls-files -z -s` output (100,000 files) | `Dictionary<string, byte[]>`: 570–680 ns, 410–430 B | `PathInserter` + `PathMap`: 105–160 ns, 64–109 B |
| Parent | `Path.GetDirectoryName`: 19 ns, 84 B | `GetParent`: 2.3 ns, 0 B |
| Ancestor check | `StartsWith` (separator-aware): 2.2 ns | `IsWithin`: 3.8 ns |
| Equality | `string.Equals(OrdinalIgnoreCase)`: 3.5 ns or more (grows with length) | `==`: 2.4 ns (constant) |
| To text | (already a string) | `GetString`: 31 ns, 108 B; `TryFormat`: 26 ns, 0 B |

Interning a path costs about the same as normalizing it as a string once, and it allocates nothing. After that, structural
operations are integer work, and memory is 2–4x lower. If you already hold canonical strings and only need set
membership, a `HashSet<string>` lookup is faster than parsing; keep `PathId`s instead of strings to get the benefit.

## Building

```shell
dotnet test
dotnet run -c Release --project bench/InternedPaths.Benchmarks -- memory
dotnet run -c Release --project bench/InternedPaths.Benchmarks -- --filter "*"
dotnet run -c Release --project bench/InternedPaths.Benchmarks -- --filter "*GitListing*"
```

The benchmarks use BenchmarkDotNet 0.16.0-preview.2, because 0.15.x (through 0.15.8) does not recognize .NET 11. Benchmarks are grouped by category, each with its own baseline. Use `--job dry` for a quick check that every benchmark runs.

Tests use xUnit v3 on Microsoft.Testing.Platform (selected in `global.json`).

CI builds and tests every push and pull request on Windows, Linux and macOS. Versions come from `version.json` and git history via [Nerdbank.GitVersioning](https://github.com/dotnet/Nerdbank.GitVersioning). To publish, tag a commit on `main` with its computed version (`nbgv tag`) and push the tag; GitHub Actions publishes it to nuget.org. Package versions are managed centrally in `Directory.Packages.props`.

## Possible next steps

* Striped write locks if insert contention shows up in profiles. Reads are already lock-free.
* Serialization: the chunked arrays and pages can be written out wholesale.
* A lossy whole-path cache (as BuildXL has) for workloads that repeatedly intern identical strings.
