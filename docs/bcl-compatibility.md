# Direct .NET imports — BCL compatibility review

With asynchronous imports, **90 of 99 tasks worked on the first attempt**.
Five more worked after adjusting the call or using FScript operations on
the returned collection. That brings the total to **95 of 99 (96.0%)**.
One remaining task had indistinguishable overloads and three needed unsupported
signatures.

All 95 successes and five supplementary checks returned the expected
results in the AST interpreter, executable serialized LIR, generated C#,
.NET IL and Native AOT. The largest observed gap was in resolving usable
signatures. We saw no target-specific failures in this set.

This is a deliberately mixed sample of tasks, including difficult cases.
It measures these exact scripts. It cannot estimate a percentage of the
entire BCL. Each task counts once, even when it uses several members.
The HTTP cases only construct or inspect objects. No requests are sent.

## Results

| Area | Direct | After retry | Blocked | Total |
| --- | ---: | ---: | ---: | ---: |
| Files and paths | 9 | 0 | 0 | 9 |
| Text | 9 | 1 | 1 | 11 |
| Math and parsing | 9 | 1 | 1 | 11 |
| Dates and times | 7 | 0 | 0 | 7 |
| Collections | 27 | 1 | 0 | 28 |
| Regular expressions | 7 | 1 | 0 | 8 |
| URIs | 5 | 0 | 0 | 5 |
| JSON | 3 | 0 | 2 | 5 |
| HTTP | 4 | 0 | 0 | 4 |
| Byte conversions and hashing | 5 | 0 | 0 | 5 |
| Process and environment | 5 | 1 | 0 | 6 |
| **Total** | **90** | **5** | **4** | **99** |

The [probe list](../benchmarks/bcl-compatibility/review.py) contains the
exact expressions and assertions. Successful examples include reading files
into lists, a nullable LINQ maximum, a regex with combined flags, reading a
matched value, constructing a relative URI, parsing with an output parameter,
updating process start information and hashing a byte list.

On the original 67 tasks, generic method inference improved the success
count from 45 to 47. LINQ `Distinct` and `Reverse` now work directly.
The seven additional probes also passed on the first attempt. They cover
result-driven inference with `Empty`, a scalar parameter with `Repeat`,
and collection inputs with `Concat`, `Contains`, `Take`, `Skip` and
`SequenceEqual`.

On the previous 74 tasks, callbacks raised the success count from 54 to
56. LINQ `Select` and the callback overload of `Regex.Replace` now pass.
The seven new cases also passed directly. They cover `Where`, `Any`,
`All`, `Count`, `Aggregate`, `OrderBy` and `Array.Exists`.

On the previous 81 tasks, primitive receivers raised the success count
from 63 to 65. `String.Trim` works directly and `String.Split` works with
a named option. All eight new probes passed directly. They cover casing,
length, substring extraction, prefix testing, numeric and Boolean formatting,
and a comparison beyond the 32-bit integer range.

On the previous 89 tasks, synchronous disposal raised the success count
from 73 to 77. The probes for `File.OpenRead`, `JsonDocument.Parse`,
`SHA256.Create` and `Process.GetCurrentProcess` now use scoped bindings.
Two additional probes passed directly. One checks that explicit disposal
closes an alias. The other checks that a nested writer flushes its bytes
before the underlying stream closes.

On the previous 91 tasks, HTTP and collection projections raised the success
count from 79 to 86. All four HTTP probes passed directly. The dictionary
constructor, environment dictionary and regex match collection passed after
a retry. The eight new tasks passed directly. They exercise dictionary
creation, lookup, copying, mutation isolation, read-only views and the
values of individual matches.

Async imports brought the total to 95. The `File.ReadAllTextAsync` probe
now awaits the task and checks the exact file contents. Separate checks cover
an async file write and list read, a continuation over HTTP content in memory,
and an optional result at the end of a string reader.

## Calls that needed help

Three probes originally read `.Count` on a projected collection. Use
`List.length` for `Regex.Matches` and `Map.count` for a constructed dictionary.
The environment probe now looks up the test variable by key and checks its
value. All three original attempts remain in the runner.

In `text.Split "," Bcl.StringSplitOptions.None`, the second positional
argument is a count. The retry uses
`text.Split "," (options => Bcl.StringSplitOptions.None)`.
For the default behavior, `text.Split ","` is sufficient.

`let abs = Bcl.Math.Abs` is ambiguous between integer and floating-point
overloads at the binding. A typed parameter selects the integer overload.
On the original baseline (`f60dc246`), JSON parsing also needed a retry.
`JsonElement.Parse` now supplies the default options, increasing the direct
count from 41 to 42. Two more calls now work directly. `Encoding.UTF8`
returns an abstract class, and `DateTime.ParseExact` accepts a
`CultureInfo` where the signature requires `IFormatProvider`.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Text.Json as Json

let abs (n: int) = Bcl.Math.Abs n
let value = Json.JsonElement.Parse "42"
(abs (-3), value.GetInt32()) // (3, 42)
```

Two alternative BCL calls also passed on all five targets. These use
different members, so they are excluded from the primary score.

```fsharp
import dotnet::System.Text as Text
import dotnet::System.Text.RegularExpressions as Rx

let bytes = (Text.UTF8Encoding()).GetBytes "A" // [65]
let count = Rx.Regex.Count "ab" "."           // 2
```

## Why 4 tasks were blocked

Each row counts a task once by its main obstacle. Several tasks would still
need additional features after that obstacle was removed. The explanations
combine observed diagnostics, local .NET 11 metadata and the
[resolver rules](specs/direct-dotnet-interop.md#supported-signatures).

| Tasks | Calls | Main obstacle |
| ---: | --- | --- |
| 1 | `String.Format` | The tested overload needs boxing an integer as `Object`. FScript interpolation already handles this example. |
| 1 | `Math.BigMul` returning a single integer | Signed and unsigned 32-bit overloads both project to the same FScript signature. An `int` result annotation cannot distinguish them. |
| 2 | `JsonSerializer.Serialize`, `Deserialize` | The reflection-based overloads require dynamic code or unreferenced metadata. The metadata-based overloads require unsupported serializer types. |

## Recommended next steps

1. Measure the cost of eager snapshots on large inputs and of resolving
   heavily overloaded members during startup.
2. Keep the existing FScript alternatives for formatting and JSON in the
   examples. Any serializer expansion needs a separate Native AOT review.
3. Evaluate explicit cancellation separately from the current optional token default.

## Reproduce

The baseline used macOS arm64, .NET SDK 11.0.101 and runtime 11.0.1. From
the repository root with Python 3 and the Native AOT build tools installed, run

```sh
dotnet build FScript.sln -c Release
python3 benchmarks/bcl-compatibility/review.py
```

The runner invokes the trusted CLI with `Native,Threading` in temporary directories.
It reports each case and its first diagnostic, then combines successful
checks into one program for the five targets. The [LIR runner](../benchmarks/bcl-compatibility/execute-ir.fsx)
reconstructs trusted descriptors from the same source. A type rejection
is a measurement. A parse error, unexpected result, execution error or
target disagreement fails the run. Review changes in the counts when
updating the baseline.
