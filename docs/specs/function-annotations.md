# Function Annotations Specification

## Purpose
This document specifies type annotations for function parameters and returns in FScript.

## Annotation positions
- Let-bound function parameters.
- Let-bound function returns.
- Lambda parameters.

## Supported forms

### Let-bound functions
- Unannotated:
  - `let f x = x`
- Unit parameter:
  - `let f () = 42`
- Annotated parameter:
  - `let f (x: int) = x + 1`
- Annotated return:
  - `let f x : int = x + 1`
- Annotated parameter + return:
  - `let f (x: int) : int = x + 1`
- Mixed parameters:
  - `let f (x: int) y = y`

### Lambdas
- Unannotated:
  - `fun x -> x`
- Unit parameter:
  - `fun () -> 42`
- Annotated:
  - `fun (x: int) -> x + 1`

## Syntax rule
- `()` is valid as a unit parameter in both let-bound functions and lambdas.
- A [single-case union parameter](syntax-and-indentation.md#single-case-union-parameters) infers its type from the constructor. It can appear alongside annotations, as in `let scale (Distance x) (factor: float) : Distance = Distance (x * factor)`.
- Annotated parameters use parenthesized form `(name: Type)`.
- Let-bound function returns use `: Type` after all parameters and before `=`.
  - `let f x y : int = x + y`
- A single-name value binding may also have an annotation, as in `let value: int = 1`. The annotation constrains the whole initializer. This works at the top level and in local bindings.
- A [bounded integer](supported-types.md#bounded-integers) annotation checks literals at compile time. For example, `let value: 0..15 = 16` fails during inference.

## Named arguments and defaults

Put positional arguments first. Enclose each named argument in its own
parentheses, `(name: expression)`. The colon introduces a value at a call
site and a type in a parameter declaration. Calls can span multiple lines.

```fsharp
let greet (name: string) (prefix: string = "Hello") = $"{prefix} {name}"
let standard = greet "Ada"                    // "Hello Ada"
let custom = greet "Ada" (prefix: "Hi")      // "Hi Ada"
let french =
    greet
        (prefix: "Bonjour")
        (name: "Ada")
let piped = "Ada" |> greet (prefix: "Bonjour")
```

A default belongs to an annotated parameter on a named `let` function.
Required parameters come first. Defaults are constants checked at the
declaration, even on unused functions. Supported values include integer,
floating-point, Boolean and string literals, unit, `None` and imported
enum constants. An optional parameter of type `int` is an ordinary `int`
inside the function. Use `int option` explicitly when absence is meaningful.

```fsharp
let scale x y (factor: int = 2) (offset: int = 0) = x * y * factor + offset
let times = scale 3            // int -> int
let a = times 4                // 24
let b = scale 3 4 (factor: 5) (offset: 10) // 70
let answer (value: int = 42) = value
let c = answer()               // 42
let d = answer (value: 7)    // 7
```

Only required parameters participate in currying. Once they are supplied,
omitted optional parameters receive their defaults. Overrides are named-only.
When all parameters are optional, pass `()` to select all defaults. A bare
reference remains a function. Its ordinary function type, including when passed
to a higher-order function, contains only required arguments or a unit input.

Names are case-sensitive and come from the directly referenced declaration.
A named call must supply every required argument exactly once. Unknown names,
duplicates, multiple labels inside one pair of parentheses and positional
arguments after a named argument are errors. Write `f (x: 1) (y: 2)` for a named call. The expression
`f (1, 2)` still passes a single tuple.

A pipeline into a direct named call evaluates the input once, before the
other arguments. It fills the next positional parameter. For example,
`4 |> scale 3 (factor: 5) (offset: 10)` supplies `y` and returns `70`.
Naming that same parameter again is an error. Named arguments do not
create a partial application.

Expressions run once in written order. Parameter names are not part of an
arrow type, so an arbitrary function value cannot be called by name.
See the [sample](../../samples/named-arguments.fss) and the
[.NET rules](direct-dotnet-interop.md#named-and-optional-arguments).

## Generic functions

A function can introduce a named type variable by using it in an annotation, as in
`let identity (value: 'a) : 'a = value`. Occurrences of the same name share one type
within the function's annotation scope.

A declaration can give its type parameters explicitly.

```fsharp
let pair<'left, 'right> (left: 'left) (right: 'right) = (left, right)
let inferred = pair 42 "answer"
let explicit = pair<int, string> 42 "answer"
```

Type arguments follow the declared parameter order. The opening angle bracket
in an expression touches the function name. Ordinary calls infer the arguments.
Explicitly declared parameters are unconstrained and distinct. A body that
forces one to be numeric or equates two declared parameters is a type error.
Recursive bindings use monomorphic references within their own recursive group.

## Supported annotation type syntax
- Named/basic and applied types: `int`, `float`, `numeric`, `string`, `Node`, `Box<int>`
- Postfix containers:
  - `int list`
  - `Node option`
  - `Node map`
- Tuple:
  - `(int * string)`
- Function:
  - `int -> string`
  - `(int -> string) list`
- Structural record (single-line):
  - `{| City: string; Zip: int |}`
  - `{| Meta: string map; Next: Node option |}`
- Declared-type-by-shape record (single-line):
  - `{ City: string; Zip: int }`
  - this form must resolve to exactly one declared record type with matching shape.
- Inline record annotation fields are parsed as single-line, semicolon-separated field lists.

## Type-checking semantics
- An annotation constrains parameter type during inference.
- A return annotation constrains the inferred function result type.
- Body usage unifies against the declared annotation.
- Inferred function types include annotated parameter and return constraints.
- `numeric` annotations introduce fresh constrained variables, accepting `int`, `float`, or a bounded integer type. Body usage establishes relationships between them; `let add (x: numeric) (y: numeric) : numeric = x + y` ties both arguments and the result to one concrete type per application.
- A concrete numeric annotation narrows a shared numeric relationship without conversion: `let add x (y: int) = x + y` infers `(x: int) -> (y: int) -> int` and rejects float arguments.

## Practical use
- Annotations are useful for making function argument intent explicit.
- Example:
  - `let display_node (node: Node) = $"{node.Value}"`
  - `let format_address (address: {| City: string; Zip: int |}) = $"{address.City} ({address.Zip})"`
  - `let increment x : int = x + 1`
