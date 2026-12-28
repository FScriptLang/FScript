# Direct .NET imports (experimental)

Trusted scripts can use public static methods from selected .NET framework
assemblies without a provider project. Run the [sample](../../samples/dotnet/main.fss)
from the repository root with `fscript --permissions Native samples/dotnet/main.fss`.

```fsharp
import dotnet::System as Bcl
import dotnet::System.IO as IO

let args: string list = Bcl.Environment.GetCommandLineArgs()
let paths = ["reports"; "sales.csv"]
let relativePath = IO.Path.Combine paths
let label = Bcl.String.Join ", " ["red"; "blue"]

(IO.Path.GetFileName relativePath, label, List.length args > 0)
```

The example returns `("sales.csv", "red, blue", true)`. The process argument
array includes the executable and may include host or launcher arguments.
Use `Env.Arguments` when you only need script arguments.

## Syntax and scope

Write `import dotnet::Namespace as Alias` before code. The alias denotes
one namespace in the current file. File and namespace imports share the alias
space. Qualify static methods as `Alias.Type.Method`. Import subnamespaces
separately. A quoted path always refers to a file, and `dotnet :: xs` in an
expression still constructs a list.

Use ordinary FScript application. Supply `()` for zero parameters and one
argument per parameter for multiple parameters. A tuple counts as one argument.
A method with a determined signature can be passed as a function, for example
`paths |> List.map IO.File.ReadAllText`.

## Supported signatures

The resolver looks up public non-generic static methods declared on a visible
type in a System namespace. The framework set covers assemblies containing
Object, Console, Uri, File, Regex, SHA256, Process, IPAddress, JsonDocument and
Enumerable. Only eligible signatures are usable. The namespace alone grants no
access to third-party assemblies.

| CLR | FScript |
| --- | --- |
| Boolean | bool |
| SByte, Byte, Int16, UInt16, Int32, UInt32, Int64, UInt64 | int |
| Single, Double | float |
| String | string |
| Nullable value or annotated nullable reference | option of the projected type |
| `T[]`, `List<T>`, `IList<T>`, `IReadOnlyList<T>`, `ICollection<T>`, `IReadOnlyCollection<T>`, `IEnumerable<T>` | list of the projected element type |
| Void result | unit |

```fsharp
import dotnet::System as Bcl
import dotnet::System.Linq as Linq

let numbers = Linq.Enumerable.Range 1 4
let encoded = Bcl.Convert.ToBase64String numbers
let decoded = Bcl.Convert.FromBase64String encoded
let largest = Linq.Enumerable.Max [Some 3; None; Some 7]
let home = Bcl.Environment.GetEnvironmentVariable "HOME"

(decoded, largest, home)
```

Here `Range` takes two Int32 arguments and returns an enumerable. The Base64
methods use byte arrays. Both collections appear as `int list` in the script.
The result starts with `[1; 2; 3; 4]` and `Some 7`. The last value is `None`
when the environment variable is absent.

### Numbers and collections

Integer conversions check both directions. Passing 256 to a byte parameter
or returning a UInt64 larger than Int64.MaxValue fails at the call. Single
arguments round to single precision. Finite values that would become infinity
fail. NaN and infinities are preserved. There is no implicit conversion between
`int` and `float`.

Each collection argument gets a fresh copy. Mutations remain local to .NET.
Results are eagerly copied into immutable lists. A lazy sequence runs once,
including its effects, and its enumerator is disposed even if conversion fails.
Only use finite results that fit in memory. An unbounded enumerable can exhaust
memory. Collections must contain supported scalars or nullable scalars. Arrays
must be one-dimensional and zero-based.

### Nullability

Nullable parameters accept ordinary values as well as `Some value` and `None`.
For example, both `Bcl.String.Join ", " ["red"; "blue"]` and
`Bcl.String.Join None [Some "red"; None; Some "blue"]` work.
Collection and element annotations apply independently. A returned `string?[]`
becomes `string option list`, while `string[]?` becomes `string list option`.

A nullable result uses an option unless a `NotNullIfNotNull` contract guarantees
a value for the selected argument type. With the IO alias above,
`IO.Path.GetFileName "reports/sales.csv"` returns a string.
`IO.Path.GetFileName (Some "reports/sales.csv")` returns a string option.
An unexpected null in a non-nullable result or element fails at the boundary.
References without usable nullability metadata follow this same strict rule.

### Overloads

Each occurrence selects its own overload. Prefer a complete application with
the supplied number of arguments when available. Resolve remaining choices
using the inferred function signature. For identical projected inputs prefer
fewer generic collection adaptations (arrays win), then fewer numeric conversions,
then fewer nullable lifts. No choice depends on runtime values or reflection
order. Conversion failures never retry another method.

When type inference leaves a nullable argument unconstrained, prefer the plain
input form. A partial application prefers the shorter matching prefix if the
extra arguments remain unconstrained. A bare overloaded reference may need an
annotation, such as `let abs (x: int) = Bcl.Math.Abs x`. Equally ranked matches
fail before evaluation. For example, `Bcl.Math.BigMul 1 2` cannot distinguish
Int32 from UInt32.

Parameter arrays require an explicit list. Optional arguments require explicit
values. Properties, constructors, instance members, by-reference parameters,
generic methods, nested collections, dictionaries, callbacks, tasks and NuGet
discovery are outside this milestone.

## Trust and targets

Only enable these imports for scripts you trust with the entire process.
The interpreter requires `Native`, even for arithmetic. Direct CLR calls can
access files outside the script root, modify process state or terminate the
host. They do not inherit the standard library's filesystem or network checks.
The CLI enables resolution for script files, piped input and task analysis.
Piped input cannot import files. Compiled programs remain unrestricted under
the [compiler contract](./dotnet-backends.md). Compiling trusted code can
produce a program that calls these methods without a permission check.

Hosts opt in with `ScriptHost.loadFileWithDotNetImports` or
`ScriptHost.loadSourceWithDotNetImports`, using a registration with `Native`.
The ordinary loading functions keep their existing behavior. Source-only loading
does not read other files. The JavaScript target, REPL and debugger do not
provide a .NET resolver in this experiment.

C# and .NET output use direct calls. Native AOT support also depends on the
target method's own compatibility. Serialized LIR records the selected method.
An LIR interpreter host must explicitly provide matching bindings and permissions
through `LirInterpreter.executeWithDotNetImports`. Loading IR alone never
authorizes a call.
