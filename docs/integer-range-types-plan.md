# FScript integer range types

Let script authors express which integers are valid for a value or field. Bounded integers must satisfy FScript’s [`numeric` constraint](specs/supported-types.md).

## In scope

- Name an integer range with `type byte = 0..255`.
- Use ranges directly in record types, as in `type color = { bank: 0..15 ; offset: 0..255 }`.
- Support type annotations on single-name value bindings at the top level and in local scopes.
- Require explicit widening and narrowing for typed values. Only signed integer literals can take a range type from context.

## Range bounds

Both endpoints must be signed 64-bit integer literals. Bounds are inclusive. Accept negative bounds such as `-128..127` and single-value ranges such as `0..0`. Reject reversed bounds, out-of-domain literals, and computed endpoints at compile time.

## Range identity

Each named range declaration creates a distinct integer type. Equal or nested bounds never make distinct named types assignable to one another.

Anonymous ranges are interchangeable exactly when both bounds match. Two fields declared as `0..255` can exchange values directly. A named `byte` stays distinct from `0..255`. Different anonymous ranges also require conversion, even when one contains the other.

```fsharp
type byte = 0..255
type opacity = 0..255
let b: byte = 42
let invalid: opacity = b          // Compile-time error
let n: int = b                    // Compile-time error
```

## Integer literals

When a range is expected, check the literal against both inclusive bounds at compile time. This applies to annotated bindings and record fields. With no expected range, an integer literal still has type `int`.

```fsharp
let a: byte = 255                       // Accepted
let b: byte = 256                       // Compile-time error
let c: color = { bank = 3; offset = 42 } // Accepted
let x = 42
let d: byte = x                         // Compile-time error
```

Keep current inference for unannotated functions. A direct check with `TypeInfer.inferProgram` on the existing language confirmed these signatures.

| Definition | Inferred type |
| --- | --- |
| `let inc x = x + 1` | `int -> int` |
| `let twice x = x + x` | `numeric -> numeric` |
| `let add x y = x + y` | `numeric -> numeric -> numeric` |

With the new feature, `let incByte (x: byte) = x + 1` gives the literal a concrete context and returns `byte`. Do not defer literal checks to callers of an unannotated function.

## Explicit conversions

Both functions accept any integer source and an explicit destination of `int`, a named range, or an anonymous range. A single call checks the destination bounds. Widening with `Int.convert<int> b` always succeeds.

| Call | In range | Out of range |
| --- | --- | --- |
| `Int.convert<opacity> b` | Returns an `opacity` directly from a `byte` | Impossible for these equal bounds |
| `Int.convert<byte> n` | Returns a `byte` | Raises a runtime error |
| `Int.tryConvert<0..15> n` | Returns `Some` with the bounded value | Returns `None` |

## Checked arithmetic

Arithmetic preserves the bounded operand type. Both operands must have the same type. A signed literal can acquire that type if it fits. Equality and ordering use the same matching rule and return `bool`.

Check every arithmetic result at runtime, including intermediate results and operations inside generic functions. Raise an error if the mathematical result exceeds either bound. Detect signed 64-bit overflow before a wrapped value can pass the bounds check.

```fsharp
let add x y = x + y
let b: byte = 100
let c = add b b      // byte, 200
let d = b + b + b    // Runtime error on the second addition
let e = b + 256      // Compile-time error on the literal
```

## Approved implementation plan

Start with one example that exercises inference, generic arithmetic and failure reporting.

```fsharp
type byte = 0..255
let add x y = x + y
let b: byte = 255
let one: byte = 1
let result = add b one
```

The checker should infer `byte` for the result. Execution should report that 256 exceeds `byte` at the addition. With ordinary integer arguments, the same function should return 256. Test both instantiations in the same program to detect leaked type information.

### 1. Parse ranges and preserve identity

- Extend [the syntax tree](../src/FScript.Language/Ast.fs) and [parser](../src/FScript.Language/Parser.fs) with a range declaration and a range type expression. Reuse the token for `..` in type positions. Allow inline ranges in fields, annotations and conversion targets. Preserve spans for both bounds.
- Handle the minus sign and magnitude together for signed literals. The [lexer](../src/FScript.Language/Lexer.fs) currently parses the magnitude as an Int64 first. Test the minimum signed integer and both values just outside the domain. Produce source diagnostics on overflow.
- Add a bounded integer case to [semantic types](../src/FScript.Language/Types.fs) with both endpoints and an optional declaration identity. Compare named ranges by resolved declaration and anonymous ranges by bounds. Preserve the display name for diagnostics, signatures and tooling.
- Verify negative and equal bounds, reversed bounds, same-name declarations across scopes, and unchanged list ranges, slicing and subtraction.

### 2. Check literals and operators

- Extend [type inference](../src/FScript.Language/TypeInfer.fs) so bounded types satisfy `numeric` while keeping exact type matching. Never equate a bounded type with `int` during unification.
- Delay defaulting an integer literal until its context is known. Carry the literal value and span so a bad literal points to the source. Test both operand orders, function arguments, annotations, record construction and updates, branches and collections. An already bound `int` cannot be retyped.
- Keep the shared operand and result type for `+`, `-`, `*` and `/`. Extend integer remainder to matching bounded operands. Check comparisons, equality and generic calls against the same identity rules. Preserve existing behavior for plain integers and floats.

### 3. Prove checked execution in the reference evaluator

- Resolve the destination of each conversion during type checking. Retain the target in the executable expression, following the typed target handling used by `Json.deserialize`. Reject noninteger sources and destinations. Check the argument once and distinguish failed conversion from an error evaluating the argument.
- Prototype a bounded runtime value carrying an Int64 and its range in [the reference evaluator](../src/FScript.Language/Eval.fs). Attach it when materializing typed literals, converting and decoding. This lets generic closures retain the bounds without specializing every closure. Keep plain `VInt` behavior intact.
- Route ordinary evaluation, tracing and the literal shortcut through the same arithmetic rules. Detect machine overflow before checking the range. Preserve division by zero errors. Include the operation, source location, expected range and actual result when representable.
- Verify the opening example, a successful chain, intermediate failure, overflow that would wrap into range, and equivalent Fable execution. Check that `Int.tryConvert<byte> (b + one)` propagates the arithmetic failure.

### 4. Carry checks through compilation

- Follow the [typed compiler pipeline](architecture/typed-ir-and-backends.md) from resolved expressions through HIR and LIR. Retain the range type, conversion target and operation span. Validate that operands, results and declaration references agree.
- Update [specialization](../src/FScript.Compiler/LirMonomorphization.fs) to select checked operations for bounded instantiations. Keep generic execution aware of bounds in the LIR interpreter. Emit checked 64-bit arithmetic and bound checks in C# source and optimized .NET assemblies.
- Treat potentially failing operations as observable before and after specialization. Review [effect analysis](../src/FScript.Compiler/LirEffects.fs), [constant folding](../src/FScript.Compiler/LirSimplification.fs) and backend optimizations. An unused failing addition must still fail. An unreachable one must stay unevaluated.
- Round-trip range descriptors and operations through [IR artifacts](../src/FScript.Compiler/IrArtifact.fs). Verify compatibility for existing programs and reject malformed ranges or unknown encodings. Test both interpreters and both compiled targets against the same values and failure categories.

### 5. Check external inputs and tooling

- Validate bounded values recursively in [decoding](../src/FScript.Runtime/Decode.fs) and [host interop](../src/FScript.Language/HostInterop.fs). Preserve each API’s failure contract, including `None` on invalid JSON input. Test nested records, boundary values and invalid host results. Serialize as ordinary integers.
- Check type display, exported signatures, interactive sessions, debugger values, pattern matching and collection keys for accidental loss of identity. Verify that the JavaScript package preserves exact 64-bit bounds.
- Assess LanguageServer adoption against the released Language and Runtime packages. Test editor diagnostics and type displays there. Check highlighting separately if needed. Keep user manuals in the website repository.

### 6. Verify and document

Run focused language, runtime, compiler, LIR interpreter, .NET backend and conformance suites as each stage lands. Add a sample covering a bounded record, a generic calculation and a recoverable conversion failure. Run `make build` with zero warnings, `make test` and `make smoke-tests`.

Update the supported types, standard library, compiler semantics and affected hosting specifications, plus the typed IR architecture. Add an Unreleased entry and run `make format-changelog`, `make check-changelog-format` and `make verify-changelog`.
