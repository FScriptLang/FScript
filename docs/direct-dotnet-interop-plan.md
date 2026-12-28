# Direct .NET interop experiment

Can a script use a BCL method without declaring a signature, building a provider
assembly or losing static checking? Start with one script that has to work in
the interpreter and compiled programs. The [first milestone](./specs/direct-dotnet-interop.md) covers static calls.
The later experiments below remain proposals.

## First script

```fsharp
import dotnet::System as Bcl
import dotnet::System.IO as IO

let args: string list = Bcl.Environment.GetCommandLineArgs()
let magnitude: int = Bcl.Math.Abs (-42)
let scale: float = Bcl.Math.Abs (0.0 - 0.5)
let summary = Bcl.String.Join ", " ["red"; "blue"]

IO.File.WriteAllLines "report.txt" [summary]
let lines = IO.File.ReadAllLines "report.txt"
(magnitude, scale, summary, lines)
```

With a trusted host and a writable temporary directory, expect
`(42, 0.5, "red, blue", ["red, blue"])`. Check the process arguments
separately with a known sentinel argument. The executable and launcher arguments
can differ across backends. Keep `Env.Arguments` as the script argument API.

Recognize `dotnet::` only after `import`. Require a namespace and a file-local
alias. Keep `x :: xs`, quoted file imports and their diagnostics unchanged.
Use ordinary FScript application, including `()` for a parameterless method.
`Bcl.String.Join (separator, values)` passes one tuple. Do not silently unpack it.
No global `dotnet` binding or implicit namespace search.

## 1. Prove the call path before changing the grammar

Use a test harness to bind the exact methods in the first script. Pass an
ordinary typed external descriptor to the evaluator and try the existing
`ClrBindings.bindMethod` and `Lir.TargetImport` path for compilation. Inspect
generated C# and IL. Record which conversions already work and which need
explicit lowering. In particular, check that C# cannot select another overload
after conversion. Test a void return and round-trip a string list through an
array, including an empty list with an explicit element type.

Run the same cases through AST evaluation, executable LIR, C# and .NET IL.
Publish and run a Native AOT smoke program using the static calls. Require a
direct compiled call with no provider DLL, runtime method search or dynamic code
generation. If a target cannot represent the call, identify that gap before
adding more types. Keep all registration scaffolding in tests.

## 2. Resolve names and types on demand

- Extend `Parser.fs` and `IncludeResolver.fs` to distinguish namespace imports
  from files before path resolution. Reuse ordering, duplicate-alias and module
  scope checks. Test nested scripts, alias shadowing and missing members.
- Let a .NET host supply a resolver against an explicit target framework
  reference set. Keep reflection and filesystem discovery outside
  `FScript.Language`. A host without a resolver and the JavaScript target should
  diagnose the import at its source span. Ordinary scripts pay no discovery cost.
- Resolve only referenced public static methods. Read metadata without invoking
  a getter, method or type initializer. Preserve assembly, declaring type,
  exact parameter and result types, conversion steps and source span in the
  binding. Use a distinct internal identity for each selected overload.
- Start with `unit`, `bool`, `int` as Int64, `float` as Double, non-null strings
  and one-dimensional arrays of supported elements. Reject unsupported nulls
  at the boundary with a member-specific error. Use fresh arrays and snapshot
  results. No implicit write-back.
- Filter by arity and supported signatures, then prefer exact scalar matches.
  Resolve each application independently using inferred argument types.
  Test `Math.Abs` at both types in one scope. Avoid choosing by reflection order.
  Report ambiguous calls with candidate signatures and the annotation needed
  when one exists. Reject unresolved partial applications initially.
- Add a higher-order probe, `paths |> List.map IO.File.ReadAllText`. Use the
  expected function type to select the unary overload. If inference lacks
  enough evidence, require a typed lambda and record that limitation.

A local .NET 11.0.1 metadata check found one public static
`Environment.GetCommandLineArgs` overload, eight `Math.Abs`, thirteen
`String.Join` and four `File.WriteAllLines` overloads. These are useful probes,
not counts to hard-code in tests.

## 3. Check safety and semantics before widening support

- Require explicit host enablement and the existing `Native` grant. Check
  policy during resolution and invocation, including aliases, captured functions
  and compiled entry points. Treat unrestricted CLR calls as trusted code.
  Verify denial before side effects. Keep existing injected functions and FFI
  registration independent.
- Preserve left-to-right evaluation, exception order and single evaluation of
  arguments. Treat calls, property reads and collection enumeration as effectful
  and potentially throwing. Compare optimized and unoptimized programs with
  two reads separated by a write, an unused failing call and a skipped branch.
  Check source spans and avoid exposing reflection wrapper exceptions.
- Compare cold resolution, warm calls and allocations against equivalent host
  functions. Measure list conversion separately from method invocation. Check
  that an unused import does not enumerate the BCL or inflate AOT output.
- Run language, runtime, compiler, LIR and backend conformance tests alongside
  the existing sample and FFI suites. Verify no change in JavaScript execution
  of ordinary scripts. Update the specs and architecture when implementing.
  Plan LanguageServer completion, hover and diagnostics against the same
  metadata without executing user code. Coordinate grammar highlighting in
  vscode-extension and examples in the Next manual.

## Further experiments, in order

1. **Collections and nullability.** Add checked integer narrowing and nullable
   inputs and results. Try `List<T>`, `IReadOnlyList<T>`, `ICollection<T>` and
   `IEnumerable<T>`. Prefer an array overload over an equivalent enumerable
   projection. Test one-shot enumeration, disposal, exceptions and unbounded
   sequences before adopting eager snapshots as a general rule.
2. **Objects.** Try `Uri` and `DateTime` for constructors, instance methods and
   properties. Preserve class identity and struct value semantics. Read getters
   on demand. Define collisions with FScript extension methods. Defer resource
   ownership, setters and mutable receivers.
3. **Out parameters.** Try `import dotnet::System as Bcl` with
   `let (ok, value) = Bcl.Int32.TryParse "42"`. Omit pure out parameters from
   inputs and return the method result followed by outputs in declaration
   order. Test success, failure and competing overloads. Decide the shape for
   void methods separately. Keep `ref` and pointer parameters unsupported.
4. **Coverage review.** Count usable, ambiguous and unsupported calls in a
   representative set of file, text, math, date and URI scripts. Report why
   each failed. Use the results to prioritize generics, delegates and tasks.
   Keep NuGet discovery, arbitrary assemblies and FFI changes outside this trial.

Proceed beyond static calls only if the first script produces equivalent
results and effects across targets, permission failures are consistent, and
generated programs require no extra user-built assembly.
