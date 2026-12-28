# Direct .NET imports — BCL compatibility review

On FScript `f60dc246`, **41 of 67 tasks worked on the first attempt**.
Two more worked after changing how the same member was called, bringing
the total to **43 of 67 (64.2%)**. One remaining task had indistinguishable
overloads and 23 hit an unsupported type, signature or receiver.

All 43 successes and two separately tested alternatives returned the expected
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
| Files and paths | 5 | 0 | 2 | 7 |
| Text | 3 | 0 | 4 | 7 |
| Math and parsing | 5 | 1 | 1 | 7 |
| Dates and times | 6 | 0 | 1 | 7 |
| Collections | 3 | 0 | 4 | 7 |
| Regular expressions | 5 | 0 | 2 | 7 |
| URIs | 5 | 0 | 0 | 5 |
| JSON | 1 | 1 | 3 | 5 |
| HTTP | 0 | 0 | 4 | 4 |
| Byte conversions and hashing | 4 | 0 | 1 | 5 |
| Process and environment | 4 | 0 | 2 | 6 |
| **Total** | **41** | **2** | **24** | **67** |

The [probe list](../benchmarks/bcl-compatibility/review.py) contains the
exact expressions and assertions. Successful examples include reading files
into lists, a nullable LINQ maximum, a regex with combined flags, reading a
matched value, constructing a relative URI, parsing with an output parameter,
updating process start information and hashing a byte list.

## Calls that needed help

`let abs = Bcl.Math.Abs` is ambiguous between integer and floating-point
overloads at the binding. A typed parameter selects the integer overload.
`JsonElement.Parse` has an optional options argument in .NET. FScript treats
the shorter call as a partial application, so the subsequent member access
originally reported that a record was required. The current diagnostic names
the missing `options` argument. Supplying the options fixes it.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Text.Json as Json

let abs (n: int) = Bcl.Math.Abs n
let value = Json.JsonElement.Parse "42" (Json.JsonDocumentOptions())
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

## Why 24 tasks were blocked

Each row counts a task once by its main obstacle. Several tasks would still
need additional features after that obstacle was removed. The explanations
combine observed diagnostics, local .NET 11 metadata and the
[resolver rules](specs/direct-dotnet-interop.md#supported-signatures).

| Tasks | Calls | Main obstacle |
| ---: | --- | --- |
| 2 | `String.Trim`, `String.Split` | FScript strings have no automatic CLR instance lookup. The script can use `String.trim` and `String.split` for these examples. |
| 2 | `Encoding.UTF8.GetBytes`, `DateTime.ParseExact` | The property returns the abstract type `Encoding`. Parsing expects the interface `IFormatProvider` and needs an assignable argument such as `CultureInfo`. |
| 1 | `String.Format` | The tested overload needs boxing an integer as `Object`. FScript interpolation already handles this example. |
| 1 | `Math.BigMul` returning a single integer | Signed and unsigned 32-bit overloads both project to the same FScript signature. An `int` result annotation cannot distinguish them. |
| 2 | LINQ `Distinct`, `Reverse` | Require closing a generic method from its input element type. `List.distinct` and `List.rev` already cover these cases. |
| 2 | LINQ `Select`, `Regex.Replace` with a function | Require delegate conversion. `Select` also requires generic inference. The original string mismatch now also identifies the rejected delegate overload. |
| 2 | `Dictionary<string,int>()`, `Environment.GetEnvironmentVariables` | A generic dictionary constructor and a non-generic `IDictionary` return need different projections. Neither is supported. |
| 1 | `Regex.Matches(...).Count` | `MatchCollection` is a concrete enumerable outside the supported collection shapes. |
| 2 | `JsonSerializer.Serialize`, `Deserialize` | The typed forms need generic methods and options. Deserialization also needs result-type inference. Serializer metadata and AOT behavior need separate verification. |
| 4 | `HttpMethod.Get`, `HttpClient`, `HttpRequestMessage`, `StringContent` | The selected assembly set omits `System.Net.Http`. Only the first case avoids disposable objects. |
| 4 | `File.OpenRead`, `JsonDocument.Parse`, `SHA256.Create`, `Process.GetCurrentProcess` | The results implement `IDisposable`. The hash type is also abstract and the JSON call omits an optional argument. |
| 1 | `File.ReadAllTextAsync` | Requires a task projection and an omitted cancellation token. |

## Recommended next steps

The [overload diagnostics](specs/direct-dotnet-interop.md#reading-overload-diagnostics)
now explain rejected signatures and incomplete calls. The task counts remain unchanged.

1. **Consider optional arguments alongside FScript defaults.** Test
   `JsonElement.Parse` with and without options while preserving intentional
   partial applications. This would remove friction for one measured retry. Defaults alone would leave
   the 24 blocked tasks unresolved.
2. **Try a small set of non-owning abstract and interface types.** Test
   `Encoding.UTF8` and `IFormatProvider` with exact overloads ranked above
   assignable ones. Evaluate `HttpMethod.Get` separately before expanding
   the trusted assembly set. Keep resource lifetime decisions explicit.
3. **Test generic methods before callbacks or tasks.** Start with
   `Distinct` and `Reverse` to validate element inference and AOT
   specialization. The next cases, `Select` and JSON serialization, have
   independent blockers. Assess the benefit against existing FScript list
   and JSON functions before committing to a general solution.
4. **Review resource lifetime before HTTP or stream support.** Seven blocked
   tasks involve disposable objects, including three HTTP types. Adding
   assemblies alone would leave those cases blocked. Keep delegates, task
   bridging and resource management separate from the initial changes.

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
