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

| CLR | FScript |
| --- | --- |
| Boolean | bool |
| Int64 | int |
| Double | float |
| String | string |
| Single-dimensional, zero-based array of a scalar above | list of that scalar |
| Void result | unit |

Each array parameter gets a fresh copy. Results become immutable list snapshots.
Input mutations are discarded. Null strings, null arrays and null elements fail
at the boundary. A thrown exception fails the script. Methods do not implicitly
convert numeric widths, expand parameter arrays or supply optional defaults.

The resolver looks up public non-generic static methods declared on a visible
type in a System namespace. The initial framework set covers assemblies containing
Object, Console, Uri, File, Regex, SHA256, Process, IPAddress and JsonDocument.
Only eligible signatures are usable. The namespace alone grants no access to
third-party assemblies. Properties, constructors, instance members, structs
beyond the listed scalars, by-reference parameters, generic collections,
callbacks, tasks and NuGet discovery are outside this milestone.

Each occurrence selects its own overload. Prefer a complete application with
the supplied number of arguments when available. Resolve remaining choices
using the inferred function signature. A method reference without enough type
information is ambiguous. For example, use `let abs (x: int) = Bcl.Math.Abs x`
to select Int64. An unresolved overload fails before evaluation.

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
