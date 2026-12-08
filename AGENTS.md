# Agent and contributor guide

InternedPaths is a performance library. Every change is judged by correctness first and by measured speed and memory
second, and both need evidence.

## Layout

| Path | Contents |
|---|---|
| `src/InternedPaths` | The library (`net11.0`, no dependencies, AOT compatible). |
| `tests/InternedPaths.Tests` | xUnit v3 tests on Microsoft.Testing.Platform. |
| `bench/InternedPaths.Benchmarks` | BenchmarkDotNet suites, plus `memory` mode for retained-heap comparisons. |
| `eng/perf.ps1` | Benchmarks the working tree against a base commit and flags regressions. |

## Build and test

```shell
dotnet build -c Release
dotnet test
```

Warnings are errors and the latest analyzers are on. Versions come from `version.json` via Nerdbank.GitVersioning, and
package versions are centrally managed in `Directory.Packages.props`.

## Performance proof is required for every PR

A PR is not ready for review until its description contains the evidence below. "It should be faster" is not evidence.

1. **No drift.** Run `./eng/perf.ps1` against `origin/main` and paste the generated markdown table (its path is printed
   at the end) into the PR description. The script exits with 1 if any benchmark is more than 5% (and 1 ns) slower or
   allocates more. Explain every `REGRESSED` row: either fix it, or justify the trade-off explicitly (for example, a
   correctness fix) and get it acknowledged in review. Re-run noisy results rather than explaining them away.
   - Iterate with the default `-Job Short` and a `-Filter` for the areas you touched.
   - For the final proof, run the full suite at least once (`-Filter '*'`), and re-run any benchmark the change targets
     with `-Job Default` so the claimed improvement is outside the error bars.
2. **New scenarios are measured for time and memory.** A new public API, a new code path, or a new usage scenario gets:
   - A BenchmarkDotNet benchmark with `[MemoryDiagnoser]`, grouped by `[BenchmarkCategory]`, with a `Baseline = true`
     benchmark of the realistic alternative (usually the string-based code the API replaces) so the ratio is meaningful.
   - If it holds data long-term (tables, maps, caches), a retained-heap comparison in `MemoryComparison.cs`
     (`dotnet run -c Release --project bench/InternedPaths.Benchmarks -- memory`).
   - The results in the PR description and, for user-visible claims, in `README.md`.
3. **Claims in `README.md` stay true.** If numbers in the README's Performance section move, update them in the same PR.
4. **Experiments that don't pay off are reverted.** Keep an optimization only if the proof shows a clear win in the
   scenario it targets and no regression elsewhere. Say what you tried and why it was dropped in the PR description.

Run benchmarks on an otherwise idle machine, in Release, and compare base and head on the same machine in one session;
`eng/perf.ps1` does both. Never compare against numbers from another machine or an old run.

## Correctness rules

- Normalization must stay idempotent and agree with `Path.GetFullPath` on lexical behavior (see `README.md`, Semantics).
  When changing parsing, run a randomized differential check against `Path.GetFullPath` / `Path.GetFullPath(path, base)`
  in addition to the unit tests.
- Equality under `ignoreCase` must match `StringComparison.OrdinalIgnoreCase` exactly, and ordering must match
  `string.Compare(..., OrdinalIgnoreCase)` for components. Fast paths (ASCII, vectorized) need tests that compare against
  the BCL for the boundary characters (`@`, `[`, `` ` ``, `{`, `_`) and for non-ASCII text.
- Reads are lock-free and writes serialize on the table's lock. Anything published to readers must be fully written
  first (`Volatile.Write` after the data), and storage that readers can reach must never move.
- Failed operations add nothing to a table (`Try*` returns `false`, throwing APIs throw before inserting).

## Style

Follow `.editorconfig`. Public APIs need XML docs. Prefer spans and BCL vectorized helpers (`SearchValues`, `Ascii`,
`MemoryExtensions`) over hand-written loops unless a benchmark shows otherwise. Comment only what needs clarification.
