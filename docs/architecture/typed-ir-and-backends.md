# Typed IR and Backend Architecture

## Named and optional calls

The parser stores default expressions on parameters and emits one labeled
operand per `(name: value)` with its own source span. For a pipeline whose
right side ends in named arguments, the parser binds the left side once
to a temporary and inserts the reference after the explicit positional
operands. This preserves left-to-right evaluation and lets FScript and
CLR calls use the same argument resolution as direct calls.
After module qualification, `CallArguments`
resolves labels in lexical scope. Ordered temporary bindings preserve source
evaluation order when a call supplies arguments out of declaration order.
A defaulted declaration produces a full implementation and a public function
with required arity. The latter supplies constants and checks their types.
The interactive session retains source declarations for subsequent named calls.

For direct imports, candidate signatures follow the written input order.
Each candidate keeps its original CLR projection and a mapping from native
slots to supplied arguments or metadata defaults. After selection a curried
adapter restores native order, preserving receiver evaluation and the original
output positions. Ordinary applications and exact CLR linkage enter typed HIR.
The evaluator, serialized IR and native backends need no named-call protocol.

## Direct .NET imports

`IncludeResolver` keeps namespace directives separate from file paths. Its
optional resolver maps alias-qualified annotations to reserved nominal names
and assigns a unique external binding per constructor or static member use.
`DotNetImports` in Runtime inspects the active framework's metadata by exact
type name, caches candidates within one preparation, and builds ordinary
permission-checked descriptors. For `nuget::`, a second resolver searches a
lazy index of exported types from the selected environment's library roots.
It shares the framework resolver's candidate selection and CLR projection logic.
Inference does not invoke imported methods. If several signatures remain, a provisional scheme preserves
common type information. Inference narrows the candidate sets until each use
has a single signature or no further progress is possible. Only exact
descriptors enter the final type check and evaluation.

The serializer keeps exact assembly-qualified CLR identities for both import
schemes. Executable LIR still requires trusted bindings from its host.
For direct calls with external references, the compiler resolves metadata in
a temporary load context covering code generation and IL inlining. Explicit
references take precedence over the CLI's own copies in Roslyn. This allows
a library version to differ from a compiler dependency.

Generic methods on supported closed types enter discovery as templates.
Each method type parameter has a distinct variable shared by its occurrences
in inputs, collection elements, results and pure outputs. Provisional schemes
instantiate these variables independently per use. Runtime gathers concrete
types from the inferred call, including annotations and the supplied arguments
of an alias, and checks CLR constraints with `MakeGenericMethod` during
preparation. It substitutes the same types into the source-order signature
and the reordered call plan. An unresolved template can never enter a host
binding. Nullable generic returns are resolved after the type arguments are
known so a nullable reference can introduce an option without changing
ordinary value types.

The framework set includes `System.Net.Http`. Synchronous HTTP operations
use the same direct imports and resource cleanup as other framework calls.
Concrete collection results must expose one unambiguous `IEnumerable<T>`.
Dictionary detection precedes enumerable projection to retain key and value
types. The closed `Dictionary<K,V>` constructor produces a map snapshot.

Include resolution passes explicit type arguments to the import resolver
for annotations, constructors and static members. The resolver checks CLR
constraints and registers closed classes and interfaces under nominal names.
During method inference a signature such as `IComparer<T>` retains its CLR
definition until argument evidence identifies `T`. The resolver then checks
assignability and applies nullability metadata to the specialized signature.

The member inference pass lowers indexed access on an imported receiver to
a getter call. The same overload selection and conversion checks apply as
for other imported methods. Serialized LIR retains the closed declaring type
and getter binding. C# emits bracket syntax while .NET IL calls the getter.
Editor metadata lists indexers separately so ordinary property discovery
does not suggest or invoke them.

Projection descends through element types and dictionary values, carrying
nullability metadata and summing conversion costs. A concrete enumerable
that repeats its own definition without consuming a type argument is rejected.
Generic inference uses arrays and dictionaries when the collection itself
fills a type variable. A closed method retains its actual parameter types
through serialization. For `Func` callbacks the resolver reads the delegate's
type argument metadata at the call site so collection results such as
`SelectMany` selectors keep their declared nullability.

For [paired read-only span overloads](../specs/direct-dotnet-interop.md#paired-read-only-span-overloads),
`SpanOverloads` matches the selected member after inference. The registration
retains the original FScript signature and input conversions. Its CLR method
identity, also used by serialized LIR, is the selected span member. The editor
uses the same pairing rule.

The AST and LIR interpreters cannot pass byref-like values through reflection's
object array. A lazily compiled expression calls the typed member directly,
forming spans from converted arrays or strings and writing out parameters
back into their original slots. A weak cache avoids rooting package contexts.
Generated C# and assembly output form spans at the call site. For matching
primitive representations the emitter uses the existing list storage and
honors the view offset and length. Other elements go through the ordinary
checked array conversion. Native AOT uses the compiled call directly.

The interpreter selects scalar argument conversions when binding an overload.
For common primitive list elements it fills a typed array or a pre-sized
`List<T>` directly. Reading a typed sequence builds FScript values in one
pass. Signed and unsigned arrays can satisfy the same CLR sequence cast, so
the fast path verifies the actual array element type before reading integers.
Other shapes use recursive projection with checked conversions.

The C# emitter recognizes [read-only LINQ overloads](../guides/compiler-optimizations.md#read-only-linq-and-reversal)
by declaring type, method, arity and closed parameter shape. A full view can
lend its array to a synchronous reader. Slices expose only their own range.
Reversal fusion checks the serialized method binding against exact closed BCL
methods. No name-based purity rule extends to other libraries. The assembly
emitter substitutes the original source at its evaluation position when a
known fold consumes an immediate reversal. Its typed loop indexes a read-only
span backwards. Serialized LIR and interpreter semantics are unchanged.

Other generated calls copy lists of matching Int64, Double and Boolean elements
with the static `Enumerable.ToList` or `Enumerable.ToArray` methods. Calling
`ListView.ToArray` directly could expose the original buffer to a mutating
callee. Elements requiring narrowing, null checks or nested conversions keep
their per-element projection. See the [interop benchmarks](../../benchmarks/dotnet-interop/README.md).

The interpreter builds a new CLR dictionary for every map argument and
checks decoded entries for key collisions. Executable LIR reuses the map
adapters from library calls. Generated C# and assembly output use typed
dictionary copies and an `OrderedMap` snapshot with duplicate checks.
Only direct BCL `CollectionExtensions.GetValueOrDefault` calls with compatible
scalar or nominal values bypass the copy. A read-only interface alone cannot prevent
a callee from retaining or casting the dictionary.

Each compiled map owns a private `Dictionary<K,V>`. Bulk builders transfer
ownership once. Updates copy the dictionary in O(n) time and leave published
maps untouched. Lookups take O(1) on average. The first ordered traversal
sorts entries in O(n log n) time and atomically publishes an O(n) cache.
Concurrent readers may sort independently but share the winning array.
Generated operations use that cache internally and public array access
returns a clone.

These conversions use the existing LIR map and list shapes. The only
legacy `IDictionary` projection is the string contract on the environment API.

For synchronous delegate parameters, Runtime reads the delegate's `Invoke`
signature and projects it as a curried function. A literal lambda's arity
helps distinguish indexed overloads and string replacements before member
discovery. Method type parameters remain shared across the collection,
callback inputs, callback result and method result. The eligible APIs are
listed in the [callback contract](../specs/direct-dotnet-interop.md#synchronous-callbacks).
The delegate type alone cannot establish a callback's lifetime.

The interpreter builds a typed delegate factory lazily per selected parameter
using interpreted expression trees. Each call supplies a fresh scope and
the current `ExternalCallContext`. The bridge checks the thread and runtime,
decodes CLR arguments, applies the script function and converts its result.
Executable LIR forwards closures through a typed external carrying the actual
function signature. The LIR evaluator retains responsibility for each curried
application and the host still validates the arguments and result.

The shared C# emitter constructs strongly typed delegates directly. Both
execution paths keep the guard active through enumeration of a deferred
result and invalidate it on exit, including failure. The generated program
needs neither expression trees nor runtime delegate discovery.

For imported calls with non-sealed reference parameters, provisional input
variables let inference observe the source type before checking CLR
assignability. Only supplied arguments can specialize an external signature.
Runtime compares applicable targets by specificity and maps named inputs back
to CLR parameter order. The selected descriptor consumes the source types
while the exact CLR method retains its declared parameters. Interface lookup
includes base interfaces and keeps the selected declaring type for dispatch.
This leaves type equality in the language and the serialized IR format unchanged.

For object calls, `TypeInfer.prepareMemberCalls` asks the runtime for member
signatures after checking FScript extensions. A callback receiver can become
known only after its enclosing application is inferred. The probe revisits
these sites with the resulting type evidence. It lowers property reads and
instance methods to applications with an explicit receiver. An update lowers
to nested calls, each returning the updated receiver to the next assignment.
This preserves source order and evaluates the base only once. The rewritten
program goes through ordinary overload resolution and final type checking.
The language layer imports no CLR reflection machinery.

The runtime tracks explicit `System` imports by source file and checks the
member access span before looking up a primitive receiver. The receiver
becomes the first input of an ordinary import call with its canonical CLR
type. This keeps the existing LIR representation and backend call paths.
When callback inference reveals a primitive receiver late, a typed local
binding preserves single evaluation and lets extension lookup run again
before CLR lookup.

The runtime projects instance members from supported public interfaces
using the CLR interface map. Implicit implementations already exposed by a
public method are skipped. A fallback candidate retains the concrete receiver
in its script signature and the interface method in its CLR link. Attribute
checks, projection and overload resolution still apply. Interface-qualified
calls expose the receiver as the first argument and use the normal reference
conversion checks. Nullary methods reuse the argument wrapper to supply unit.
Explicit disposal uses this same effectful call path. The parser and backends
never schedule cleanup.

During direct import preparation the optional call observer in
`TypeInfer.prepareMemberCallsWithReceiverHints` records argument spans, inferred input types,
failed applications and member selections. A selection on an unresolved
partial call can determine its arity. Observed arguments also narrow
overloads and close generic methods when a subsequent member selection
needs the result type. The runtime repeats discovery with these candidates. Lexical
bindings track the original call and the number of applied arguments through
aliases and pipelines. Runtime maps those observations to the occurrence's
candidate set and removes the implicit receiver from user-facing positions.
Rejected projections remain separate from the ranked candidates. Runtime
attaches a `DotNetDiagnostics.Diagnostic` to the original `TypeException`
via its data dictionary and formats the same detail for CLI clients. These
observations are local to preparation and never enter typed IR.

The parser reduces scalar pattern operations directly to `PLiteral`, using
the same operator precedence as expressions. Qualified enum operands need
the import environment. The parser retains only their constant expression
tree in `PFlagExpression`. Include resolution checks each member's nominal
flag type and folds the bits to `PLiteral(LEnum ...)` before inference.
Neither path emits arithmetic or bitwise operations for the pattern.

Enum constants and patterns share a typed literal. Runtime resolves public
literal fields by exact name, including nested CLR types. Reserved nominal
names distinguish enums and flags from opaque objects. The portable evaluator
and serialized LIR carry bits and display names as data. Only the trusted
call boundary converts between these values and boxed CLR enums. Equality
and pattern checks use the nominal type and bits, so aliases compare equal.
Match coverage treats enums as open sets.

After ordinary extension lookup, flag extensions lower to the same bitwise
expressions that scripts can write. The all-bits check binds the receiver
and mask before comparing the intersection with the mask. A partial
application captures the receiver once. Inference tracks a shared bitwise
constraint until specialization. HIR and LIR represent binary operations
and unary complement independently. LIR folds literal operands and carries
enum width and signedness so complement preserves narrow unsigned values.
The reader still accepts earlier flag operations in serialized artifacts.
C# and IL use native enum constants and bitwise operations. These are pure,
while a property read or method call used as an operand retains its effects.

The interpreter carries objects in opaque payloads with no field snapshots.
It copies boxed structs before property access and preserves class references.
LIR transports the payload and descriptor, then validates results against
the program's type definitions. The compiler binds `Prepared.NativeTypes`
to native type imports and emits typed constructors, property reads and
assignments directly. An implicit value-type constructor uses a closed
parameterless factory in the interpreter and native construction in generated
code. No public getter or setter functions are introduced.

For a method parameter with a by-reference type, only `IsOut && !IsIn`
qualifies for output projection. The binder records the original CLR slot
and projected element type separately from the input signature. It keeps
distinct output shapes until inference has considered the result type.
The interpreter allocates a fresh argument array per call and decodes output
slots only after invocation succeeds. The exact by-reference type identities
survive serialization. Executable LIR transports the projected tuple through
the supplied descriptor. Compiled targets reconstruct the positions from
the selected method, emit typed `out` locals and assemble the result from a
single invocation. Ordinary provider linkage continues to reject byrefs.

For a specialized direct import, `ClrMethodLink` records the open definition's
parameter identities and generic arity plus an ordered array of assembly-qualified
type arguments. This distinguishes even parameterless calls such as
`Enumerable.Empty<int64>()` and `Enumerable.Empty<string>()`. Executable LIR
compares that identity with the supplied binding. The compiler resolves the
definition, closes it before planning conversions, and emits explicit type
arguments in generated C# and the assembly build. Native AOT sees direct,
closed calls. Ordinary generic FFI links and synthetic default constructors
keep their existing representation.

HIR and optimization see effectful host externals. After optimization,
`ClrBindings.bindDotNetImports` replaces reachable declarations with exact
CLR target imports. The selected CLR overload together with the typed
LIR signature describes each conversion. Runtime reads nullability metadata
during binding on hosts with `NullabilityInfoContext`. The option structure
in the signature preserves the decision through serialization. Older hosts
use strict reference projections. Executable LIR checks both the method and
the supplied external scheme. The direct-import flag selects checked casts,
explicit overload arguments, option conversions and collection snapshots in
the shared C# and IL emitter. Generated programs need no runtime metadata
lookup. Provider conversions are independent.
See [supported signatures](../specs/direct-dotnet-interop.md).

## Pipeline

```text
source -> parser/includes -> inference + resolved typed tree -> HIR -> LIR
                                                                      |
                                                                      +-> serialization
                                                                      +-> LIR interpreter
                                                                      +-> C# source backend
                                                                      +-> optimized .NET assembly backend
```

`FScript.Language` owns parsing, inference, and the reference evaluator and remains Fable-compatible. Its compiler inference path emits a recursive resolved typed tree in the same inference pass as the compatibility `TypedProgram`. Expressions carry final instantiated types, source spans, lexical reference kinds, primitive operations, and structural/named-record coercion evidence. Ordinary inference and evaluation APIs retain their direct path without constructing compiler telemetry.

The parser preserves a separate `SType` and source span for every member
of a recursive type group. `TypeDef.RecursiveGroup` holds the head name,
qualified alongside the declaration during file imports. Before structural
record expansion, inference finds strongly connected components of the
declaration graph. Edges inside a component must preserve the group's
identity and generic parameter order. Named references and applications
keep the resulting types finite. Existing HIR and LIR declarations, generic
specialization and runtime representations carry them without a new node.

The parser lowers each `(Case name)` parameter to a parameter named by its parenthesized source spelling and a single-arm union match around the body. The spelling cannot collide with a source identifier. Keeping the parameter list intact preserves arity across recursive groups and curried functions. Inference checks coverage and binds the payload through the same path as an explicit match. Backends use their existing match lowering.

Resolved inference assigns deterministic artifact-local IDs to builtins, externs, types, union cases, declarations, parameters, pattern bindings, and locals in source order. Type variables normalize independently of global inference counters. Non-recursive initializers see preceding bindings; recursive groups see every peer atomically. Repeated included source locations and shadowed names retain distinct lexical identities.

`FScript.Compiler` owns HIR, LIR, validation, lowering, optimization, specialization, and artifact serialization. It depends on Language and references no backend. Exported signatures come from the same inference result, avoiding duplicate inference for embedded hosts.

Validated LIR consumers are separate leaf assemblies: `FScript.Interpreter.Lir` owns LIR values and execution, `FScript.Backend.CSharp` emits independent source projects, and `FScript.Backend.DotNet` emits optimized assemblies. Public modules retain the `FScript.Compiler` namespace while assembly ownership remains explicit.

Generic definitions carry a parameter list and an open record or union template.
An applied type carries the definition name and its ordered arguments. Inference
and specialization use one application model for built-in containers and
user-defined types. Built-in type case tags continue to serve the hosting APIs
and their postfix spelling continues to serve source and type displays.

HIR and serialized LIR retain applied types and templates. The reference and LIR
interpreters use their existing record and union values. Native specialization
materializes a named layout per reachable closed application, allocating its
identity before substituting its fields or case payloads so recursive references
can reuse the same layout. Compiled exports require a closed signature.

## Module visibility

The resolver qualifies declarations and references before combining files.
Inference uses the source file on each declaration span to select the visible
bindings, constructors and record fields. It checks public signatures after
applying final substitutions. Private definitions stay in the program so
functions can still capture them.

A private field has a storage key that includes the declaring type and a
separator outside the source identifier grammar. An importing module cannot
supply that key through a literal or structural constraint. The interpreter and
resolved IR retain these keys through record copies. When a structural helper
is specialized, the compiler resolves its field reads and patterns against the
concrete record so they use the same storage keys. Printers and encoders
filter them recursively, while the decoder rejects the protected record.
This keeps two unrelated fields with the same spelling independent.

## IR boundaries

The parser uses an array-backed token stream for constant-time lookahead and backtracking;
the public lexer API still returns a token list. Resolved inference indexes symbols by
source identity, groups reference occurrences by span, and accesses sequential symbol IDs
directly, while retaining ordered symbol and reference lists in its public result. Tuple inference accumulates elements
in reverse and restores source order once. Task-sharing analysis looks up referenced
captures in the environment rather than scanning every visible binding. These indexes
are local to each invocation and do not cache scripts or host registrations.

HIR consumes the semantic resolved tree rather than parser AST nodes or compatibility telemetry. It retains complete semantic types, schemes, attributes, declaration shapes, imports, exports, source spans, and explicit record conversions. Source IDs remain unchanged; compiler-synthesized IDs occupy a separate higher range. HIR and LIR contain no target-language storage types.

LIR is structured, executable, and non-SSA. Lambdas become lifted functions with explicit ordered captures; closure creation references function IDs. Pattern matching becomes ordered projection, check, binding, and map-consumption plans. Consumers execute these plans rather than interpreting source patterns. A scrutinee is evaluated once, guards follow source order, and repeated bindings require structural equality.

Named references remain nominal, with record and union declaration shapes carried separately. Local pattern bindings reuse decision trees. Ranges, loops, interpolation, indexing, record updates, and conversions preserve reference evaluation order. Top-level expressions become ordered synthetic declarations; the final entry references the last result without evaluating it twice. Recursive closure groups initialize atomically, including local mutual recursion.

The pipeline is resolved inference, HIR lowering and validation, LIR lowering, `LirOptimization.optimize`, and LIR validation. Shared optimization performs conservative effect/use analysis, Boolean simplification, unused pure-binding elimination, deterministic reachability, and proper-tail-call marking. Ordered roots include observable initializers and exports. Captures and function IDs are rebuilt after pruning. Ordinary and pipeline calls remain distinct, preserving function-first and value-first evaluation respectively.

Validation checks IDs, references, types, schemes, spans, closure captures, call signatures, branches, pattern projections, aggregates, primitives, and import linkage. Artifact loading and every execution/generation entry point validate caller-provided LIR. Canonical debug printers normalize type variables, paths, source locations, and ordering; snapshots protect determinism.

## Native specialization and assembly optimization

The parser expands dotted structural fields and match patterns into nested
`TRStructuralRecord`, `TRRecord` and `PRecord` nodes before inference.
Inference and evaluation compare a nested declared name against its expanded
public record layout when looking up an exact shape. Union leaves retain
their nominal identity. No new IR node is
needed. When a helper reads an intermediate field such as `p.Address` in
`p.Address.City`, specialization resolves the field against the concrete
receiver layout. This also supplies the type for a local bound to that
projection, so reading a nested record once preserves its full layout and
does not require cloning the binding.

`NativeSpecialization`, `LirMonomorphization`, and `LirSimplification` are shared by the C# and .NET backends. They instantiate reachable polymorphic declarations, functions, local bindings, and captures at concrete use types. Keys combine source identity and normalized concrete types, and recursive bodies are memoized before traversal. Unused pure generalized declarations may disappear; effectful generalized initializers cannot be cloned. Bottom expressions do not need an invented storage representation.

Shared specialization diagnostics use `FSL21xx`; native consumers translate them into their target diagnostic families. Open reachable types and unsafe effectful cloning remain explicit failures. Simplification beta-reduces small known closures, propagates constants and direct projections, removes unused pure calls, refreshes captures, and repeats reachability. Unknown callbacks, imports, failures, and I/O remain observable.

The shared simplifier records known scalar literals by symbol ID in lexical scope and in top-level initialization order. Native backends share the primitive folder; the assembly pass can also apply it after known-call reduction. Calls and runtime reads stay outside the constant table. After branch pruning, capture lists are refreshed and reachability uses the simplified initializers and function bodies.

`LirCommonSubexpressions` is shared by both compiled targets and runs after their other LIR reductions. It uses `LirEffects` and external-type immutability contracts for dominance-based value numbering. It separates conditional regions and loop bodies, clears general availability at observable operations, and emits ordinary lexical lets. A separate table keys selected string normalization and numeric formatting calls by intrinsic name and immutable input symbol. An intervening effect can preserve these entries without preserving a reference read, host call or getter. For a pure branch followed by a pure strict use, the pass can bind a shared scalar call after the condition and before selecting the arm. It stops the demand analysis at conditional operands and lexical scopes. Function invocations have independent local bindings. Key normalization excludes spans but includes type identity and floating-point bits. Temporary cleanup removes administrative bindings that are not shared. No new LIR/artifact representation, runtime cache, or interpreter pass is required.

The .NET backend adds an assembly-only optimization path: static saturated calls, partial-application reduction, closure propagation, self-tail-call loops, typed collection callbacks, immediate-block lowering, and generated-member pruning. It reuses the C# representation emitter through an internal entry point; the ordinary C# source target does not run these extra passes. Roslyn emits valid release IL. See the [native backend specification](../specs/dotnet-backends.md).

After immediate-block lowering, the capture pass uses Roslyn symbols to track dependencies between removable locals and helper parameters. A use in an inert argument keeps its captures live only if the callee needs the argument. The pass follows dependencies from live uses and rewrites dead chains and cycles together. It repeats analysis after a rewrite when simplification can expose more inert code.

The .NET backend can publish its optimized PE as a self-contained single-file or Native AOT executable. A temporary SDK project's post-compile target replaces its placeholder assembly with that PE before publication. No interpreter or hosting layer participates. The CLI defaults the .NET runtime identifier to the current host and accepts an explicit override; the backend API receives the resolved identifier. Publishing requires the installed SDK/toolchain. Native AOT favors size, and its optional minimized-size profile trades culture support and framework diagnostics for further savings. Publishing supplies explicit `FScript.NativeAssets.<rid>` switches so providers can remove other targets' embedded libraries through their own linker substitutions. Ordinary provider assemblies remain portable; the compiler does not rewrite their resource payloads.

## Interpretation, runtime context, and FFI

The LIR interpreter uses its own tagged values and environments, not source AST nodes or the reference evaluator. It implements the pure scalar, string, list, option, and ordered-map catalog, with curried callback invocation and structural equality. Explicit tail calls run through a stack-safe trampoline. It can initialize a validated program once and invoke exports repeatedly without repeating top-level effects.

Collection reducers preserve callback order and failures while avoiding discarded
intermediate values: AST `List.choose` builds only selected results; LIR `List.iter`
discards each callback result immediately, and LIR `List.collect` concatenates its
validated chunks once. AST record/map equality checks counts and matching keys
without building temporary key sets. These changes retain debugger suspension and
host-managed field comparison behavior.

Host linkage in artifacts consists of names, schemes, arity, and target descriptors, never executable delegates or opaque payloads. Unused unsupported handles are inert; fully applying unsupported linkage produces a stage-specific diagnostic. Interpreter callback registrations are separate from serialized LIR. Task signatures survive every IR stage, although fully applied tasks without interpreter adapters report `FSI3021`.

`Env` is an intrinsic runtime-context value. LIR receives script name and arguments through `InterpreterContext`; native executables use process arguments. Console output preserves order, and the LIR interpreter exposes captured lines through `ExecutionResult.Stdout`. Native backends implement runtime services according to their documented catalog.

`Compiler.compileWithRegistration` accepts the frontend's `ExtensionRegistration`, retaining registered structural and host-managed types, unions, and constructors. `ClrBindings.bindMethod` and `bindType` serialize exact CLR linkage without embedding reflection objects. Typed provider companions enable direct calls; legacy SDK adapters remain available for managed output. Reachability removes unused external types and provider dependencies; static bindings allow executable publishing to trim provider methods and types.

Backend `Import` attributes remain structured language metadata on bodyless typed function declarations and imported type schemas. They do not create a second type system. Each consumer accepts only linkage it supports. Unused target imports are inert; the LIR interpreter reports `FSI3023` when an unsupported import is fully applied.

## Trusted host purity

A separate `PurityContracts` value supplies registered pure function and type names without changing SDK record shapes. Provider companion methods expose this metadata using BCL `IEnumerable<string>` values; the CLI reads them before resolved inference. Native consumers receive declarative flags and external application arities through HIR/LIR and serialization, with conservative defaults for older artifacts.

`LirEffects` centralizes native totality/effect analysis, propagating known function summaries and callback conditions while treating recursive cycles, potentially failing operations, and unknown external reads conservatively. Unused pure calls can disappear before emission, allowing their SDK adapters and provider dependencies to become unreachable. The AST interpreter does not query these compiler-only companions or change evaluation order. See [FFI purity](../guides/compile-to-dotnet.md#pure-ffi-and-external-values).

## Artifacts and conformance

Versioned `.fsir` artifacts contain the complete LIR program, compiler/language versions, normalized source paths and SHA-256 hashes, and ordered foreign dependencies. Deserialization rejects incompatible format/version, malformed metadata, and programs that fail LIR validation. The format is internal and carries no backward-compatibility guarantee.

The conformance suite compares the reference evaluator with serialized/deserialized LIR execution for values, stdout, and failure categories. Native backend tests independently execute emitted assemblies, validate IL, and cover FFI, external types, collections, recursion, and specialization.

## Reference execution

The `feature/in-memory-execution` experiment is reference material only; its dynamic assembly architecture is neither copied nor referenced. Normal CLI and `ScriptHost` execution retain the reference AST evaluator. JavaScript embedding remains unchanged. The LIR interpreter is a separate execution/reference consumer, and native compilation is explicit.

## Result display and exit status

Result display defaults to enabled and is independent of shell status. CLI `--no-result` disables it; native consumers run `LirResultPolicy.discard` before specialization so unused pure result work can be pruned while observable initialization remains rooted. `LirTraversal` supplies common child mapping and complete symbol census for transformations and fresh lexical bindings.

`Env.setExitCode` is a reserved effectful core operation that coexists with the runtime `Env` record. The evaluator owns a locked status cell shared with its tasks; generated programs use an atomic per-program field and return its value from `Main`. Neither embedding surface sets the host process status. LIR exposes status alongside values. Fable/JavaScript ignores the setter and keeps returning/displaying ordinary values. Task ordering remains scheduling-dependent, and existing task failure/lifetime rules are unchanged.

## Optional task-sharing analysis

`FScript.Language.TaskSharingAnalysis` is an independent consumer of resolved
typed programs. CLI analysis and host pre-execution analysis share this pass;
compilation does not run it. It owns its alias, closure, logical
task-clock, and diagnostic state only while requested; evaluators and generated
programs have no hooks or added synchronization. Hosting adapters reuse the
inference result rather than inferring twice. See the
[static analysis contract](../specs/static-task-sharing-analysis.md).

## Opt-in foreign IL rewriting

Provider `Inline` metadata is owned by `FScript.Compiler.ClrBindings` and stored in serialized CLR target linkage, separately from language-level purity. `FScript.Backend.CSharp` emits temporary binding-specific markers only in assembly mode. After Roslyn emission, `FScript.Backend.DotNet.DotNetIlInlining` uses Mono.Cecil to expand explicitly opted-in foreign bodies, clean up locals/total constants, and remove unused dependency scopes. The C# target and interpreted paths perform no IL rewriting. Unsupported bodies produce structured diagnostics. The backend dependency is isolated from Language, Fable, and interpreted hosting.

Foreign IL expansion uses a two-stage profitability policy: original-byte screening followed by measured post-cleanup caller growth. Trial bodies are isolated copies, including locals and exception boundaries; failed trials leave ordinary typed calls. Exact forwarder collapsing does not duplicate code. This caps static expansion without introducing JIT profiling, runtime instrumentation, or interpreter costs.


The IL pass checks generic method type arguments for accessibility before importing
method specifications. Loop expansion additionally uses a conservative stack-depth
analysis over caller control flow and exception entries. It retains the typed call
when caller values would survive below the copied loop or the proof is unknown.
Generated caller tests compare execution and independently verify ordinary and
rewritten bodies, including catch/finally boundaries and constant-folding entries.

## Capture cleanup after tail-loop lowering

The assembly backend specializes known captured functions before native lowering. A local partial function whose implementation and captures are known can become direct arithmetic in its consumer, including a recursive loop. Actual captures remain explicit; separate invocations retain separate immutable environments.

After tail calls become loops, the backend removes unused private native parameters and their inert arguments, then removes unreachable local closure cycles and capture snapshots. These passes iterate to a fixed point before member pruning. Delegate method-group references retain their original signatures. Calls and external property reads with possible effects or failures remain ordered. Escaping functions and unknown callbacks can still require delegates. This cleanup does not change interpreter execution or serialized LIR.


## Temporary records and representation conversions

Both compiled targets scalar-replace internal record temporaries used only by field projections, updates, or compatible width conversions. Field expressions keep their original evaluation order and execute once, including unused fields that perform I/O or fail. A projection through a compatible internal record conversion can read the original field directly. A record returned under a different internal record signature can be constructed in the destination representation.

The .NET backend repeats this cleanup after known-call reduction and reachability pruning, so removing an unused closure can expose further temporary records. Records that escape through unknown consumers or captures remain ordinary values. Imported record constructors/getters and nested field adaptations are conservative boundaries; this pass does not treat them as plain field copies. Record scalar replacement alone does not fuse collection pipelines or eliminate their materialized result collections; the separate assembly fusion pass can remove intermediate arrays and expose further record elimination.


## Collection representation propagation

The assembly backend carries a consistent internal record element representation through known `List.map`, `List.filter`, and `List.fold` consumers. Single-use lifted callbacks can receive the producer's representation directly; their original field semantics are preserved by explicit conversions that subsequent scalar replacement can remove. A private collection binding can share that representation between compatible consumers without converting the complete array.

Public returns, escaping/captured collection bindings, imported records, and unknown callbacks retain conversion boundaries. Callback evaluations and stage order are unchanged. This pass does not require callbacks to be pure because it changes representations rather than interleaving their execution. The C# source target and serialized IR retain their existing representations.


## Pure collection pipeline fusion

For generic pipelines whose final result erases the element type, monomorphization can recover an open producer result from the producer's own function signature and a closed argument. Shared LIR simplification resolves intrinsic declarations by symbol and removes size-preserving producers under length and emptiness checks. It builds the observer with the original input type, which may differ from the mapped element type.

After native call reduction, the assembly backend repeats observer simplification and fuses single-consumer `List.map` and `List.filter` chains with folds, counts and searches. It represents the consumer with an initial value and a choice between continuing the loop or returning immediately. Each mapped item has a local binding so a successful search returns the value already tested. Two reversals can cancel inside this private traversal. Shared and escaping producer bindings stay materialized. Direct range folds and searches use the same loop without requiring a map or filter.

For a materialized map or filter, the .NET backend can specialize a private callback with a fresh parameter and captures for invariant results. This leaves shared callback definitions intact. Once the calculations are in the enclosing scope, value numbering can share them across stages.

During fusion the .NET backend inspects known scalar callback bodies with no local binders or control flow. A formatting or normalization expression can move into a loop preheader when its loaded symbols exclude every curried parameter and the whole traversal is pure and total. The backend substitutes fresh local loads for these expressions and passes loop inputs directly to the remaining callback body. Ordinary list folds and searches can enter this lowering without a preceding map or filter when there is work to move.

Range sources can feed the loop directly, including descending ranges. The last endpoint is processed before deciding whether to increment, avoiding overflow at signed integer limits. Other list sources are evaluated once and indexed with a checked, typed option decision. Unknown calls, I/O, tasks, possible failures and incomplete matches prevent fusion; their existing stage order remains intact. The shared effect analysis proves unguarded exhaustive union matches and irrefutable typed tuple/record patterns total, while retaining guards and repeated-binding checks as possible failures. No public IR node or serialization change is needed.


## Native tuple temporaries

The assembly backend replaces local tuple constructors used only for irrefutable destructuring with independent item bindings. Every item still evaluates once in source order. Guards, repeated bindings, nested coercions and escaping uses retain normal pattern decisions and values.

Small tuples of up to four simple scalar/reference fields use generated readonly value types in the .NET target, allowing native fold accumulators and method arguments to avoid heap carriers. Larger or nested/opaque layouts retain reference carriers. The source target keeps its existing tuple representation. Both targets preserve the semantic tuple type and dedicated structural equality/formatting; no CLR record equality or boxing is required for typed native tuple operations. Value-type constructor `newobj` instructions do not themselves imply heap allocation, so allocation measurements remain the check for per-iteration cost.


## Private list-tail views

Native method parameters, local list values and list-pattern bindings can use a readonly view of an owned array plus offset and length. `List.tail` and cons-pattern remainders then advance a view instead of copying every suffix. Native tail-call reassignment preserves that representation; known collection loops use a value-type enumerator or index the view directly. Equality and formatting have typed view consumers. Native cons/append helpers copy spans directly into an exactly sized result buffer; appending a singleton avoids a separate one-element array, and appending an empty list can reuse the immutable view. Readonly collection interfaces retain efficient counted access for fallback BCL consumers.

Exports, ordinary delegates, aggregate fields and FFI keep their array representation. Partial views materialize at those array boundaries; a complete view can reuse its already owned array. Escaping closure captures take an array snapshot when the closure is created, rather than repeatedly materializing on invocation or retaining an unrelated array prefix. Existing array-returning native methods keep their ownership boundary. Some fallback enumerable consumers can still allocate iterator objects.

The view runtime is embedded only for assembly generation and pruned when unused. Source projects retain arrays. Empty `List.tail` raises the documented evaluation error in both compiled targets; a nonempty singleton tail is an empty list. Source reachability follows implicit conversion operators and converted types so all required view/array adapters survive pruning. There is no public view type in the FScript language or IR artifact.


## Compiled list initialization

Both compiled targets can call the typed `FsPure.Init` helper to fill the result array with an indexed loop. The assembly backend emits the loop at the call site when it can call a known initializer directly. Both paths reuse the checked count conversion.

## Exact-size compiled filters

Both compiled targets implement materialized filters with compact 32-bit selection masks and exactly sized output arrays. Known native callbacks remain direct calls, and unknown callbacks use typed runtime helpers. Workers evaluate predicates once in source order, form a mask per word, then copy selected elements through a local readonly span. Small inputs keep the mask in a scalar; empty results reuse the empty array. Predicate failures stop execution immediately.

Private view adapters expose array and offset metadata, with spans constructed locally rather than returned by generated helpers, preserving independent IL verification. The bit operations are backend details: no FScript syntax, public HIR/LIR node, artifact format, or interpreted execution change is required. Pure pipeline fusion can remove materialized filters before emission.

## Compiler dependency portability

Both CLR backends reference the pinned portable `Microsoft.CodeAnalysis.CSharp` NuGet package, which supplies Roslyn and its common dependencies. They do not copy Roslyn binaries from the build SDK. SDK binaries may contain host-specific ReadyToRun code and cannot be bundled safely when publishing a CLI for a different OS or architecture. Release CI exercises the cross-built macOS CLI archive on macOS ARM64, including manifest discovery and FFI compilation.


## Pure support library integration

`SupportLibrary` owns the added core schemes, parameter metadata, and portable scalar/path/glob/SemVer algorithms. `SupportCollections` implements callback-based transformations with `Execution`, preserving suspension and callback order. `BuiltinFunctions` exposes their descriptors; inference and the language server consume the same signature catalog.

The LIR interpreter adapts its values and callable handles at the library boundary and preserves callback diagnostics, reusing the evaluator implementations for the expanded core catalog without evaluating source ASTs. Native code generation emits typed calls and includes BCL-only `RuntimePure.cs`; no interpreter or runtime assembly is added to compiled applications. Shared contract cases cover evaluator, artifact roundtrip, optimization, native .NET, generated C#, and JavaScript.

Strict encodings and SHA-256 are separately registered by `PureExterns.functions`. Hosts can expose this content-only subset without granting IO. Their schemes live in the shared metadata catalog; CLI/native provider defaults and language-server references include them. Concurrency guarantees are recognized only for the actual built-in implementations, never arbitrary replacements sharing their names.


## Task combinators

`TaskFunctions` owns canonical descriptors and signature/parameter metadata for the runtime Task API. New descriptor Impl forwarding re-enters the owning evaluator through Apply, preserving scheduling and lifetime behavior for SDK default-function forwarding without extending the public ExternalCallContext ABI. Identity-based evaluator dispatch prevents providers with matching names from inheriting canonical implementations.

The evaluator shares a tracked-task launcher for spawn, delay, and continuations. Debugger-owned timers observe the session cancellation token. Timer/all/any waits produce Execution.Waiting instructions; worker continuations resume on the debugger's selected scheduler. All/any callbacks run through ordinary evaluator application, retaining lexical frames, breakpoints, and failure reporting. Combinators transfer prerequisite observation to their returned task, with whenAny observing only its winner. Task-sharing analysis joins prerequisite vector clocks for continuations/all, keeps only ordering shared by every possible winner for any, and preserves resources carried by completed task results.

Generated programs include BCL-only RuntimeTasks.cs. Typed generic wrappers preserve nested Task results, asynchronous callbacks use await rather than blocked scheduler workers, and per-Run AsyncLocal scopes track task observation/failures across callbacks. SDK task transport preserves completed status through synchronous typed conversions and maps wrapper observation back to the originating task, without creating extra lifetime obligations. No interpreter/runtime dependency is added to native output. Host-invoked exported functions retain normal CLR task lifetimes outside Run scopes.

### Direct .NET task results

The resolver recognizes an outer `Task` or `Task<T>` on method and property
returns. It reads payload nullability from the generic argument and applies
the ordinary result projection. The existing default-argument plan supplies
a zero-initialized optional cancellation token. The runtime binds the declared
result property once and reads it only after successful asynchronous completion.
`HostInterop.startTask` tracks the conversion in the evaluator scope.

Executable LIR uses one evaluator scope across trusted bindings and canonical
task functions. Calls return pending handles immediately. LIR closures used as
continuations re-enter the LIR interpreter. The execution boundary joins tasks
before taking its output snapshot. Generated programs use typed `FsTasks.Import`
helpers and a statically generated payload conversion, including on Native AOT.
Neither path schedules an extra worker to wait for I/O.

### Task execution boundaries

The evaluator owns tasks per top-level execution or exported-function invocation. Generated .NET programs own tasks per `Run` scope. Each boundary repeatedly joins its registered workers until no worker can register more tasks; the scope remains active throughout that join. Explicit task observation retrieves results but is not a lifetime requirement. On foreground failure the boundary still joins all workers. Independent siblings continue after background failures, and the boundary collects all distinct failures after joining. Generated scopes flatten aggregate exceptions and deduplicate propagated exception instances; evaluator scopes retain the identity of propagated `EvalError` records. Native exports called outside `Run` retain host-owned CLR lifetimes. The join is not a timeout and does not preempt host code.

## Opaque instance inference and consumer analysis

`OpaqueInference` holds frontend-only allocation information beside type schemes.
It distinguishes variables belonging to existing generic opaque instances from
variables instantiated when a factory runs. Inference carries this information
through aliases, patterns, higher-order calls, and closure captures, then filters
only instance-associated variables from generalization. Public generic types and
HIR/LIR representations are unchanged.

The initial inference environment attaches a zero-delay forwarding proof to each
payload-bearing union constructor, including its qualified name. Aliasing and
instantiation preserve that binding metadata, allowing generic union wrappers to
carry factories without promoting their latent instance variables. Ordinary
binding replacement and parameter shadowing remove the proof; no name-based
constructor shortcut is used at call sites.

Task-sharing options can describe creation, sending, and completion roles for a
registered consumer API. Runtime attaches those roles to the bundled Mailbox
implementation by delegate identity. The analyzer retains abstract handlers and
state, serializes messages on each consumer clock, and joins work at completion.
This extends the existing static pass without evaluator or scheduler hooks.

## Generated conformance tests

`FScript.Conformance.Tests` owns a typed source-program grammar and four-way
property runner. The source evaluator supplies the reference outcome; the LIR
path round-trips the serialized artifact. The C# path compiles generated files
with Roslyn without assembly-only transformations, while the .NET path exercises
`DotNetBackend.generate` with its optimization and IL-rewriting passes. Both paths
load binaries into collectible assembly contexts. Console capture runs serially
and restores the host writer even when script execution fails. Deterministic
seeds and scope-preserving shrinkers produce replayable source counterexamples.
See [the campaign guide](../guides/backend-property-tests.md) for bounds and limits.

## Generic JSON decoding

The AST evaluator retains checked function signatures and instantiates generic
closures using the type at the reference site. Closures capture the resolved
types they use, so a generic wrapper can forward its target through aliases,
callbacks, and recursive calls. The runtime codec receives the target as
internal type evidence. The evaluator filters evidence bindings from debugger
scopes and reuses ordinary environments as-is. The C# and .NET backends
specialize the decoder for each concrete result type. When a host registers a JSON codec, the LIR
interpreter specializes the program and supplies the resolved type token to the
codec. This LIR path requires concrete exported signatures. Providers calling
the codec through the stable extension SDK supply a type token.

### Local union dispatch

After collection fusion and closure propagation, the .NET optimizer can route a
local union producer directly to a consuming match. Each branch must select a
distinct unguarded case with a simple payload binding or no payload. The rewrite
keeps payload evaluation inside its original branch, crosses only eager positions
with inert preceding operands, and rejects remaining references to the original
union value, including closure captures. Record elimination can then simplify the
payload fields. Exported representations are unchanged.

### Complementary integer filters

Native .NET function bodies recognize adjacent filters on the same integer list
when their callbacks compare the item against the same captured integer using
`<` and `>=`. The runtime counts the smaller items, then fills disjoint views
of one exact-sized array in source order using the input view offset. An
immediate append can use the entire array directly. Other predicates, including
floating-point comparisons and effectful calls, retain independent filters.

### Interpreter frames

LIR calls begin with one argument above the closure's captured symbol map.
Local bindings extend that frame. Closure creation copies only the requested
symbols into a persistent map, while a recursive group materializes its shared
environment before the body runs. Tail calls replace the current frame.

## Bounded integer arithmetic

Inference resolves signed literals against the enclosing binding and retains the range on each checked literal. Named ranges use the resolved declaration name. Anonymous ranges compare by endpoints. The reference evaluator and LIR interpreter carry the range with the integer so calls through polymorphic closures can check the actual operand type. The compiler tracks bounds in semantic types through specialization and artifact serialization.

C# and .NET use signed 64-bit storage and check arithmetic in a wider intermediate representation. Both bounds are tested before narrowing. The optimizer treats potentially failing bounded arithmetic as observable. Conversion intrinsics carry the checked destination through their function signatures.

## Extension functions

The parser records a contextual receiver marker on the declaration. Import
expansion retains direct import sites for member visibility. Type inference
tracks members per source module in declaration order. It gives each
implementation a unique internal name that source identifiers cannot spell.

The type checker records the selected application on the original expression
and rewrites the typed program and expression type evidence together before
symbol resolution. The evaluator and HIR lowering therefore consume ordinary
applications. No backend lookup or runtime member registry is required.
