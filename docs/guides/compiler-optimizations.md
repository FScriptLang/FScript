# Compilation and optimizations

Both native targets use the same inferred FScript types. The .NET assembly target adds passes intended to reduce calls, closure work, and unused generated code. The C# target produces a complete buildable source project and does not run those additional assembly passes.

These passes run automatically. There is no FScript CLI optimization-level switch. Native AOT is a publishing choice after assembly optimization, rather than a separate FScript language mode.

## Which target performs which work?

| Transformation | C# project | .NET assembly |
| --- | --- | --- |
| Specialize reachable polymorphic uses | Yes | Yes |
| Propagate script-defined scalar constants and prune dead branches | Yes | Yes |
| Use declared FFI purity and external-type guarantees | Yes | Yes |
| Eliminate repeated proven-pure expressions | Yes | Yes |
| Scalar-replace nonescaping internal records and forward compatible projections | Yes | Yes |
| Additional known-call and partial-application reduction | No | Yes |
| Native methods for saturated calls | No | Yes |
| Explicit per-binding FFI IL expansion | No | Opt-in |
| Proven self-tail calls converted to loops | No | Yes |
| Typed loops for known collection callbacks | No | Yes |
| Read-only LINQ inputs and immediate reversal consumers | Yes | Yes |
| Backwards traversal for a known fold over a reversed list | No | Yes |
| Propagate compatible record layouts through known collection consumers | No | Yes |
| Simplify length and emptiness checks after size-preserving operations | Yes | Yes |
| Fuse pure list pipelines with folds, counts and searches | No | Yes |
| Eliminate local tuple temporaries and use small value-type tuple carriers | No | Yes |
| Traverse native list tails through array views | No | Yes |
| Fill `List.init` results in a single indexed loop | Yes | Yes |
| Materialize filters with compact masks and exactly sized output arrays | Yes | Yes |
| Aggressive pruning of generated methods, fields, and support types | No | Yes |
| FScript-managed single-file or Native AOT publishing | No | Yes, when requested |

Building C# in Release mode still enables the C# compiler's normal optimizations. Managed assemblies receive JIT optimization at runtime; Native AOT performs native compilation at publish time. FScript does not guarantee that either toolchain will inline a particular CLR method.

## Concrete specialization

A polymorphic declaration can be instantiated at several concrete types:

```fsharp
let identity value = value
(identity 42, identity "answer")
```

Each reachable use receives a concrete representation and function signature. Specialization keys deduplicate matching instantiations and handle recursive functions before traversing their bodies. An unused pure polymorphic declaration need not appear in the output.

A reachable value must have a representable type. A final unconstrained function is a compilation error; a function with concrete arguments and a concrete result can remain a first-class value. Exported library bindings also need concrete native types. Specialization can increase code size when a function is used at many types.

## Calls, currying, and captures

The .NET backend follows known function values through bindings and partial applications. When it can prove the callee and make its captures available, it reduces a nonrecursive call into the caller's body or emits a typed method call with the supplied arguments.

```fsharp
let add amount value = amount + value
let increment = add 1
List.map increment [1..4]
```

This need not allocate a general partial-application object on each iteration. Known applications can become direct work in a typed collection loop. Captured expressions still evaluate once at the correct source position.

Functions that escape, depend on an unknown higher-order parameter, or cross an FFI callback boundary may retain typed delegates and captured environments. Compilation does not remove every closure, delegate invocation, or allocation.

## Capture cleanup after tail-loop lowering

The assembly backend specializes known captured functions before native lowering. A local partial function whose implementation and captures are known can become direct arithmetic in its consumer, including a recursive loop. Actual captures remain explicit; separate invocations retain separate immutable environments.

After tail calls become loops, the backend removes unused private native parameters and their inert arguments, then removes unreachable local closure cycles and capture snapshots. These passes iterate to a fixed point before member pruning. Delegate method-group references retain their original signatures. Calls and external property reads with possible effects or failures remain ordered. Escaping functions and unknown callbacks can still require delegates. This cleanup does not change interpreter execution or serialized LIR.

## Tail recursion

Proven saturated self calls in tail position become loops in the .NET assembly target:

```fsharp
let rec sum remaining total =
    if remaining = 0 then total
    else sum (remaining - 1) (total + remaining)

sum 1000000 0
```

The recursive call is the complete result of that branch. Next arguments are evaluated before parameters are reassigned and execution continues. The compiler recognizes tail calls behind local bindings, conditionals, and pattern decisions. Escaping closures retain captured values from their original iteration.

A call with pending work is not a tail call:

```fsharp
let rec fibonacci n =
    if n < 2 then n
    else fibonacci (n - 1) + fibonacci (n - 2)

fibonacci 20
```

The additions still need the call results, so this remains recursive. Mutual recursion is also not converted into a native loop by the current assembly pass. Do not assume arbitrary recursion is stack-safe in compiled output.

## Constant propagation

Both native targets fold scalar operations when the operands are known from FScript literals, including through local and top-level bindings.

```fsharp
let baseValue = 40
let answer = baseValue + 2

if answer = 42 then answer else raise "unexpected answer"
```

The compiler can emit `42` directly and remove the failure branch. It can also drop helpers used only by a removed branch. Short-circuiting still evaluates the left operand first and skips the right operand when the left operand determines the result. Reachable effects and arithmetic failures still run in source order.

A scalar returned by FFI stays dynamic, including when the provider declares the call pure. For example, if `baseValue` comes from an FFI call, both `baseValue + 2` and the branch that tests its result stay dynamic.

## Collections

Known list callbacks can lower to typed loops and direct calls for mapping, iteration, folding, filtering, choosing, collecting, existence tests, and searches. This avoids some delegate machinery; operations that create changed immutable collections still allocate their results.

### How list operations use storage

`List.distinct`, `List.distinctBy`, `List.groupBy` and `List.countBy` use a hash index for integer, bounded integer, Boolean and string keys. This takes linear time on average and preserves first-seen order. Structural keys and floats use FScript equality. In particular, two NaNs remain distinct.

```fsharp
["red"; "blue"; "sky"] |> List.countBy String.length
// [(3, 2);(4, 1)]
```

Stable sorting alternates two buffers. `List.sortBy` computes a key once per input. `List.sortWith` preserves comparison order, including when a callback suspends in the interpreter.

The compiler can call known `List.scan`, `List.forall` and `List.sortWith` callbacks directly. A scan includes its initial state, even for an empty list. A failing predicate stops `forall` immediately. Compiled `List.zip` and `List.indexed` fill the output directly, and `List.unzip` fills both outputs in one pass. `List.contains` uses platform equality only for compatible scalar types.

## Common-subexpression elimination

A wide expression, such as a tuple with hundreds of fields, can introduce a long chain of temporary bindings. The compiler counts uses and substitutes single-use pure values without rebuilding that chain for each temporary. It preserves evaluation order across observable operations, including calls introduced by inlining.

Both compiled targets reuse a proven-pure computation when the same typed expression has already been evaluated on every path reaching the later use:

```fsharp
let score n =
    ((n + 1) * (n + 1), (n + 1) * (n + 1))
```

The addition and multiplication can each execute once per call to `score`. The pass also handles repeated intrinsic calls, explicitly pure FFI calls, immutable aggregates, and field observations backed by pure external-type contracts. It follows immutable aliases and preserves concrete types, lexical identities, and floating-point bits, including signed zero.

An observable operation usually ends reuse. One exception is applying the same formatting or normalization function to the same immutable scalar binding. For example, after `let snapshot = Ref.get state`, changing `state` leaves `String.toLower snapshot` unchanged. The compiler can reuse that result across the write. A fresh `Ref.get state` still observes the update.

Both compiled targets can also share this work between a pure `if` arm and the next expression when that expression always needs it. The condition runs first. A calculation needed only in a skipped arm, pattern guard or short-circuit operand stays conditional.

Shared values are ordinary local bindings or previously initialized globals. Function invocations and loop iterations have separate local evaluations. No runtime lookup table, persistent cache, or memoization is introduced. Computations that are not shared retain their original expression shape after temporary cleanup.

## Dead code and effects

Generated-member reachability begins at program execution, result formatting, the executable entry point, and exported bindings. Unused generated methods, fields, runtime helpers, and types can be removed. Closed exports remain available to callers even if the script itself does not invoke them.

Observable initialization remains ordered:

```fsharp
let unused value = value + 1
let announced = Console.writeLine "starting"
42
```

The unused function can disappear, but the console write must remain. Console operations, filesystem access, tasks, imports, unknown callbacks, and failures are treated conservatively. Neither an unused result nor immutability makes I/O pure.

A generalized initializer cannot be duplicated if it performs observable work. The compiler reports a diagnostic rather than introducing a value restriction or silently repeating the effect. Move one-time effects outside the generalized function or give its boundary a concrete type.

## Trusted external purity

[FFI providers](./compile-to-dotnet.md#pure-ffi-and-external-values) can declare the same strong `Pure` guarantee used by the optimizer: deterministic, effect-free, and guaranteed to terminate successfully for valid inputs. External type guarantees additionally cover deep immutability and safe, terminating registered field reads, equality, and formatting. No callable member becomes pure just because its receiver type is pure. Implicit imported-record construction, updates, and conversions remain conservative because they may invoke CLR constructors. A pure type does not make those constructors pure; use an explicitly pure factory binding when that guarantee holds.

Both source and assembly specialization can use these contracts. An unused pure call may be removed, including through known FScript wrappers. Afterward, unused bindings and adapters can disappear; the assembly target can also omit provider dependencies that are no longer referenced. Argument expressions are analyzed separately, so `pureFunction (1 / 0)` must still fail and an argument that writes to the console must still execute.

Curried application boundaries are retained in IR. Creating a pure function value and invoking a callable returned from it are separate operations. Callback-taking FFI and known higher-order collection operations require sufficiently strong callback proofs; unknown or effectful callbacks preserve the call.

Failure is observable. Division is not considered pure unless its divisor and any signed-overflow case are proven safe. Explicit failures, potentially exhausted matches, and unproven recursive cycles remain observable even without mutation or I/O. Tail-call lowering does not establish termination. Observable generalized initializers that cannot be represented safely receive a diagnostic rather than silently disappearing.

The contracts survive resolved inference, HIR, LIR, CLR linkage, specialization, and `.fsir` serialization. Older artifacts without them load conservatively. Provider declarations are trusted promises; FScript cannot generally verify their implementations. These contracts support pruning, safe local propagation, and common-subexpression elimination in both compiled targets. They do not enable automatic memoization.

## FFI pruning and executable publishing

There are two levels of pruning:

- **Assembly generation:** remove unused generated code and external type declarations, and omit provider assemblies that the emitted program does not reference. Referenced provider DLLs remain intact.
- **Trimmed publishing:** remove unreachable code inside dependencies as well. Managed single-file output enables this when all reachable FFI bindings are static; Native AOT trims dependencies before native compilation.

SDK provider factories can return opaque delegate registrations. Sibling implementations may remain reachable through registration, and managed single-file output disables trimming when that legacy dispatch path is used. Native AOT reports `FSN7105` for a reachable legacy SDK adapter. [Typed FFI mappings](./compile-to-dotnet.md#prunable-typed-ffi-bindings) provide exact CLR calls so the linker can follow their dependencies and trim unused implementations.

Self-contained single-file output still includes a managed runtime. Native AOT produces native machine code, but neither mode embeds arbitrary input files or removes the need for normal OS libraries. See [the .NET publishing guide](./compile-to-dotnet.md#single-file-and-native-aot-executables) for runtime identifiers and toolchain requirements.

## Interpreted execution

Ordinary CLI execution and `ScriptHost` still use the AST interpreter; JavaScript embedding remains interpreted. Native specialization, call lowering, and assembly pruning are not enabled on those paths. The separate LIR interpreter executes validated IR and has its own tail-call trampoline; it does not run the .NET assembly backend's passes.

For API contracts, representations, and validation details, see the [.NET backend specification](../specs/dotnet-backends.md).

## Discarding the entry value

Compile with `--no-result` to remove the entry value as a reachability root before specialization. Pure and total computations used only for that value can disappear, including their functions, helpers, and dependencies. This can also permit an unused open pure value such as `None` to be discarded. Observable calls, potential failures, and `Env.setExitCode` writes remain roots; the option never licenses dropping failures or effects. No result-based exit-code inference is performed.

Printing remains the default. Setting an exit code is never pure, including when two writes use the same integer. Tasks may share this status, so synchronized writes remain scheduling-dependent and are not deduplicated or reordered.

## Temporary records and representation conversions

Both compiled targets scalar-replace internal record temporaries used only by field projections, updates, or compatible width conversions. Field expressions keep their original evaluation order and execute once, including unused fields that perform I/O or fail. A projection through a compatible internal record conversion can read the original field directly. A record returned under a different internal record signature can be constructed in the destination representation.

The .NET backend repeats this cleanup after known-call reduction and reachability pruning, so removing an unused closure can expose further temporary records. Records that escape through unknown consumers or captures remain ordinary values. Imported record constructors/getters and nested field adaptations are conservative boundaries; this pass does not treat them as plain field copies. Record scalar replacement alone does not fuse collection pipelines or eliminate their materialized result collections; the assembly-only fusion pass described below can remove intermediate arrays and expose further record elimination.

## Comparing generated IL with F#

The repository includes a [compiled FScript/F# comparison](../../benchmarks/FScript.DotNet.Comparison/README.md) covering a numeric tail loop, record pipelines, payload unions, and recursive quicksort. Run `make benchmark-dotnet-comparison` from a source checkout to validate matching results, measure warmed execution and allocations, and dump both assemblies' IL. F# list and array baselines separate source-level differences from the backend's array representation.

The report distinguishes compiler IL from subsequent JIT optimization and lists external calls excluded from its static inspection. It measures native exported functions rather than interpreter execution or cached library initialization. Timings are diagnostic; correctness, IL decoding, pruning, and tail-loop checks run in the test suite without timing thresholds.

## Explicit FFI IL expansion

An FFI provider can mark individual typed bindings with `FScriptInlineFunctions()`, independently of `Pure`. The .NET backend copies eligible IL into the caller after source emission, remaps its control flow and locals, and cleans up argument slots and exposed integer constants. Exact forwarding adapters collapse to direct calls. This is an explicit backend transformation, not a JIT inlining hint.

Effects and possible failures remain ordered. Unmarked aliases of the same native method remain calls, and unsupported reachable bodies receive diagnostics rather than silently ignoring the opt-in. The initial subset excludes exception handlers, type initializers, instance methods, private references, pointers, open generics, and stack-sensitive implementations. Provider authors must ensure removing the call frame is semantically safe. See [the Inline contract](./compile-to-dotnet.md#explicit-ffi-inline-contracts) for eligibility and examples.

Expansion is also bounded by size: 16-byte tiny and 100-byte candidate screens, post-cleanup growth checks, and a cumulative caller budget. Exact forwarding adapters avoid duplication; oversized or unprofitable bodies remain ordinary typed calls. These are conservative starting heuristics, not a guarantee of optimal native code. See [the size policy](./compile-to-dotnet.md#size-and-growth-policy).


## Collection representation propagation

The assembly backend carries a consistent internal record element representation through known `List.map`, `List.filter`, and `List.fold` consumers. Single-use lifted callbacks can receive the producer's representation directly; their original field semantics are preserved by explicit conversions that subsequent scalar replacement can remove. A private collection binding can share that representation between compatible consumers without converting the complete array.

Public returns, escaping/captured collection bindings, imported records, and unknown callbacks retain conversion boundaries. Callback evaluations and stage order are unchanged. This pass does not require callbacks to be pure because it changes representations rather than interleaving their execution. The C# source target and serialized IR retain their existing representations.


## Read-only LINQ and reversal

```fsharp
import dotnet::System.Linq as Linq

let values = [1..1024]
let total = Linq.Enumerable.Sum values
let backwards: int = values |> Linq.Enumerable.Reverse |> Linq.Enumerable.Sum
let digits = [1;2;3] |> List.rev |> List.fold (fun acc x -> 10 * acc + x) 0
(total, backwards, digits)
```

This returns `(524800, 524800, 321)`. Both compiled targets can read an
existing list when calling the one-argument LINQ overloads of `Sum`,
`Average`, `Min`, `Max`, `Count`, `LongCount`, `Any`, `First`, `Last` and
`Single`. This requires matching `int`, `float` or `bool` elements and a
supported overload. Custom methods, callbacks and element conversions
retain the ordinary copy.

An immediate `List.rev` or matching LINQ `Reverse` before `Count`, `LongCount`,
`Any`, `First` or `Last` can skip the reversed container. For example, the
first element of the reversed list is the last element of the original.
Integer `Sum` can also traverse backwards directly. Values outside the signed
32-bit range trigger a fallback to LINQ on a reversed copy to preserve overflow
behavior. Floating-point sums keep the requested order and LINQ implementation.

In .NET assembly output, a known `List.fold` callback can traverse the input
backwards in place of building a reversed list. The source evaluates once,
and the callback sees elements in reverse order. A reversal whose result
is needed as a list copies the requested range and reverses the copy.

## Pure collection pipeline fusion

Both compiled targets can read the original list's size for `List.length` and `List.isEmpty` after `List.rev`, `List.indexed`, or a proven pure and total `List.map` or `List.mapi`. A total callback always returns a value without failing. The compiler keeps the original source evaluation.

```fsharp
let size (xs: int list) =
    xs |> List.map (fun x -> x + 1) |> List.length

let evenCount (xs: int list) =
    xs |> List.filter (fun x -> x % 2 = 0) |> List.length

let firstLarge (xs: int list) =
    xs |> List.map (fun x -> x + 1) |> List.tryFind (fun x -> x > 10)

let sumTo (n: int) =
    [1..n] |> List.fold (fun total x -> total + x) 0

(size [3; 7], evenCount [1; 2; 4], firstLarge [1; 10; 20], sumTo 4)
// (2, 2, Some 11, 10)
```

The .NET assembly backend can also combine a single-use chain of maps and filters with its consumer. In `evenCount` the loop counts matches without building the filtered list. In `firstLarge` it stops at the first match and returns the mapped value. In `sumTo` it folds directly over the inclusive range. Descending ranges work too.

Eligible consumers are `List.fold`, `List.length`, `List.isEmpty`, `List.exists`, `List.forall`, `List.tryHead`, and `List.tryFind`. Shared or escaping lists keep their normal representation. Two successive reversals can cancel inside a fused traversal.

FScript evaluates lists eagerly. A mapper that prints, reads a reference, calls an unknown provider, or might fail must still run in source order, even if a later search would stop early. For example, mapping `fun x -> 10 / x` over `[1; 0]` before `List.tryHead` must still fail on the second item. The compiler requires proof that each skipped or reordered operation is pure and total. An FFI purity declaration covers the declared call only. Arguments, callback invocations and accesses to returned objects require their own checks.

### Calculations that stay the same throughout a loop

The .NET assembly compiler can move repeated formatting and string normalization outside a fold or search. For example, only the row changes as the search progresses.

```fsharp
let containsToken (token: string) (rows: string list) =
    rows |> List.exists (fun row -> String.contains (String.toLower token) row)

containsToken "SALE" ["regular"; "summer sale"]
// true
```

Here the compiler can lowercase the token once per search. It must still check each visited row. A new search with a different token computes a new value.

This optimization covers integer and float formatting, lowercasing, uppercasing, trimming, and the length of those results. It applies to known, pure scalar callbacks in eligible folds, searches and map/filter stages. A calculation that uses the current item or accumulator stays inside the loop. Branches, short-circuit conditions, FFI calls and possible failures prevent this transformation.

### Sharing work between callbacks

The .NET assembly compiler can share a calculation even when a pipeline returns a list. This example creates labels and discards those with an empty name.

```fsharp
let labels (prefix: string) (names: string list) =
    names
    |> List.map (fun name -> $"{String.toLower prefix}-{name}")
    |> List.filter (fun label ->
        String.length label > String.length (String.toLower prefix) + 1)

labels "TEAM" ["Ada"; ""; "Sam"]
// ["team-Ada";"team-Sam"]
```

Both callbacks use the same lowercase prefix. The compiler can compute it once per call to `labels`. The output still needs storage, and each name still gets its own label. This optimization does not keep a cache between calls.

## Native tuple temporaries

The assembly backend replaces local tuple constructors used only for irrefutable destructuring with independent item bindings. Every item still evaluates once in source order. Guards, repeated bindings, nested coercions and escaping uses retain normal pattern decisions and values.

Small tuples of up to four simple scalar/reference fields use generated readonly value types in the .NET target, allowing native fold accumulators and method arguments to avoid heap carriers. Larger or nested/opaque layouts retain reference carriers. The source target keeps its existing tuple representation. Both targets preserve the semantic tuple type and dedicated structural equality/formatting; no CLR record equality or boxing is required for typed native tuple operations. Value-type constructor `newobj` instructions do not themselves imply heap allocation, so allocation measurements remain the check for per-iteration cost.


## Private list-tail views

Native method parameters, local list values and list-pattern bindings can use a readonly view of an owned array plus offset and length. `List.tail` and cons-pattern remainders then advance a view instead of copying every suffix. Native tail-call reassignment preserves that representation; known collection loops use a value-type enumerator or index the view directly. Equality and formatting have typed view consumers. Native cons/append helpers copy spans directly into an exactly sized result buffer; appending a singleton avoids a separate one-element array, and appending an empty list can reuse the immutable view. Readonly collection interfaces retain efficient counted access for fallback BCL consumers.

Exports, ordinary delegates, aggregate fields and FFI keep their array representation. Partial views materialize at those array boundaries; a complete view can reuse its already owned array. Escaping closure captures take an array snapshot when the closure is created, rather than repeatedly materializing on invocation or retaining an unrelated array prefix. Existing array-returning native methods keep their ownership boundary. Some fallback enumerable consumers can still allocate iterator objects.

The view runtime is embedded only for assembly generation and pruned when unused. Source projects retain arrays. Empty `List.tail` raises the documented evaluation error in both compiled targets; a nonempty singleton tail is an empty list. Source reachability follows implicit conversion operators and converted types so all required view/array adapters survive pruning. There is no public view type in the FScript language or IR artifact.


## Compiled list initialization

Since FScript 0.90.2, both compiled targets fill the `List.init` result array in one indexed loop. The .NET assembly target can call a known initializer directly from that loop. Other initializers use a typed delegate.

The loop validates the count before invoking the initializer. It calls the initializer once per index in ascending order, stops at the first exception, and returns an empty list for a count of zero.

## Exact-size compiled filters

Materialized `List.filter` operations in both compiled targets record selection decisions in compact 32-bit masks, count accepted elements, then allocate and fill an exactly sized result array. Inputs of up to 32 elements keep their mask in a scalar; larger inputs allocate one bit per element rounded to mask words. Empty results reuse the empty array. Workers build masks a word at a time and copy selected elements from a local readonly span, without growing element buffers. This trades compact decision storage and a second traversal for fewer result-buffer allocations; allocation savings depend on input size and selection density. Known callbacks retain direct typed calls; unknown callbacks use a typed runtime helper.

Predicates run exactly once per element in source order, including effectful predicates. A failing predicate stops the operation immediately. The second traversal only copies accepted values and does not invoke the predicate again. These are private backend bit operations; no bit-operation syntax or public IR change is introduced. Pure pipeline fusion can still eliminate materialized filters entirely.
