# Direct .NET imports — BCL compatibility review

With synchronous disposal, **77 of 91 tasks worked on the first attempt**.
Two more worked after changing how the same member was called, bringing
the total to **79 of 91 (86.8%)**. One remaining task had indistinguishable
overloads and 11 hit an unavailable assembly or unsupported signature.

All 79 successes and two separately tested alternatives returned the expected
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
| Files and paths | 8 | 0 | 1 | 9 |
| Text | 9 | 1 | 1 | 11 |
| Math and parsing | 9 | 1 | 1 | 11 |
| Dates and times | 7 | 0 | 0 | 7 |
| Collections | 20 | 0 | 1 | 21 |
| Regular expressions | 6 | 0 | 1 | 7 |
| URIs | 5 | 0 | 0 | 5 |
| JSON | 3 | 0 | 2 | 5 |
| HTTP | 0 | 0 | 4 | 4 |
| Byte conversions and hashing | 5 | 0 | 0 | 5 |
| Process and environment | 5 | 0 | 1 | 6 |
| **Total** | **77** | **2** | **12** | **91** |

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

## Calls that needed help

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

## Why 12 tasks were blocked

Each row counts a task once by its main obstacle. Several tasks would still
need additional features after that obstacle was removed. The explanations
combine observed diagnostics, local .NET 11 metadata and the
[resolver rules](specs/direct-dotnet-interop.md#supported-signatures).

| Tasks | Calls | Main obstacle |
| ---: | --- | --- |
| 1 | `String.Format` | The tested overload needs boxing an integer as `Object`. FScript interpolation already handles this example. |
| 1 | `Math.BigMul` returning a single integer | Signed and unsigned 32-bit overloads both project to the same FScript signature. An `int` result annotation cannot distinguish them. |
| 2 | `Dictionary<string,int>()`, `Environment.GetEnvironmentVariables` | A generic dictionary constructor and a non-generic `IDictionary` return need different projections. Neither is supported. |
| 1 | `Regex.Matches(...).Count` | `MatchCollection` is a concrete enumerable outside the supported collection shapes. |
| 2 | `JsonSerializer.Serialize`, `Deserialize` | The reflection-based overloads require dynamic code or unreferenced metadata. The metadata-based overloads require unsupported serializer types. |
| 4 | `HttpMethod.Get`, `HttpClient`, `HttpRequestMessage`, `StringContent` | The selected assembly set omits `System.Net.Http`. |
| 1 | `File.ReadAllTextAsync` | Requires a task projection and an omitted cancellation token. |

## Recommended next steps

1. **Review HTTP assembly support.** The four HTTP probes still require
   `System.Net.Http`. Evaluate the static property and the three disposable
   constructors with local tests that never send requests.
2. **Assess dictionary interoperability.** Evaluate typed dictionary
   projections separately from the non-generic `IDictionary` returned by
   `Environment.GetEnvironmentVariables`. Check key equality and snapshot semantics.
3. **Evaluate concrete collection results.** Check whether `MatchCollection`
   should retain its CLR identity or project to a list. Include the timing
   of lazy enumeration in that decision.

## Reproduce

The baseline used macOS arm64, .NET SDK 11.0.101 and runtime 11.0.1. From
the repository root with Python 3 and the Native AOT build tools installed, run

```sh
dotnet build FScript.sln -c Release
python3 benchmarks/bcl-compatibility/review.py
```

The runner invokes the trusted CLI with `Native` in temporary directories.
It reports each case and its first diagnostic, then combines successful
checks into one program for the five targets. The [LIR runner](../benchmarks/bcl-compatibility/execute-ir.fsx)
reconstructs trusted descriptors from the same source. A type rejection
is a measurement. A parse error, unexpected result, execution error or
target disagreement fails the run. Review changes in the counts when
updating the baseline.
