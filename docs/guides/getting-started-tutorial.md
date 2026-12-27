# FScript Getting Started Tutorial

## Goal

Write a script, read the type checker's feedback, transform data with the standard library. Later sections cover modules and embedding. You can run the examples separately unless a section names several files.

## Get FScript

Install the released CLI with the .NET 11 SDK using `dotnet tool install --global MagnusOpera.FScript`, or on macOS with `brew install magnusopera/tap/fscript`. Run `fscript version` to check the installation. The released tool can lag behind this checkout.

### Build from source

From the `FScript` root, use the .NET 11 SDK to run the batch pricing sample.

```sh
dotnet run --project src/FScript -- samples/batch-pricing.fss
```

You should see `([12;3;10], [228;87;190], 505)`. Replace `fscript` in the commands below with `dotnet run --project src/FScript --` to run that checkout. For container builds see [Terrabuild](terrabuild.md).

## 1. Run your first script

Save this in `pricing.fss`.

```fsharp
let quote seats =
  let price = if seats >= 10 then 19 else 29
  seats * price

quote 12
```

Run `fscript pricing.fss`. The last expression calls `quote` and the interpreter prints `228`. Change the input to `3` for `87`. Try `quote "three"` to see a type error before execution. Restore a number before continuing.

No permission is needed to display the final value. Examples that explicitly call `Console.writeLine` need `IO`. Save this one as `hello.fss`.

```fsharp
let name = Env.Arguments |> List.tryHead |> Option.defaultValue "world"
Console.writeLine $"Hello {name}"
```

Run `fscript --permissions IO --no-result hello.fss -- Ada`. The separator `--` sends `Ada` to the script. `--no-result` suppresses the final `()`, so you see just `Hello Ada`. For interactive exploration run `fscript` with no arguments. See the [REPL guide](repl.md).

## 2. Bindings and expressions
The last expression gives a block its result. Indentation defines the block. An ordinary `let` binding keeps its value.

```fsharp
let a = 40
let b = 2
let result = a + b
Console.writeLine $"result = {result}"
```

Short block example:

```fsharp
let describe x =
  if x > 0 then
    "positive"
  else
    "zero-or-negative"
```

Zero-argument functions use `()` in both the declaration and the call:

```fsharp
let greet () = "hello"
Console.writeLine (greet ())
```

Pipelines are supported:

```fsharp
let text =
  "fscript"
  |> fun x -> $"{x}-lang"

Console.writeLine text
```

## 3. Basic types

FScript supports the following scalar/basic types:
- `string`
- `int`
- `float`
- `unit` (`()`)
- `bool`

```fsharp
let projectName = "fscript"   // string
let retries = 3               // int
let ratio = 0.75              // float
let enabled = true            // bool
let nothing = ()              // unit
```

## 4. Flow control

FScript provides expression-based control flow:
- `if ... then ... elif ... else ...`
- `for ... in ... do ...` over a list
- `match ... with ...`

### if / elif / else
```fsharp
let classify n =
  if n < 0 then
    "negative"
  elif n = 0 then
    "zero"
  else
    "positive"
```

### for ... in ... do
```fsharp
for value in [1; 2; 3] do
  Console.writeLine $"{value}"
```

### match
```fsharp
let describe value =
  match value with
  | Some x -> $"some:{x}"
  | None -> "none"
```

## 5. Core data types

### List
```fsharp
let numbers = [1; 2; 3]
let doubled = numbers |> List.map (fun n -> n * 2)
Console.writeLine $"{doubled}"
```

### Option
```fsharp
let maybeName = Some "Ada"
let label = maybeName |> Option.defaultValue "unknown"
Console.writeLine label
```

### Tuple
```fsharp
let pair = ("pkg", 3)
```

### Record
```fsharp
type Project = { Name: string; Version: int }
let p = { Name = "core"; Version = 1 }
Console.writeLine p.Name
```

### Map
```fsharp
let scores = { ["math"] = 18; ["science"] = 20 }
let maybeMath = scores |> Map.tryGet "math"
Console.writeLine $"{maybeMath}"
```

Map keys can be `string`, `int`, `bool`, or a union whose cases all have no payload:

```fsharp
type Priority = | Low | High
let status = { [200] = "ok"; [404] = "not-found" }
let flags = { [true] = "enabled"; [false] = "disabled" }
let messages = { [Low] = "later"; [High] = "now" }
let getOk m = m |> Map.tryGet 200
let ok = status |> getOk |> Option.defaultValue "unknown"
```

No annotation is needed for `getOk`: its key argument fixes the map key type to `int`. Each map uses one key type and one value type. Optional annotations use `value map[key]`, such as `string map[int]` or `string map[Priority]`. The legacy `int map` means `int map[string]`, and is the preferred spelling for string keys.

Lists also support optional zero-based indexing:

```fsharp
let values = [10; 20; 30]
let first = values[0]
Console.writeLine $"{first}"
```

### Discriminated union
```fsharp
type Result =
  | Ok of string
  | Error of string

let success = Ok "done"
let failure = Error "failed"
```

## 6. Pattern matching
Pattern matching is central in FScript.

### Option
```fsharp
let readName value =
  match value with
  | Some name -> name
  | None -> "missing"
```

### List
```fsharp
let describe items =
  match items with
  | head :: tail -> $"head={head}, tail-size={List.length tail}"
  | _ -> "empty"
```

### Tuple
```fsharp
let describePair pair =
  match pair with
  | ("ok", code) -> $"success:{code}"
  | (kind, code) -> $"{kind}:{code}"
```

### Record
```fsharp
let cityLabel address =
  match address with
  | { City = c } -> c
```

### Map
```fsharp
let scores = { ["a"] = 1; ["b"] = 2 }
match scores with
| { ["b"] = value; ..rest } -> (Some value, rest)
| _ -> (None, scores)
```

### Discriminated union
```fsharp
type Result = Ok of string | Error of string
let statusMessage result =
  match result with
  | Ok value -> $"ok: {value}"
  | Error message -> $"error: {message}"
```

### Guards with `when`
Use `when` to add a boolean condition to a case.

```fsharp
let classify n =
  match n with
  | x when x < 0 -> "negative"
  | x when x = 0 -> "zero"
  | _ -> "positive"
```

## 7. Partial matching (record and map)
Record and map patterns are partial in FScript.
You can match only the fields/keys you care about; extra entries are allowed.

### Record

```fsharp
type User = { Name: string; Role: string; Team: string }

let label user =
  match user with
  | { Name = n; Role = "admin" } -> $"admin:{n}"
  | { Name = n } -> $"user:{n}"
```

### Map

```fsharp
let metadata =
  { ["name"] = "core"
    ["owner"] = "platform"
    ["tier"] = "gold" }

let summary values =
  match values with
  | { ["name"] = name; ["owner"] = owner } -> $"{name} by {owner}"
  | _ -> "unknown"
```

You can also capture the remaining map entries:

```fsharp
let removeName values =
  match values with
  | { ["name"] = _; ..rest } -> rest
  | _ -> values
```

## 8. Functions and recursion
Curried functions are the default.

```fsharp
let add x y = x + y
let inc = add 1
Console.writeLine $"{inc 41}"
```

Recursive functions use `let rec`:

```fsharp
let rec fib n =
  if n < 2 then n
  else fib (n - 1) + fib (n - 2)
```

## 9. Stdlib
FScript ships with a preloaded stdlib focused on functional collection workflows.

Read `xs |> List.fold add 0` as `List.fold add 0 xs`. The pipe supplies the final argument. In a signature, `'a` stands for one type shared by all its appearances.

| Need | Choose |
| --- | --- |
| A transformed sequence | `List.map` |
| Only successful parses | `List.choose Int.tryParse` |
| A safe first match | `List.tryFind`, then `match` or `Option.defaultValue` |
| One accumulated result | `fold` with an explicit initial value |
| Every intermediate result | `scan`, including the initial value |
| A keyed lookup | `Map.tryGet` |

Try these together in [batch pricing](../../samples/batch-pricing.fss). For a total alone, `List.fold (fun total n -> total + quote n) 0 seats` avoids storing every price.

```fsharp
let values = [1; 2; 3]
let doubled = values |> List.map (fun n -> n * 2)

let chosen = Some 42 |> Option.defaultValue 0

let m = { ["a"] = 1; ["b"] = 2 }
let hasA = m |> Map.containsKey "a"
(doubled, chosen, hasA) // ([2;4;6], 42, true)
```

Save this concurrent example as `work.fss` and run `fscript --permissions Threading,IO work.fss`.

```fsharp
let pending = Task.spawn (fun () -> 40 + 2)
let answer = Task.await pending
Console.writeLine $"{answer}"
```

Tasks use the native type form `'a task`. Spawned thunks run concurrently, `Task.await` synchronizes on the result, and task failures remain fatal runtime errors.

The core library (`List`, `Option`, `Map`, `String`, scalar helpers, and `ignore`) is always available. `Console`, `Task`, `Fs`, `Json`, `Regex`, `Xml`, `Hash`, and `Guid` require runtime registration and are enabled by default in the CLI. JavaScript hosts supply their own runtime capabilities.

Full reference:
- [Standard library signature index](https://github.com/FScriptLang/FScriptLang.github.io/blob/main/docs/next/reference/stdlib-reference.md)
- [`docs/specs/stdlib-functions.md`](../specs/stdlib-functions.md)

## 10. Imports and file modules

Save both files below, then run `fscript --permissions IO main.fss`. The first line of output should be `42`.

`main.fss`:

```fsharp
import "shared/math.fss" as Math
Console.writeLine $"{Math.sum 20 22}"
```

`shared/math.fss`:

```fsharp
let sum a b = a + b
```

Notes:
- imported files are `.fss`,
- import cycles are fatal,
- imported symbols must be accessed through the explicit alias (`Math.sum`, `Common.join`, ...).

## 11. Hosting, exports, and sandboxing (advanced)
FScript is designed to be embedded.
At the host boundary, scripts can expose explicit entry points while the host controls capabilities and security.

Mark top-level bindings with `[<export>] let` when a host must discover them:

```fsharp
type Command = { Command: string; Arguments: string; ErrorLevel: int }

[<export>] let dispatch (command: string) =
  [{ Command = "echo"; Arguments = command; ErrorLevel = 0 }]

let exportedName = nameof dispatch // "dispatch"
```

When designing the boundary, remember that
- a reference cell or a host resource can be shared by several functions,
- external operations depend on the functions a host exposes,
- sandboxing is enforced by host decisions (filesystem root, allowed functions, execution controls).

When embedding, keep this mindset:
- expose only needed externs,
- keep filesystem/network boundaries explicit,
- enforce execution and resource limits in the host, with process isolation when hard termination is required.
- see [`docs/specs/embedding-fscript-language.md`](../specs/embedding-fscript-language.md) for the embedding API,
- see [`docs/specs/external-functions.md`](../specs/external-functions.md) for extern design/registration,
- see [`docs/specs/sandbox-and-security.md`](../specs/sandbox-and-security.md) for the full security model.

### When performance matters

Use [the interpreter](./repl.md) while experimenting. For repeated work, compare [compiled execution](./compilation.md) on the same inputs. A known `List.fold` can compile to a direct loop. Choose the simplest operation that expresses the intended result, then [measure the optimized code](./compiler-optimizations.md#collections).

## 12. Next steps
- [Sample guide and expected output](../../samples/README.md)
  - [`samples/types-showcase.fss`](../../samples/types-showcase.fss)
  - [`samples/patterns-and-collections.fss`](../../samples/patterns-and-collections.fss)
  - [`samples/quicksort.fss`](../../samples/quicksort.fss)
  - [`samples/map-matching.fss`](../../samples/map-matching.fss)
  - [`samples/imports-and-exports.fss`](../../samples/imports-and-exports.fss)
- Specifications index: [`docs/specs/README.md`](../specs/README.md)
- Architecture index: [`docs/architecture/README.md`](../architecture/README.md)
- [`samples/`](../../samples/)
