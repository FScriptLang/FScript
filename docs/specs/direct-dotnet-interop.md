# Direct .NET imports (experimental)

Trusted scripts can call constructors and methods and access properties from
selected .NET framework assemblies and [NuGet libraries](#nuget-libraries) without a provider project. Run the [sample](../../samples/dotnet/main.fss)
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

## NuGet libraries

Put the package ID and version in [`fscript.toml`](../../samples/nuget/fscript.toml)
beside the entry script. Choose `library` for direct access to public CLR APIs.
Existing packages default to `provider` for FScript.Extensibility registration.

```toml
[[runtime.packages]]
name = "NodaTime"
version = "3.2.0"
mode = "library"
```

In [`main.fss`](../../samples/nuget/main.fss), import the namespace and call
the constructor and instance method using ordinary FScript syntax.

```fsharp
import nuget::NodaTime as Time

let christmas = Time.LocalDate 2026 12 25
let tomorrow = christmas.PlusDays 1
tomorrow.Day
```

From the repository root, `fscript --permissions Native samples/nuget/main.fss`
restores the selected packages and prints `26`. Trust the manifest and all its
dependencies before granting `Native`. To compile the same script, use
`fscript compile samples/nuget/main.fss --target dotnet --output out/dates`.
Run the result with `dotnet out/dates/main.dll`.

The [teapot sample](../../samples/dotnet/teapot/README.md) imports Raylib-cs directly. It shows how to run a package with native dependencies in the interpreter and how to stage the native library for compiled output.

The package ID and namespace can differ. For example, with `Humanizer.Core`
version `2.14.1` declared in library mode, the following script returns
`"people"`.

```fsharp
import nuget::Humanizer as Words

Words.InflectorExtensions.Pluralize "person"
```

Each alias names one namespace in the current file. A file import can use
the same package graph as the entry script. Only explicitly declared library
packages expose namespaces. A public signature can use a type from a dependency,
and you can call members on a value of that type. To name that dependency's
types directly, declare it in library mode as well. If two libraries supply
the same fully qualified type, resolution reports the conflicting assemblies.

Both forms of CLR import use the same signature, overload, projection, task and
disposal rules. Calls to extension methods use the static declaring type.
The existing restrictions on callbacks apply to package methods too.
Import directives never select a version, search a feed or load an arbitrary
assembly path. See [environment configuration](environment-configuration.md#nuget-extension-packages)
for restore, caching and provider coexistence.

## Syntax and scope

Write `import dotnet::Namespace as Alias` or `import nuget::Namespace as Alias` before code. The alias denotes
one namespace in the current file. File and namespace imports share the alias
space. Qualify static methods as `Alias.Type.Method`. Import subnamespaces
separately. A quoted path always refers to a file, and `dotnet :: xs` in an
expression still constructs a list.

Use ordinary FScript application. Supply `()` for zero parameters and one
argument per parameter for multiple parameters. A tuple counts as one argument.
A method with a determined signature can be passed as a function, for example
`paths |> List.map IO.File.ReadAllText`.

## Primitive instance members

With the `Native` permission, import `System` under any alias to use CLR
instance methods and readable properties directly on primitive values.
Each file opts in separately. Importing only a subnamespace such as
`System.Linq` leaves primitive lookup unchanged.

| FScript receiver | CLR type |
| --- | --- |
| `string` | `System.String` |
| `int` | `System.Int64` |
| `float` | `System.Double` |
| `bool` | `System.Boolean` |

```fsharp
import dotnet::System as Bcl

let text = "  Hello, World  "
let clean = text.Trim()
let words = clean.Split "," (options: Bcl.StringSplitOptions.TrimEntries)
let n = 42
let hex = n.ToString "X"
(clean.ToUpperInvariant(), clean.Length, words, hex, true.ToString())
```

The result is `("HELLO, WORLD", 12, ["Hello";"World"], "2A", "True")`.
Omit the named argument with `clean.Split ","` to keep the space in `" World"`.
A second positional argument selects a count, so pass `options` by name.

A visible FScript extension with the same name takes precedence, including
inside callbacks. The usual .NET overload and conversion rules apply.
Lookup includes only members declared on the types above. Inherited
`Object` members such as `GetType`, boxing, `Char` signatures and bounded
integer receivers remain unsupported.

## Constructors, methods and properties

Use the namespace alias and type name as a constructor. Supply each argument
separately. Use `()` for a parameterless constructor or the default value of
a struct. Type annotations use the same qualified name.

```fsharp
import dotnet::System as Bcl

let describe (uri: Bcl.Uri) = (uri.Host, uri.AbsolutePath)
let root = Bcl.Uri "https://example.com/"
let page = Bcl.Uri "https://example.com/manual"
let relative = root.MakeRelativeUri page

let christmas = Bcl.DateTime 2026 12 25
let add = christmas.AddDays
let days = [1.0; 2.0] |> List.map add
let today = Bcl.DateTime.UtcNow.Date

(describe page, relative.ToString(), days |> List.map (fun d -> d.Day))
```

This returns `(("example.com", "/manual"), "manual", [26;27])`. A partial
application such as `christmas.AddDays` captures the receiver once. An
instance method with no arguments takes `()`. A property such as `uri.Host`
or `Bcl.DateTime.UtcNow` is read each time the expression executes. Reading a
property can throw or have other effects. No accessor functions are exposed.

Imported types are nominal. Aliases for the same CLR type can be used
interchangeably. A record with matching fields cannot stand in for a CLR
object. A visible FScript extension on a known receiver takes precedence
over a CLR member of the same name. Annotate the receiver if its type cannot
be inferred. Existing record and extension lookup rules still apply to
ordinary FScript values.

Objects print as opaque type names such as `<System.Uri>`. Use an explicit
method or property to obtain text. Compare properties or call a supported
typed `Equals` overload. Structural equality and ordering of imported
objects are unsupported.

### Updating properties with `with`

```fsharp
import dotnet::System as Bcl
import dotnet::System.Drawing as Drawing

let builder = Bcl.UriBuilder "https://example.com"
let changed =
    { builder with
        Port = 8080
        Path = "/manual" }

let point = Drawing.Point 1 2
let moved = { point with X = 10 }

(builder.Port, changed.Uri.AbsoluteUri, point.X, moved.X)
```

The result is `(8080, "https://example.com:8080/manual", 1, 10)`.

| Receiver | What an update does |
| --- | --- |
| FScript record | Copies the updated path, including [nested fields](../../samples/nested-records.fss) |
| CLR class | Sets properties on the same instance and returns it. Every alias sees the changes |
| CLR struct | Sets properties on a copy and returns the copy. The original retains its value |

The receiver expression runs once. Each value expression runs immediately
before its property assignment, in source order. Later expressions can observe
earlier writes through a class alias. If an assignment fails, earlier effects
remain. A struct copy is shallow. References it contains can still be shared.
Bindings remain immutable. Ordinary instance methods on classes can also
mutate state. Sharing an object across tasks provides no synchronization.

Only public, writable, non-indexed instance properties can be updated.
Read-only, init-only and static assignments are rejected. Methods on structs
must carry readonly metadata on the struct or method. A getter on a struct
operates on a copy. Constructors, property accesses and method calls are
effectful even when their results are discarded.

## Disposable objects

Bind a resource with `let`. The owner calls `Dispose()` after the last
dependent operation. A binding going out of scope schedules no cleanup.
`use` is an ordinary identifier.

```fsharp
import dotnet::System.IO as IO

let readSize (path: string) =
    let stream = IO.File.OpenRead path
    let size = stream.Length
    stream.Dispose()
    size
```

`Dispose()` follows [interface resolution](#interfaces-and-abstract-classes).
With `import dotnet::System as Bcl`, `Bcl.IDisposable.Dispose stream` explicitly
selects the interface on a compatible reference, even if a script extension
hides the member. Async-only disposable types remain unsupported.

Class aliases share the same underlying resource. Extract independent values
and await work that depends on the object before disposing it. Respect the
library's ownership rules for wrappers and nested resources. FScript neither
tracks aliases nor prevents double disposal. A failure stops execution, so
put cleanup that must run on failure in the host or a provider.

## Synchronous HTTP

Import `System.Net.Http` to construct clients, requests, responses and content.
This example prepares a request locally without sending it.

```fsharp
import dotnet::System.Net.Http as Http

let client = Http.HttpClient()
let request = Http.HttpRequestMessage Http.HttpMethod.Get "https://example.com"
let result = (request.Method.Method, client.Timeout.TotalSeconds > 0.0)
request.Dispose()
client.Dispose()
result  // ("GET", true)
```

For synchronous network access, call `client.Send request`. Read the body
before disposing the response. The following function only sends a
request when called.

```fsharp
import dotnet::System.Net.Http as Http
import dotnet::System.IO as IO

let readText (client: Http.HttpClient) (url: string) =
    let request = Http.HttpRequestMessage Http.HttpMethod.Get url
    let response = client.Send request
    let reader = IO.StreamReader (response.Content.ReadAsStream())
    let result = (response.IsSuccessStatusCode, reader.ReadToEnd())
    reader.Dispose()
    response.Dispose()
    request.Dispose()
    result
```

Reuse the client across calls and dispose it when finished. Synchronous
calls block the executing thread. Direct imports require `Native` and can use the host's
network access even without the standard library's `Network` permission.
See [trust and targets](#trust-and-targets) before enabling them.

## Asynchronous calls

Use `fscript --permissions Native,Threading script.fss` for trusted scripts
that call asynchronous .NET methods. An imported `Task` returns a `unit task`.
A `Task<T>` returns a task of the usual FScript projection of `T`. For example,
`Task<string[]>` produces a `string list task` and `Task<string?>` produces
a `string option task`. Start an operation by calling the method. Use
`Task.await` where the result is needed.

```fsharp
import dotnet::System.IO as IO

let readBoth (left: string) (right: string) =
    let first = IO.File.ReadAllTextAsync left
    let second = IO.File.ReadAllTextAsync right
    Task.awaitAll [first; second]
```

Both reads can make progress before the script waits. Results follow input
order. You can also use `Task.continueWith`, `Task.whenAll` and `Task.whenAny`.
An omitted optional `CancellationToken` receives `CancellationToken.None`.
The caller cannot provide a token to an imported async method.

Await dependent work before disposing the response.

```fsharp
import dotnet::System.Net.Http as Http

let fetch (client: Http.HttpClient) (url: string) =
    let response = client.GetAsync url |> Task.await
    let body = response.Content.ReadAsStringAsync() |> Task.await
    response.Dispose()
    body
```

A synchronous exception starting the call fails immediately. After a
task is returned, conversion happens on completion. Faults, cancellation
and conversion errors surface when awaited and fail the script even if
the result is ignored. The execution scope joins outstanding tasks before
it returns. These calls need no extra `Task.spawn`.

Only the outer return type can be `Task` or `Task<T>`. Nested tasks,
task inputs, required cancellation tokens, `ValueTask`, async enumerables,
asynchronous delegates and async methods with output parameters are unsupported.

## Interfaces and abstract classes

Use a public interface or abstract class in an annotation or receive it from
a .NET member. The declared type determines which members are visible,
including inherited interface members. Calls dispatch to the implementation
on the original object. You cannot construct an interface or abstract class.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Text as Text
import dotnet::System.Globalization as Culture

let encoding: Text.Encoding = Text.Encoding.UTF8
let bytes = encoding.GetBytes "A" // [65]
let provider = Culture.CultureInfo.InvariantCulture
let date = Bcl.DateTime.ParseExact "20261225" (provider: provider) (format: "yyyyMMdd")
date.Year // 2026
```

For a concrete imported object, visible FScript extensions take priority.
Applicable public CLR members come next. Supported public interfaces can
also expose explicitly implemented instance methods, properties and default
indexers. The same projection and permission checks apply. Unrelated
interfaces with equally applicable members produce an ambiguity error
listing their declaring interfaces.

Select a specific method or readable property with `Alias.IContract.Member value`.
Pass additional arguments after the receiver. The receiver supplies the
only argument for a parameterless method. For example, with `import
dotnet::System as Bcl`, `Bcl.IDisposable.Dispose stream` selects that contract.
A public static member on the interface keeps its existing spelling.
For an ambiguous indexer, use a value already typed as the required interface.
Interface-qualified calls do not introduce implicit boxing or downcasts.

At an imported call, a nominal reference can stand in for an implemented
interface or a base class. Here the provider is a `CultureInfo` and the
parameter expects `IFormatProvider`. This also works inside an option for a
nullable parameter. It preserves object identity. FScript function parameters,
result annotations and unapplied function types still require exact types.

Among otherwise matching overloads, an exact reference parameter wins over
a wider one. A narrower interface or base class wins only when its other
parameters are equally or more specific. Unrelated interfaces and conflicting
preferences across arguments remain ambiguous.

There is no implicit boxing, conversion to `System.Object`, downcast or
conversion of list elements by inheritance. FScript cannot define derived
classes or implement interfaces. [Closed generic interfaces](#closed-generic-classes-and-interfaces)
can also appear as nominal types. Compatibility with a base or interface at
an imported call does not introduce subtyping into FScript functions.

## Enum values and flag extensions

Use `Alias.Type.Member` to name an enum constant. The same spelling works in
patterns. Nested types keep their enclosing name, for example
`Bcl.Environment.SpecialFolder.MyDocuments`.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Text.RegularExpressions as Rx

let (valid, uri) = Bcl.Uri.TryCreate "https://example.com" Bcl.UriKind.Absolute
let options = Rx.RegexOptions.IgnoreCase.combine Rx.RegexOptions.Multiline
let matched = Rx.Regex.IsMatch "Hello" "^hello$" options

let day: Bcl.DayOfWeek = (Bcl.DateTime 2026 12 25).DayOfWeek
let weekend =
    match day with
    | Bcl.DayOfWeek.Saturday -> true
    | Bcl.DayOfWeek.Sunday -> true
    | _ -> false

(valid, matched, weekend)
```

This returns `(true, true, false)`. Every enum has its own nominal type.
A different namespace alias for the same type is fine. Integers and other
enums cannot be substituted. Enum values support equality, including inside
lists, options and tuples. Two names for the same value compare equal and
match the same pattern. A CLR enum can also contain unnamed values, so
include an unguarded catch-all even if you list every declared member.

Enums marked with .NET's `[Flags]` attribute provide four extension functions.
The argument must have the receiver's type. Each operation leaves the receiver
unchanged. You can bind a partial application such as `let add = options.combine`.

The same flags support bitwise operators directly. For example, write
`Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Multiline` to set both flags.
Complement inverts every bit of the underlying type, including unnamed bits.
Each extension evaluates the receiver and mask once in that order.

| Expression | Equivalent for bound values | Result |
| --- | --- | --- |
| `options.combine mask` | `options \|\|\| mask` | Set every bit in the mask |
| `options.remove mask` | `options &&& ~mask` | Clear every bit in the mask |
| `options.toggle mask` | `options ^^^ mask` | Invert every bit in the mask |
| `options.has mask` | `(options &&& mask) = mask` | Test that every bit is set. A zero mask always passes. |

All eight signed and unsigned integer backing types preserve their bits.
Display and interpolation use symbolic names when possible, including
comma-separated flag combinations. Unnamed values without a complete
symbolic representation print as numbers. Avoid depending on which alias
is printed. Explicit numeric conversions and enum parsing are out of scope.

### Constant flag patterns

```fsharp
import dotnet::System.Text.RegularExpressions as Rx

let mask = Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Multiline

let describe (options: Rx.RegexOptions) =
    match options with
    | Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Multiline -> "exact"
    | other when other.has mask -> "both plus extras"
    | _ -> "missing a flag"

let extra = mask ||| Rx.RegexOptions.Singleline
(describe mask, describe extra, describe Rx.RegexOptions.IgnoreCase)
```

This [sample](../../samples/dotnet/flag-patterns.fss) returns
`("exact", "both plus extras", "missing a flag")`. The first case compares
the entire bit pattern. Additional bits prevent a match. The guard checks
whether every requested bit is present, even when other bits are set.

Combine qualified members of one imported `[Flags]` type using `|||`, `&&&`,
`^^^`, `~` and parentheses. The result may be zero or an unnamed value.
Complement preserves the underlying width. Aliases of the same type are
allowed. Mixing types, combining ordinary enum members or using a binding
or function call as an operand is an error. For a computed mask use
`| actual when actual = mask -> ...`. A single ordinary enum member remains
a valid literal pattern. Include an unguarded fallback for uncovered values.

## Supported signatures

The `dotnet::` resolver looks up public members on visible types in System namespaces. The framework set covers assemblies containing
Object, Console, Uri, File, Regex, SHA256, Process, IPAddress, HttpClient, JsonDocument, Point and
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
| Concrete collection result with one supported `IEnumerable<T>` element type | list of the projected element type |
| `Dictionary<K,V>`, `IDictionary<K,V>`, `IReadOnlyDictionary<K,V>` | `V map[K]` |
| `ReadOnlyDictionary<K,V>` result | `V map[K]` |
| `Environment.GetEnvironmentVariables()` | `string map` |
| Public enum, including nested enums | Nominal enum type |
| Supported class, interface or struct | Opaque nominal type |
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

Collection arguments are isolated from CLR mutations. Calls that can modify or retain a container receive a copy.
Results are eagerly copied into immutable lists. A lazy sequence runs once,
including its effects, and its enumerator is disposed even if conversion fails.
Only use finite results that fit in memory. An unbounded enumerable can exhaust
memory. Elements can be supported scalars, objects, lists, maps or their nullable forms.
Snapshots copy the container and preserve the identity of class elements. Arrays
must be one-dimensional and zero-based.

### Nested collections

The same projection applies at each level, for both framework and NuGet
imports. For example, `int[][]` and `List<List<int>>` both become
`int list list`. A `Dictionary<string,byte[]>` becomes `int list map`.
An `IEnumerable<Dictionary<string,int>>` becomes `int map list`.

```fsharp
import dotnet::System.Linq as Linq
import dotnet::System.Collections.Generic as Generic

let rows = Linq.Enumerable.Chunk [3;1;2] 2
let flat = Linq.Enumerable.SelectMany rows (fun row -> row)
let table = Generic.Dictionary<string,int list> { ["z"] = [3]; ["a"] = [1;2] }
let selected = Generic.CollectionExtensions.GetValueOrDefault table "a" []
(rows, flat, selected)  // ([[3;1];[2]], [3;1;2], [1;2])
```

[Run the complete example](../../samples/dotnet/nested-collections.fss) with
`fscript --permissions Native samples/dotnet/nested-collections.fss`.
The [NodaTime example](../../samples/nuget/nested-collections.fss) also shows
how a NuGet value keeps its imported type through chunking, reversing and
flattening. Run `fscript --permissions Native samples/nuget/nested-collections.fss`
to see `[26;25]`.

Each occurrence gets its own container, even if the script passes the same
row twice. Changing an inner array in a library cannot change the script's
row. Imported class instances inside a row retain their identity. Each
map keeps FScript key ordering. Numeric range checks and nullability apply
at the corresponding depth. For instance, an array with nullable inner
string arrays projects to `string list option list`.

Use finite collections. Rectangular CLR arrays such as `int[,]` and
self-referential enumerable types have no nested list projection.

### Concrete collection results

A public, concrete reference type in the framework or library graph can be read as a
list when it implements a single `IEnumerable<T>` with a supported element
type. Disposable containers are excluded. FScript enumerates the result at
the call, so any lazy work or failure happens there. For example, use
`List.length` on a projected `MatchCollection` and retain access to each
match's properties.

```fsharp
import dotnet::System.Text.RegularExpressions as Rx

let matches = Rx.Regex.Matches "red blue" "[a-z]+"
let words = List.map (fun m -> m.Value) matches
(List.length matches, words)  // (2, ["red";"blue"])
```

This conversion applies to results only. A list argument can still supply
an array or one of the supported generic list interfaces. It cannot supply
an arbitrary concrete collection parameter.

### Dictionaries and maps

Dictionary results become immutable FScript maps. String, integer and Boolean
keys use FScript ordering. A string key uses ordinal comparison. A CLR
dictionary's custom comparer and insertion order do not carry over. Conversion
fails if two distinct keys would become the same FScript key. Keys and values
use the usual checked numeric conversions. Values can also be supported
objects or options. A snapshot preserves the identity of class values.

```fsharp
import dotnet::System.Linq as Linq
import dotnet::System.Collections.Generic as Generic

let byLength = Linq.Enumerable.ToDictionary ["blue"; "red"] String.length
let word = Generic.CollectionExtensions.GetValueOrDefault byLength 4 "missing"
let added = Generic.CollectionExtensions.TryAdd byLength 5 "green"
(Map.keys byLength, word, added, Map.count byLength)  // ([3;4], "blue", true, 2)
```

Map arguments are passed as fresh CLR dictionaries. Compiled code can
serve `CollectionExtensions.GetValueOrDefault` directly from the map
when values need neither option nor nested collection conversion. This optimization does not expose
the backing dictionary to user code. Here `TryAdd` succeeds
on that copy and the original map still has two entries. Use `Map.add` to
keep an updated map. A missing reference value from
`CollectionExtensions.Remove` is returned as `(false, None)`. For an integer
value the CLR default produces `(false, 0)`.

Use `Map.empty` for an empty FScript map. The direct constructor
`Generic.Dictionary<string,int>()` also returns a map snapshot. Its type
arguments name the key and value types explicitly. The value type may be
`string`, `int`, `bool`, `float`, a supported nominal import or a list or map
of these types. Use `int list map` for string keys or `int list map[bool]`
for Boolean keys. A copy
constructor such as `Generic.Dictionary<string,int> scores` takes an existing map.

`Environment.GetEnvironmentVariables()` has a legacy `IDictionary` signature.
FScript checks its entries as string keys and values. Other non-generic
dictionaries have no automatic projection. Use `variables["HOME"]` to look
up one entry in the snapshot without printing the whole environment.

### Collection conversion costs

An `IEnumerable<T>` argument alone gives no guarantee that the callee
will only read the list. Unknown methods, including package methods, receive
a fresh container. A method can keep or modify that copy without changing the
original list. A list returned to the script is an eager snapshot.

For selected read-only LINQ overloads, [compiled calls](../guides/compiler-optimizations.md#read-only-linq-and-reversal)
can read existing list storage. For example, `Linq.Enumerable.Sum values`
can sum an `int list` without copying it. The interpreter retains the ordinary
conversion. Avoid passing the same large list to a CLR method once per
element. See the [measurement guide](../../benchmarks/dotnet-interop/README.md).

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

### Output parameters

Leave pure .NET `out` parameters out of the argument list. FScript returns
their values in declaration order, after the ordinary result when there is
one. Supply `()` if no input parameters remain.

| CLR method | FScript call | Result |
| --- | --- | --- |
| `R M(A, out B)` | `M a` | `R * B` |
| `R M(out B, A, out C)` | `M a` | `R * B * C` |
| `void M(out B)` | `M()` | `B` |
| `void M(out B, out C)` | `M()` | `B * C` |
| `void M()` | `M()` | `unit` |

```fsharp
import dotnet::System as Bcl
import dotnet::System.Net as Net

let parseNumber text =
    match Bcl.Int32.TryParse text with
    | (true, value) -> Some value
    | _ -> None

let parsed = ["42"; "bad"] |> List.map parseNumber
let (quotient, remainder) = Bcl.Math.DivRem 17 5
let (year, month, day) = (Bcl.DateOnly 2026 12 25).Deconstruct()
let (valid, address) = Net.IPAddress.TryParse "invalid"

(parsed, quotient, remainder, year, month, day, valid, address)
```

This returns `([Some 42;None], 3, 2, 2026, 12, 25, false, None)`.
A false return still carries the outputs supplied by .NET. For example,
`Bcl.Int32.TryParse "bad"` returns `(false, 0)`. The wrapper above chooses
to convert that pair to `None`. A nullable reference with a conditional
`NotNullWhen(true)` contract remains an option in the tuple.

Outputs follow the same numeric, nullability, object and collection conversion
rules as ordinary results. An overflow fails the call. Inputs are evaluated
once in order, and the method runs once even when the script ignores the
result. If it throws, no tuple is produced.

Tuple patterns and return annotations can select overloads with the same
inputs. For example, these two calls select different methods.

```fsharp
import dotnet::System as Bcl

let time = Bcl.TimeOnly 14 30 55
let (hour, minute) = time.Deconstruct()
let (h, m, second) = time.Deconstruct()

(hour, minute, second)
```

Without a result constraint, `time.Deconstruct()` is ambiguous. Only pure
output parameters on methods are supported. Constructors with by-reference
parameters, `ref`, explicit `in` references, mixed input/output references,
pointers and by-reference returns are excluded.

### Overloads

Each occurrence selects its own overload. Prefer a complete application with
the supplied number of arguments when available. Resolve remaining choices
using the inferred function signature. The expected result can constrain
the choice, including the tuple pattern for [output parameters](#output-parameters).
See [member selection](./supported-types.md#extension-member-selection) for
FScript extensions and [interface conversions](#interfaces-and-abstract-classes)
for compatible receivers and arguments.

For identical projected inputs compare the following criteria in order.
The first difference decides.

1. Fewer collection adaptations (arrays win over generic collections).
2. Fewer numeric conversions.
3. Fewer nullable lifts.
4. Fewer [inserted defaults](#named-and-optional-arguments).
5. No output parameters.
6. A non-generic method.

Runtime values and reflection order never break ties. Conversion failures
never retry another method.

When type inference leaves a nullable argument unconstrained, prefer the plain
input form. A partial application prefers the shorter matching prefix if the
extra arguments remain unconstrained. A bare overloaded reference may need an
annotation, such as `let abs (x: int) = Bcl.Math.Abs x`. Equally ranked matches
fail before evaluation. For example, `Bcl.Math.BigMul 1 2` selects the exact
Int64 inputs and returns the high and low halves `(0, 2)`. Constraining the
result to a single `int` leaves the Int32 and UInt32 overloads tied.

Parameter arrays require an explicit list. Object projection covers public, non-nested
classes, interfaces and non-generic structs from the framework set and the library graph. The scalar and collection rules
above take precedence. Async-only disposable objects, standalone delegate values,
enumerables outside the supported shapes, byref-like types and additional numeric
types are excluded. Fields other than enum constants and task
arguments remain unsupported.

### Paired read-only span overloads

Direct framework and NuGet imports first resolve an ordinary public method
or constructor, including named arguments, defaults, generic inference and
conversion ranking. An ambiguous call remains ambiguous. The resolver then
prefers a **unique** matching overload on the same declaring type with one
or more of these input substitutions:

| Ordinary parameter | Paired parameter |
| --- | --- |
| `T[]` | `ReadOnlySpan<T>` |
| `string` | `ReadOnlySpan<char>` |

The member name, calling convention, generic arity and constraints, return
type, parameter names, order, directions, defaults and remaining types must
match. Compare generic signatures before substitution. Element types and
nullability must agree. A nullable or optional input cannot itself become a
span. If zero or multiple counterparts qualify, retain the original binding.
Properties and indexers keep their existing accessors.

All targets call the selected member. Matching signatures do not guarantee
equivalent behavior. When an API implements the two overloads differently,
the span implementation is observable. A failed conversion or call never
retries the array or string overload. Checked numeric conversions apply
before forming the span. No span value enters FScript. A span-only API,
mutable `Span<T>`, span results and pointers remain unsupported.

### Closed generic classes and interfaces

Write the type arguments after the imported name, including in annotations
and before a static member. Both framework and NuGet library imports support
this syntax.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Collections.Generic as Generic
import dotnet::System.Linq as Linq

let label: Bcl.Lazy<string> = Bcl.Lazy<string> "scores"
let comparer = Generic.Comparer<int>.Default
let sorted = Linq.Enumerable.OrderBy [3;1;2] (fun n -> n) comparer
let pair = Bcl.Tuple<string,int> label.Value (List.length sorted)
pair.Item1
```

Here `label.Value` is a `string`. A plain type parameter preserves the
chosen type, while a nullable reference result can introduce an option.
FScript specializes constructors, methods, properties and interface members
using the closed type. The comparer satisfies `IComparer<int>` at the call
to `OrderBy`. This conversion preserves the object and leaves the binding's
type unchanged. A method can also return a closed interface directly.

Explicit arguments can be `bool`, `string`, `int` (Int64), `float` (Double),
imported nominal types including other closed classes and interfaces, and
supported lists and maps. Lists select arrays and maps select dictionaries.
The CLR checks generic constraints during binding. Supply every type
argument. Open types and general-purpose generic structs are unsupported.
The usual callback restrictions apply, so a constructor that stores an
FScript function for later invocation is unavailable.

Collection projection takes precedence. The [dictionary constructor](#dictionaries-and-maps)
produces a map snapshot. There is no live `Generic.List<int>` constructor.

### Read-only CLR indexers

```fsharp
import dotnet::System.Text.Json as Json

let document = Json.JsonDocument.Parse "[41,42]"
let score = document.RootElement[1].GetInt32()
document.Dispose()
score
```

For an imported object, `value[key]` calls a public instance getter on the
default indexed property. The key must select a supported overload taking
one argument. A JSON element accepts an integer array position. Use
`element.GetProperty "name"` for a named JSON property. The
[NodaTime sample](../../samples/nuget/indexer.fss) shows a string indexer.
The getter determines the projected result type.
A missing property or invalid position that throws in .NET fails at the
access in FScript. List and map snapshots still return options on lookup.
Index assignments, multi-argument indexers and direct calls to property
accessors are unavailable.

See the [framework example](../../samples/dotnet/generic-types.fss) and
the [NodaTime zone lookup](../../samples/nuget/indexer.fss).

### Generic methods

Call a generic method using ordinary arguments. FScript infers the type
arguments from the call and its expected result. The following calls work
without writing any CLR type arguments.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Linq as Linq

let unique = Linq.Enumerable.Distinct [1; 1; 2] // [1;2]
let reversed = Linq.Enumerable.Reverse ["a"; "b"] // ["b";"a"]
let repeated = Linq.Enumerable.Repeat (count: 2) (element: "x")
let combined = Linq.Enumerable.Concat unique [3; 4] // [1;2;3;4]
let empty: string list = Linq.Enumerable.Empty()
let typed: int list = Linq.Enumerable.Distinct []
let day: (bool * Bcl.DayOfWeek) = Bcl.Enum.TryParse "Friday"
```

For `Distinct`, the parameter is `IEnumerable<T>`. The first list supplies
`int` as its element type, so the call selects `Distinct<Int64>`. An empty
list alone cannot identify its element type. Give the result an annotation,
as in `typed`. The tuple annotation on `day` supplies the type of the CLR
output parameter.

- A type argument can be `int` (Int64), `float` (Double), `bool` (Boolean),
  `string` (String), or a supported nominal CLR type, including an enum.
  An option uses a nullable value type or a nullable reference.
- Each occurrence of the same type parameter must agree. For example,
  `Concat [1] ["two"]` fails before execution. Distinct type parameters can
  differ, as in `Bcl.HashCode.Combine "key" 42`.
- One imported reference selects one closed method. Use separate references
  to call the same method at different types. An annotation such as
  `let reverse: int list -> int list = Linq.Enumerable.Reverse` fixes the type
  before passing the function elsewhere.
- When a method takes an unconstrained `T`, an FScript list selects a CLR
  array and a map selects `Dictionary<K,V>`, recursively. An explicit CLR
  parameter such as `List<List<T>>` still receives that exact shape. Inside
  a CLR call, equality follows the CLR type. For example, LINQ `Distinct`
  keeps both rows of `[[1];[1]]` because each row is a separate array.
  Use FScript equality for structural comparisons.
- A plain `T` preserves the chosen type. A nullable generic return can add
  an option for a reference. For example, `Linq.Enumerable.FirstOrDefault empty`
  returns `None` for the empty string list above. An empty list of plain
  integers gives the CLR default `0`.

Unsatisfied CLR constraints and unresolved type arguments are type errors.
Method type arguments are inferred. Methods requiring dynamic code
generation or unreferenced metadata remain unavailable.

### Synchronous callbacks

Pass an FScript function directly where a supported .NET method expects a
delegate. For example, `Select` infers the lambda input from the list and the
result element type from the lambda body. A second parameter selects the
indexed overload. Indices start at zero.

```fsharp
import dotnet::System.Linq as Linq
import dotnet::System.Text.RegularExpressions as Rx

let factor = 2
let doubled = Linq.Enumerable.Select [1; 2; 3] (fun n -> n * factor)
let labels = Linq.Enumerable.Select doubled (fun n i -> $"{i}. {n}")
let total = Linq.Enumerable.Aggregate doubled (fun a b -> a + b)
let text = Rx.Regex.Replace "Hello 42" "[0-9]+" (fun m -> $"[{m.Value}]")
(doubled, labels, total, text)
```

This returns `([2;4;6], ["0. 2";"1. 4";"2. 6"], 12, "Hello [42]")`.
The regex callback receives a `Match` object. Passing a string in its place
still selects the string replacement overload.

| Delegate | FScript function |
| --- | --- |
| `Func<T, R>` | `T -> R` |
| `Func<T, U, R>` | `T -> U -> R` |
| `Action<T>` | `T -> unit` |
| `Predicate<T>` | `T -> bool` |
| `Comparison<T>` | `T -> T -> int` |
| `MatchEvaluator` | `Rx.Match -> string` |

A parameterless delegate takes `()`. A delegate with multiple parameters
receives curried arguments in CLR order. The usual projections apply in
both directions, including checked numeric conversions and options.
The callback must have a supported signature. Use an annotation on a named
function if several overloads could accept it.

Callback parameters are enabled for `System.Linq.Enumerable`, `System.Array`,
`Regex.Replace`, `AggregateException.Handle` and `SpinWait.SpinUntil`.
Other signature restrictions still apply. The collection passed to an array
method is a copy. For example, `Array.Sort` with a comparison returns unit
and leaves the original list unchanged.

A callback runs on the calling thread during the imported call. Collection
results are fully enumerated before control returns to FScript. This includes
ordered LINQ results, which become ordinary lists and cannot supply the
ordering state for `ThenBy`. A callback can read captured bindings or call
other imports. Exceptions propagate and stop the call. Late and cross-thread
invocations fail before running script code.

Delegates cannot be returned as values or registered for events, deferred
work or asynchronous execution. Native permission is still required.

### Named and optional arguments

Direct imports follow the [FScript call rules](function-annotations.md#named-arguments-and-defaults).
Give each named argument its own parentheses. A piped value fills the next
positional slot, so `3.0 |> Bcl.Math.Pow (y: 2.0)` computes `9.0`.
Constructors and methods use the exact CLR parameter names. The receiver
and pure output parameters are excluded. The resolver checks each candidate
against supplied names before ranking. When conversion costs tie it prefers
the candidate needing fewer inserted defaults.

```fsharp
import dotnet::System as Bcl
import dotnet::System.Text.Json as Json

let a = Json.JsonElement.Parse "42"
let b = Json.JsonElement.Parse "7" (options: Json.JsonDocumentOptions())
let date =
    Bcl.DateTime
        (day: 25)
        (year: 2026)
        (month: 12)
let tomorrow = date.AddDays (value: 1.0)
let (ok, number) = Bcl.Int32.TryParse (s: "42")
(a.GetInt32(), b.GetInt32(), tomorrow.Day, ok, number)
```

The CLR default for `options` is a zero-initialized `JsonDocumentOptions`.
Optional inputs cannot be supplied positionally. In older scripts replace
`Parse "42" (Json.JsonDocumentOptions())` with the named form above.
Supported metadata defaults include representable scalar and enum constants,
null for option projections and zero-initialized projected structs without an
explicit parameterless constructor. Supply an explicit named argument when
a default cannot be represented.

### Reading overload diagnostics

Direct imports report type errors before evaluation. The CLI shows the source
location and up to four examples per group, with a count of omitted examples.
Candidate entries pair CLR signatures with their projected FScript types.

| Expression | What to check |
| --- | --- |
| `Bcl.Math.Abs "42"` | Argument 1 is a string. Pass an `int` or `float`. A pipeline points to the piped argument. |
| `Bcl.Math.Abs` | Select a signature with a type annotation. An annotation cannot separate CLR signatures that project to the same FScript type, as in the `BigMul` example above. |
| `Text.Encoding()` | An abstract class cannot be constructed. Use `Text.Encoding.UTF8` or construct `Text.UTF8Encoding()`. |
| `Rx.Regex.Replace "ab" "." (fun m -> 42)` | Argument 3 must return a string for each match. Use `fun m -> m.Value` to keep the matched text. |

A partial application such as `let power = Bcl.Math.Pow 2.0` remains
a function. Selecting a member on it can identify the missing required
parameter. Supply the exponent when calling `power`.

Lookup distinguishes unknown names, missing public members and unsupported
signatures. Framework names resolve against the known framework assemblies.
[NuGet namespaces](#nuget-libraries) expose types from explicitly declared
library roots. Transitive dependencies alone do not introduce importable names.

Hosts can call `DotNetDiagnostics.tryGet` on a caught `TypeException` to
retrieve the issue, source span, member, candidates and rejection details
without parsing the message. Argument positions start at one and exclude the
receiver and output parameters. Ordinary type errors return `None`.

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
For async imports also grant `Threading` and register the task operations
used by the script. A minimal registration is
`HostInterop.ofExternsWithPermissions (HostPermissions.Native ||| HostPermissions.Threading) TaskFunctions.all`.
The ordinary loading functions keep their existing behavior. Source-only loading
does not read other files. The JavaScript target has no .NET resolver.

For `nuget::`, load a manifest with `EnvironmentLoader.loadWithInfoAndPermissions`
and keep the resulting `LoadedEnvironment`. Use `ScriptHost.loadFileWithEnvironment`
or `ScriptHost.loadSourceWithEnvironment`. A registration alone carries no
library lookup authority. Source-only loading still rejects file imports.

C# and .NET output use direct calls. Native AOT support also depends on the
target method's own compatibility. Serialized LIR records the selected method.
An LIR interpreter host must explicitly provide matching bindings and permissions
through `LirInterpreter.executeWithDotNetImports`. Loading IR alone never
authorizes a call. To reconstruct the descriptors for package imports, pass the
same environment's `Libraries` and `Registration` to
`DotNetImports.prepareFileWithLibraries` or `prepareSourceWithLibraries`.
Use the same pinned package graph for compilation and execution.

## Editor integration

`DotNetImports.prepareDocument` accepts a source snapshot, optional library
catalog, registration, prelude, optional root, entry name and an imported-source
callback. It returns the prepared program and bindings, record label spans
and file prefix map. A prelude participates in overload inference and is omitted
from the returned program. Supply the same prelude during final inference.
With a root, the callback supplies each imported file after the usual path and
cycle checks. Without a root, file imports are rejected. The callback decides
whether to use unsaved buffers or files on disk.

Create one `DotNetImports.EditorCatalog` per loaded environment. Its namespace
and type lists distinguish framework imports from manifest libraries. Member
descriptions include script signatures, parameter names, optionality and
reflection metadata for documentation. Instance lookup uses the prepared
program's native type identities and the file's System import status. The
editor must filter metadata by permissions. Preparing a document does not
execute the script or call its imported methods. Trusted provider registration
still occurs during environment loading.

## REPL and debugger

Start `fscript --config samples/nuget/fscript.toml --permissions Native` in a
terminal from the repository root. Submit each line separately.

```fsharp
import nuget::NodaTime as Time
let christmas = Time.LocalDate 2026 12 25
let tomorrow = christmas.PlusDays 1
tomorrow.Day
import dotnet::System.IO as IO
let reader = IO.StringReader "first\nsecond"
reader.ReadLine()
reader.ReadLine()
reader.Dispose()
```

The date expression returns `26`. The two reads consume different lines.
Aliases, functions and objects survive successful submissions. Use explicit
`Dispose()` when keeping a disposable across prompts. Grant `Native,Threading`
for async APIs. A failed submission cannot undo external effects.

For a complete script or a multiline function, enter `#begin` at an empty
prompt, paste the code, then enter `#end` on its own line. This lets overload
resolution and pattern matching see the entire submission. Automatic VS Code
REPL sessions use the selected manifest and send multiline direct imports
as a block. Start a new terminal to change the loaded package graph.

For [debugging](debugger.md), select a manifest granting the same permissions
under `[runtime]` and declaring the required library packages. Break after
the call to inspect the result. Watches can read safe stored values. Run
methods and computed getters explicitly in script code.
