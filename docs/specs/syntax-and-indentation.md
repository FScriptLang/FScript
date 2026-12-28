# FScript Syntax and Indentation Specification

## Purpose
This document describes the concrete syntax accepted by the interpreter and the layout (indentation/newline) rules used by the lexer/parser.

## File and program structure
- A program is a sequence of top-level statements.
- Top-level statements are:
  - `import "relative/path/file.fss" as Alias` directives
  - [`import dotnet::System.IO as IO`](./direct-dotnet-interop.md) for trusted .NET scripts
  - [`import nuget::NodaTime as Time`](./direct-dotnet-interop.md#nuget-libraries) for configured libraries
  - `type` / `type rec` declarations
  - `let` / `let rec` bindings
  - [`use` bindings for disposable .NET objects](direct-dotnet-interop.md#disposable-objects)
  - `[<export>] let` / `[<export>] let rec` bindings
  - expressions
- Parsing is layout-aware: the lexer emits `Indent`/`Dedent` tokens from leading whitespace.
- Comments use `//` line-comment syntax.

Backend `Import` requires exactly a target module path and member name, a complete function signature, and no body. It cannot be combined with `export` and is not allowed in expression blocks. The legacy evaluator reports an explicit error if an imported function is called; compiled consumers use the retained target linkage.

## Module visibility

Each source file is a module. Declarations are public by default. Place the
`private` keyword after `let` or `type` and after `rec` when present. It applies
to all names in a tuple binding or mutually recursive group and to all cases of
a private union. Local bindings cannot use the modifier. Combining `private` with
`[<export>]` is an error.

```fsharp
let private offset = 2
let rec private count n = if n = 0 then offset else count (n - 1)
type private Status = | Active | Former
type Person =
    { Name: string
      private Age: int }

let create name = { Name = name; Age = 40 + count 1 }
```

A field modifier starts at the same column as the other fields. Existing brace
and alignment rules apply. See [record visibility](supported-types.md#record-visibility).

An import, including a second alias or a transitive import, gives no access to
private declarations. Public declarations must not expose private types through
parameters, results, public fields or union payloads. This includes nested types
and inferred signatures. A public function can use private helpers internally.

## Integer literals

Expressions, literal patterns and range endpoints accept decimal digits or a `$` prefix followed by hexadecimal digits (case insensitive). A single underscore may separate adjacent digits in the same integer, as in `12_34_56` or `$ff_ff`. Missing digits, leading, repeated or trailing separators after the prefix, and separators in floats are invalid. The prefix `$"` still starts an interpolated string.

## Core expression forms
- Literals: `int`, `float`, `bool`, `string`, `()`
- Variables and function application by whitespace:
  - `f x y`
  - `f x (size: 42, offset: 1)` supplies [named arguments](function-annotations.md#named-arguments-and-defaults) in a single final group. Each entry requires a name, a colon and an expression. Separate entries with commas or line breaks. Keep `(` with the first named argument and `)` with the last.
  - `f (x = 42)` passes a Boolean comparison. Write the separating space here. Adjacent `f(x = 42)` is a syntax error.
  - `f (x, y)` passes one tuple. A tuple can also be the value of a named argument, as in `f (point: (x, y))`.
- Lambda:
  - `fun x -> expr`
  - `fun () -> expr`
  - `fun (x: int) -> expr`
- Let expression (layout style):
  - `let x = expr`
  - `let x: Type = expr` for single-name value bindings
  - `type byte = 0..255` for [bounded integers](supported-types.md#bounded-integers)
  - `let f () = expr`
  - `let (a, b) = expr` (tuple destructuring)
  - `let rec f x = ... and g y = ...`
  - nested via blocks
  - tuple destructuring is supported for non-`rec` `let` bindings only
  - `[<export>] let` requires a single identifier binding (tuple patterns are rejected)
  - `[<export>] let` is only valid on top-level `let` bindings
  - `[<export>]` is the case-sensitive export attribute; `export` remains a valid ordinary binding, parameter, and field name.
  - Only `[<export>]` and `[<export(staticData)>]` mark an export, including through the JavaScript facade. A recursive group exports all its members with the same metadata.
- Conditionals:
  - `if cond then a else b`
  - `elif` desugars to nested `if`
- For loop:
  - `for x in listExpr do bodyExprOrBlock`
- Match:
  - `match expr with | ...`
  - case guards: `| pattern when condition -> expr`
  - [Constant expressions](#constant-patterns) match their folded literal, for example `| 21 + 21 -> "answer"`.
  - record patterns in cases: `{ Field = pattern; ... }`
  - Nested record patterns accept dotted paths. `{ Address.City = city; Address.Zip = 75000 }` expands to `{ Address = { City = city; Zip = 75000 } }`. The leaf accepts any ordinary subpattern, including a literal, variable, wildcard or union case. Guard scope and coverage use the expanded pattern.
  - A structural type pattern such as `{| Address.City: string |}` checks the nested shape without binding a value. A declared type pattern such as `{ Address.City: string; Address.Zip: int; Name: string }` requires unique declared shapes at each level. Include a fallback case.
  - map patterns in cases support keyed lookup and extraction:
    - keyed lookup: `{ ["key"] = v }`
    - multiple keys: `{ ["a"] = x; ["b"] = y }`
    - optional tail capture: `{ ["a"] = x; ..tail }`
    - dynamic extraction (preserved): `{ [k] = v; ..tail }`
  - union case patterns in cases: `Case` and `Case pattern`
- Records:
  - literal `{ Name = "a"; Age = 1 }`
  - multiline record literals keep `{` on the same line as the first field and `}` on the same line as the last field
  - multiline example:
  ```fsharp
  { Name = "a"
    Age = 1 }
  ```
  - field access `p.Name`
  - copy-update `{ p with Age = 2 }`. The first update can start on the next line after `with`. Keep the closing brace with the final field.
  - A dotted path updates a nested field. For example, `{ person with Address.City = "Paris"; Address.Zip = 75000 }` copies the address and the person. The original records and all unmentioned fields keep their values. See the [nested records sample](../../samples/nested-records.fss).
  - The base runs once. Assignments run in source order, carrying previous changes forward. Expressions on the right still refer to the original bindings. Paths can share a prefix, but a dotted update cannot repeat a path or replace both a parent and its child.
  - Each nested step must exist and accept the supplied type. Structural updates (`{| person with Address.City = "Paris"; Active = true |}`) can still add fields at the outer level.
  - [Direct .NET property updates](direct-dotnet-interop.md#updating-properties-with-with) use the same syntax. Class aliases observe the writes and structs are copied.
- Maps:
  - empty `{}`
  - literal `{ ["a"] = 1; ["b"] = 2 }`
  - update/merge with spread `{ ["a"] = 1; ..tail }`
  - map entries always use bracketed keys (`[expr] = value`)
  - record entries use field assignments (`Field = value`)
  - when braces are empty (`{}`), the literal is a map
  - keys are bracketed expressions (`[expr]`) and must infer to `string`, `int`, `bool`, or a payload-free union
  - multiline map literals keep `{` on the same line as the first entry and `}` on the same line as the last entry
  - multiline example:
  ```fsharp
  { ["a"] = 1
    ["b"] = 2 }
  ```
- Lists:
  - literal `[1; 2; 3]`
  - index access `xs[0]`
  - list index keys must infer to `int`
  - list index access returns an option value
  - [imported CLR indexers](direct-dotnet-interop.md#read-only-clr-indexers) use the same syntax and return the projected getter result
  - `[a; b; c]`
  - multiline examples:
  ```fsharp
  [1
   2
   3]
  ```
  - block delimiter style (opening `[` or closing `]` on its own line) is invalid
  - range `[a..b]`
  - `::`, `@` (list-only)
  - multiline list literals keep `[` on the same line as the first element and `]` on the same line as the last element
- Tuples:
  - `(a, b, c)`
- Options:
  - `Some x`, `None`
- Discriminated unions:
  - constructors in expressions: `Case`, `Case payload`
- Other:
  - `raise "message"`
  - `typeof Name`
  - `nameof identifier`
  - interpolated strings `$"hello {name}"` (placeholders accept regular expressions, including string literals)

## Constant patterns

Write `match n with | 21 + 21 -> true | _ -> false` to match the integer
`42`. A constant pattern is folded before type inference and coverage
checking. The result follows ordinary literal rules, including contextual
integer bounds. Group a calculation used as a payload, as in `Some (6 * 7)`.

- Integer and float literals support `+`, `-`, `*`, `/` and numeric comparisons.
  The operands must have the same type. Integer division truncates toward
  zero. Only integers support `%`.
- Integer literals and [imported flag constants](direct-dotnet-interop.md#constant-flag-patterns)
  support `~`, `&&&`, `^^^` and `|||`. Keep operands in one type.
- `=` compares two integers, floats, strings or Booleans of the same type.
  `&&` and `||` combine Boolean constants. Both sides must be valid constants.
- Parentheses and operator precedence follow the expression rules below.
  Division or remainder by zero, signed division overflow and non-finite
  float arithmetic results are errors even in unreachable cases.

Calls, variables and other runtime expressions are invalid as operands.
A lowercase name alone still binds a value. To compare with an existing
binding, write `| actual when actual = expected -> ...`. Pattern checking
never calls user code.

## Operator precedence
From highest to lowest:
1. Prefix complement `~`
2. `* / %`
3. `+ -`
4. Bitwise AND `&&&`
5. Bitwise XOR `^^^`
6. Bitwise OR `|||`
7. `@`
8. `::`
9. `= < > <= >=`
10. `&&`
11. `||`
12. `|>`

Prefix complement includes member and index access. Write `~(f x)` to
complement a function result and `f ~x` to pass a complemented argument.
The binary bitwise operators associate to the left. They evaluate both
operands in order. Only `&&` and `||` short-circuit.

```fsharp
let read = 1
let write = 2
let both = read ||| write
let canWrite = both &&& write = write
let readOnly = both &&& ~write
let toggled = readOnly ^^^ write
(canWrite, readOnly, toggled) // (true, 1, 3)
```

See [bitwise types](supported-types.md#type-inference-model) and
[.NET flags](direct-dotnet-interop.md#enum-values-and-flag-extensions).

## Indentation and layout rules

### General block behavior
- After constructs that accept block bodies (`let`, `fun`, `if/else`, `for`, etc.), a newline followed by increased indent opens a block.
- A block ends on matching dedent.
- For non-empty brace/list forms (`{...}` and `[...]`), opening/closing delimiters cannot be on their own lines:
  - opener must share a line with the first item
  - closer must share a line with the last item
  - empty literals (`{}` and `[]`) remain valid

### Single-case union parameters

Named functions and lambdas accept `(Case name)` in any parameter position.
The unqualified uppercase case must be the only case of a discriminated union
and carry a payload. A single variable binds the whole payload, including a
tuple or record. Nested patterns and partial cases are rejected. The argument
has the union type and the variable has the payload type. A later parameter
can shadow the binding. Ordinary currying and partial application apply.

```fsharp
type Distance = Distance of float
let double (Distance x) = Distance (x * 2.0)
let unwrap = fun (Distance x) -> x
unwrap (double (Distance 3.0)) // 6.0
```

### Resource bindings

At the start of a statement, `use name = expression` and
`use name: Type = expression` bind one synchronous .NET resource. The
initializer may use an indented block. Write `use _ = expression` if only
the lifetime matters. Elsewhere `use` remains an ordinary identifier.

A local binding scopes over the remaining statements of its block, which
must end in an expression. A top-level binding scopes over the rest of the
file. See [disposable objects](direct-dotnet-interop.md#disposable-objects)
for cleanup order, explicit disposal and fail-fast behavior.

### Let parameter alignment
- Single-line function declarations remain valid:
  - `let f x y = expr`
- Multiline parameter declarations are valid when all continuation parameter lines are aligned to the same column:
```fsharp
let format_address (address: {| City: string; Zip: int |})
                   (name: string) = $"{address.City} ({name})"
```
```fsharp
let format_address (address: {| City: string; Zip: int |})
                   (name: string) =
    $"{address.City} ({name})"
```
- If a continuation parameter starts at a different column, parsing fails.

### Multiline lambda arguments in call chains
- Lambda bodies can be written on the next indented line inside parenthesized function arguments.
- After the closing `)`, pipeline continuation (for example `|>`) remains valid.
```fsharp
let main =
    [0..9]
    |> List.map (fun i ->
        i)
    |> List.iter Console.writeLine
```
```fsharp
let main =
    [0..9]
    |> List.map (fun i ->
        i |> fib |> fun x -> $"{x}")
    |> List.iter Console.writeLine
```

### Match exhaustiveness

- Every `match` expression must cover the inferred scrutinee type. Missing coverage is a type error at the match expression before evaluation.
- Coverage combines unguarded cases, including nested tuple, record, option, list, and union patterns. Both Boolean values must be covered. Open literal types such as integers and strings require a catch-all for the remaining values.
- For maps, `{}` covers the empty map. A single entry with unconstrained key and value patterns and an optional unconstrained remainder covers nonempty maps. More specific map patterns and record type-test patterns do not contribute to the exhaustiveness proof.
- Guarded cases and patterns with repeated binding names do not establish coverage. Use an unguarded wildcard or variable for values the other cases cannot prove they cover.
- Multiline `match` case lines must all start at the same column.
- First case column must be at or deeper than the `match` column.

### Type declaration field alignment
- `type`/`type rec` record declarations support:
  - single-line `{ A: int; B: string }`
  - compact multiline with newline-separated fields (`{ A: int\n  B: string }`)
- In multiline type declarations, field-start columns align exactly.

### Map layout examples
All of the following map literal layouts are valid:

```fsharp
{ ["format_address"] = "address formatting"; ["make_office_address"] = "office address constructor" }
```

```fsharp
{ ["format_address"] = "address formatting"
  ["make_office_address"] = "office address constructor" }
```

### Multiline union declaration layout
- `type`/`type rec` union declarations support:
  - single-line: `type Shape = | Point | Circle of int`
  - multiline:
    - `type Shape =`
    - indented case lines starting with `|`
- The multiline union block ends on dedent.

### Block-local let with multiline expression continuation
- A block-local `let` value can use multiline expression continuations (for example list literals containing multiline record literals) as long as the block still ends with a final expression.

```fsharp
let build_ops command =
    let ops = [ { Command = "docker"
                  Arguments = command
                  ErrorLevel = 0 } ]
    ops
```

- Compact list layout with multiple multiline record items is also supported:

```fsharp
let ops =
    [ { A = 1
        B = 2 }
      { A = 3
        B = 4 } ]
```

## Type declaration forms
- Map key annotations use `value map[key]` (for example `string map[int]` or `int map[Priority]`); `value map` remains the string-keyed shorthand.
- Non-recursive:
  - `type Person = { Name: string; Age: int }`
- Explicit recursive:
  - `type rec Node = { Value: int; Next: Node option }`
- Union:
  - `type Shape = | Point | Circle of int`
- Recursive union:
  - `type rec Tree = | Empty | Node of (int * Tree list)`

## Inline type annotations in parameters
- Parameter annotations accept inline record types:
  - structural: `let format_address (address: {| City: string; Zip: int |}) = ...`
  - structural lambda: `fun (x: {| Name: string; Tags: string list |}) -> ...`
  - nested structural fields: `{| Address.City: string; Address.Zip: int |}` is shorthand for `{| Address: {| City: string; Zip: int |} |}`. Each level permits additional fields.
  - declared-type-by-shape: `let say_hello (person: { Name: string }) = ...`
  - nested declared-type-by-shape: `{ Address.City: string; Name: string; Address.Zip: int }` expands to `{ Address: { City: string; Zip: int }; Name: string }`. The inner shape must resolve first. See [named record resolution](supported-types.md#named-record-declarations).
- Inline record annotation fields are `;`-separated in single-line form.
- Inline record annotations, type patterns and record value patterns merge shared path prefixes in first occurrence order, including interleaved siblings. A repeated path or a parent and descendant at the same level is a parse error in either order. Dotted paths apply only through record fields. Use an explicit nested type or subpattern to traverse a container such as `option`.
- Record declarations and record construction retain simple field names. See [annotations and matching](../../samples/annotations-and-matching.fss).
- Let-bound function return annotations are supported before `=`:
  - `let f x : int = x + 1`

## Import directive
- Import uses explicit alias syntax:
  - `import "shared/helpers.fss" as Helpers`
- Imports are top-level only.
- Imported symbols are available only through the alias selected by the importer.
  - `import "shared/helpers.fss" as Helpers` exposes symbols under `Helpers.*`.
- `dotnet` and `nuget` are contextual after `import`. All three forms share one file-local alias space. Quoted paths remain file imports.
- File import loading is recursive.
- Cycles are fatal and reported as parse errors.
- File paths in imports must be `.fss`.
- Import resolution is file-relative:
  - `import "x.fss" as X` resolves from the directory of the file containing the directive.
- Paths are normalized before loading:
  - relative segments like `.` and `..` are collapsed.
- Resolved files must stay inside the configured sandbox root (`RootDirectory`).
  - escaping the root is a parse error.
- A file already loaded once in the import graph is skipped on subsequent imports.
  - imports are effectively deduplicated.
- `import` must appear before executable/type code in a file.
- Parse/type/eval errors include file-aware spans (`file`, `line`, `column`) so failures in imported files point to the offending source.

## Backend import attributes

- A bodyless target function import uses `[<Import("module/path", "Member")>] let name : complete -> signature`.
- An imported record schema uses `[<Import("module/path", "TypeName")>] type Name = { Field: type; ... }`.
- `Import` takes exactly two non-empty arguments and is valid only on a top-level type declaration or bodyless typed `let`.
- Imported record field spelling is preserved exactly for backend adapters. Target-specific restrictions are enforced by each backend.
- Other top-level type and `let` attributes are retained as structured name, string/identifier arguments, and source span for compiler consumers. Unknown attributes do not change language semantics by themselves.

## Static export metadata

`[<export>]` carries no metadata. `[<export(staticData)>]` carries one optional data value. The attribute may precede `let` on the same line or its own line. Duplicate export attributes, destructuring exports, type exports, local exports, and combinations with backend `Import` are rejected.

The data grammar permits primitive literals (including signed numeric literals), unit, homogeneous lists, tuples, records with unique fields, option constructors, and script/host union constructors with optional static payloads. Parentheses group data. Constructor names may be qualified. Union constructors are resolved against type declarations, never ordinary value bindings; ambiguous names require qualification. Lists and constructor payloads are checked with the normal type unifier. Empty lists require no host-supplied element type.

Variable references, calls, operators, interpolation, lambdas, `nameof`, `typeof`, control flow, and record updates are outside this grammar. No expression evaluator or host callback participates in metadata construction. Hosts do not register an expected metadata type. They receive the inferred type and static value and validate their application protocol.

```fsharp
type Cacheability = Never | Remote
type Flag = Dispatch | Cache of Cacheability
[<export([Dispatch; Cache Never])>]
let dispatch context = context
```

Export attributes support a newline before the declaration. Metadata nodes retain source spans. LSP completion inside metadata offers constructors and data literals rather than executable functions; incomplete attributes preserve preceding declarations for completion. Hover describes the export contract, and metadata constructor occurrences participate in navigation and references. Attributed function bodies retain ordinary symbol, parameter-hint, and navigation behavior.

## Extension functions

```fsharp
type Distance = Distance of float
let double (this Distance x) = Distance (x * 2.0)
let scale (this Distance x) factor = Distance (x * factor)
let private triple (this d: Distance) = d.scale 3.0
let d = Distance 1.0
let times = d.double().scale
let result = times 3.0
```

The contextual keyword `this` marks the first parenthesized parameter of a named
top-level function. Use a single-case union parameter or an explicitly typed
receiver. The marker is invalid in lambdas, nested declarations and subsequent
parameters. `(this: int)` still declares an ordinary parameter named `this`.

Only dot syntax selects an extension. No ordinary or module-qualified value
binding is introduced. If the receiver is the sole declared parameter, the
call requires `()`, even when the result is a function. Otherwise the remaining
parameters follow ordinary application, including an explicit unit argument.
An adjacent empty call binds before a following dot. Partial application
captures the receiver once and produces an ordinary function.

Extensions are visible from their declaration onward, with the usual recursive
group rules. A direct import attaches public members regardless of alias.
Private and indirectly imported extensions stay in their respective modules.
A local declaration may override an imported member for subsequent calls.
A second local declaration or second distinct import of the same receiver
type and member name is an error at that declaration or import. Importing the
same declaration twice through aliases introduces one member. See
[member selection](supported-types.md#extension-member-selection).
