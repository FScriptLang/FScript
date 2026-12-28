# Measuring .NET interop

Run these commands at the FScript repository root on an idle machine.

```sh
dotnet build src/FScript -c Release
dotnet src/FScript/bin/Release/net11.0/fscript.dll compile benchmarks/dotnet-interop/collections.fss --target dotnet --output out/interop-perf
DOTNET_TieredCompilation=0 dotnet fsi --optimize+ benchmarks/dotnet-interop/measure.fsx out/interop-perf/collections.dll
```

For each workload the harness warms up the code, then reports median elapsed
time, process CPU time and current-thread managed bytes allocated per operation
over five batches. CPU time includes work on runtime threads such as GC.
Allocation measures traffic through the managed heap. It excludes native
allocations and does not measure retained memory or peak working set.

- `prepare` parses the same short script and resolves its imports each time,
  with the runtime and framework assemblies already loaded.
- The scalar and list measurements invoke a prepared interpreter binding
  directly. They include argument conversion, the CLR call and result conversion.
  The harness supplies prebuilt FScript values and an inert permission hook
  to isolate the call from expression evaluation and host policy costs.
- The compiled measurement runs the function value returned by
  `collections.fss`. Calling `Program.Run` repeatedly would only read the
  initialized script result. Each invocation reverses 1,024 integers and
  sums the snapshot. It includes both calls, input copies and result projection.

Use the same script and SDK for comparisons. Recompile the benchmark assembly
with each compiler revision. Compare like workloads across revisions. The
interpreted and compiled list rows perform different amounts of work.

## Local measurements

Measured on macOS arm64 with .NET SDK 11.0.101 against the runtime and
C# backend from `503aba27`. Both versions used the same CLI driver and
benchmark. Values are per operation and timings vary with system load.

| Workload | CPU before | CPU after | Managed bytes before | Managed bytes after |
| --- | ---: | ---: | ---: | ---: |
| Warm preparation | 322 µs | 307 µs | 361,734 | 360,165 |
| Math.Abs | 97 ns | 87 ns | 136 | 112 |
| Math.Max | 130 ns | 107 ns | 192 | 144 |
| Lazy.Value | 37 ns | 33 ns | 56 | 56 |
| JsonElement[0] | 157 ns | 128 ns | 264 | 192 |
| Sum | 27.8 µs | 4.5 µs | 65,964 | 8,392 |
| Reverse | 74.2 µs | 22.7 µs | 155,904 | 82,104 |
| Compiled Reverse + Sum | 12.1 µs | 3.1 µs | 33,168 | 24,760 |

Preparation varied more than the small difference between versions.
Repeated collection calls showed the largest consistent savings. The
compiled workload still allocates three snapshots of 1,024 Int64 elements.
