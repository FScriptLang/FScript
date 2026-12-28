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
  initialized script result. Each invocation computes the sum of 1,024 integers
  in reverse order. Compilers with reversal fusion can skip the temporary arrays.

Use the same script and SDK for comparisons. Recompile the benchmark assembly
with each compiler revision. Compare like workloads across revisions. The
interpreted and compiled list rows perform different amounts of work.

## Earlier conversion measurements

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
Repeated collection calls showed the largest consistent savings. That
revision (`9e1a255`) still allocated three snapshots for the compiled workload.

## Compiled FScript and C#

Use the Release compiler built above and run these commands from the same
directory. This comparison uses the default .NET JIT settings for both
languages. The file-based C# harness loads the generated assemblies
dynamically, so it runs with Native AOT publishing disabled.

```sh
for name in sum reverse collections; do
    dotnet src/FScript/bin/Release/net11.0/fscript.dll compile "benchmarks/dotnet-interop/$name.fss" --target dotnet --output out/interop-perf
done
dotnet run -c Release --file benchmarks/dotnet-interop/compare.cs
```

All cases start with the same 1,024 integers and add a varying offset.
The harness checks every batch's checksum, discards two warm-up rounds and
reports the median of seven rounds of 30,000 calls. The inputs, compiled
function values and C# delegates are created before measurement.

- `sum` calls LINQ Sum directly.
- `reverse` uses FScript List.rev and List.fold. C# reverses to an array
  and folds it with a foreach loop.
- `collections` calls LINQ Reverse and Sum. The C# comparison materializes
  the reversed array explicitly.
- `backwards` uses a hand-written checked C# loop without a temporary list.
  It provides an allocation-free reference for the same input.

The [optimization guide](../../docs/guides/compiler-optimizations.md#read-only-linq-and-reversal)
describes the conditions for eliminating copies. The wide-integer fallback,
unknown CLR methods and lists that escape a pipeline can still allocate.

### Example results after reversal fusion

On an Apple M3 with .NET 11.0.1, the default JIT and 1,024 integers,
the comparison above produced these medians. CPU time is in nanoseconds
and allocations are managed bytes per invocation.

| Workload | FScript CPU | C# CPU | FScript bytes | C# bytes |
| --- | ---: | ---: | ---: | ---: |
| Sum | 284 | 283 | 0 | 0 |
| Reverse and fold | 279 | 707 | 0 | 8,264 |
| LINQ Reverse and Sum | 291 | 711 | 0 | 8,264 |

The hand-written backwards C# loop took 414 ns and allocated zero bytes.
The two C# reversal rows in the table include an explicit array copy.
The FScript compiler removed that intermediate result. These measurements
apply to the specific element range and pipelines above.
