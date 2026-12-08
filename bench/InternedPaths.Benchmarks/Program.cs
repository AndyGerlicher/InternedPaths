using BenchmarkDotNet.Running;
using InternedPaths.Benchmarks;

if (args is ["memory", ..])
{
    MemoryComparison.Run(args.Length > 1 ? int.Parse(args[1]) : 1_000_000);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(PathBenchmarks).Assembly).Run(args);
