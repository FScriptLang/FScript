# FScript extension functions with `this`

Let FScript authors call a named function through its first argument using dot syntax.

```fsharp
type Distance = Distance of float

let double (this Distance x) = Distance (x * 2.0)
let scale (this Distance x) factor = Distance (x * factor)

let d1 = Distance 1.0
let d2 = d1.double()
let d3 = d2.scale 3.0
```

The example should produce `Distance 6.0`. It uses float literals to isolate member lookup from numeric conversion.

## Declarations and calls

- **Extensions are accessible exclusively through dot notation.** A declaration with `this` creates no ordinary local or module-qualified function binding. At compile time, rewrite the member call to apply the selected implementation to the receiver first, then to the remaining arguments.
- Allow `this` only on the first parameter of a named top-level function. Reject it in nested declarations and `fun` expressions.
- Use the existing [single-case union parameter rules](./specs/syntax-and-indentation.md#single-case-union-parameters) for constructor patterns such as `(this Distance x)` to bind the payload. Accept explicitly typed receivers such as `(this d: Distance)` or `(this x: float)` to bind the whole value. Reject untyped `(this x)`.
- Require `d.double()` when the receiver is the only declared parameter. Reject bare `d.double` and suggest adding `()`.
- Allow `d.scale 3.0` and `let times = d.scale`. Partial application yields an ordinary function with no extension status.

## Member lookup

Resolve `d.scale` by receiver type and member name. A local ordinary function cannot provide or hide a member. Report ambiguity at the dot expression when a field and an available extension both match.

```fsharp
let scale (this Distance x) factor = Distance (x * factor)

let compute (d: Distance) =
    let scale x = x + 1
    d.scale 3.0
```

This calls the Distance extension. Moving its declaration below `compute` makes the member call invalid unless another applicable extension is already available.

## Module visibility and overrides

- Follow [module visibility](./specs/syntax-and-indentation.md#module-visibility). A top-level `let private scale (this Distance x) factor = ...` is available only in its defining file. Public signatures cannot expose private types.
- Extensions are public by default. Follow [ordinary import visibility](./specs/syntax-and-indentation.md#import-directive). A direct import makes the module's public extensions available through dot notation regardless of alias. Importing Physics alone does not bring in extensions from its dependency Geometry.
- Allow a module to override an imported public extension from the local declaration onward. Earlier calls and calls in the defining module retain their original target.
- Identify an extension by receiver type and function name. Reject a second declaration with that pair in the same module, even if the remaining parameters differ. Different receiver types may share a member name. There is no overload resolution.
- Reject a second import that introduces a distinct extension with the same receiver type and name. A local declaration can override an imported extension.

## Proposed technical design

Resolve each member call once during type checking. Both execution paths should receive an ordinary application of the selected implementation. This keeps member selection out of the runtime and makes the target independent of later declarations.

| Source | Checked behavior |
| --- | --- |
| `d1.double()` | Pass the receiver once. The empty parentheses mark invocation. |
| `d1.double` | Report a missing invocation and suggest `d1.double()`. |
| `d2.scale 3.0` | Apply the selected implementation to the receiver and then the factor. |
| `let times = d2.scale` | Capture the receiver once. The result has type `float -> Distance`. |
| `d.reset()` when `reset` declares a second parameter `()` | Pass an actual unit argument after the receiver. |
| `makeDistance().double().scale 3.0` | Evaluate the factory once. Resolve the next member on the result of `double()`. |

Keep existing numeric typing. The original integer literals fail the current float checks. The feature adds no conversions.

### 1. Parse declarations and preserve source information

Extend [Ast.fs](../src/FScript.Language/Ast.fs) and [Parser.fs](../src/FScript.Language/Parser.fs) before the parser folds parameters into lambdas. Recognize `this` contextually inside receiver syntax so existing uses such as `let this = 1` and `(this: Distance)` remain valid. Reuse typed parameters and single-case destructuring. Keep the receiver's full type separate from its payload binding.

Record the member name, spans, visibility, declared parameter count and receiver form. Declared arity distinguishes receiver-only functions from functions that take unit, even when the body returns another function. Preserve the syntax in [Pretty.fs](../src/FScript.Language/Pretty.fs) and source analysis.

**Check** parser round trips, ordinary identifiers, both accepted forms, and targeted errors for missing types, invalid patterns, nested declarations, lambdas and later parameters.

### 2. Resolve a local extension end to end

Start with the opening example in one file. In [TypeInfer.fs](../src/FScript.Language/TypeInfer.fs), keep a member table separate from ordinary names. Key it by resolved receiver type and member name. Use the existing type system to resolve aliases and generic parameters. Preserve nominal identities across modules. Never search by remaining arguments or infer a receiver from a member name alone.

Check the receiver first. Keep module-qualified references on the existing path. For a known receiver, check visible fields and attached extensions together. Report both locations on a collision. If neither matches, retain the usual missing-member diagnostic. For an unknown receiver, preserve record inference such as `let read x = x.value`.

Inspect the application surrounding a member before rejecting a bare receiver-only access. Consume the empty invocation only for a receiver-only declaration. Preserve function-valued fields, explicit unit parameters, argument order and currying. Check recursive declarations using the existing recursive visibility rules.

**Check** the example yields `Distance 6.0`. Verify ordinary names cannot capture a member, a declaration creates no ordinary binding, and a later extension cannot repair an earlier unresolved use.

### 3. Carry the selected target through execution

Give each implementation a compiler-generated identity inaccessible to source name lookup. Save the selected identity and source span at the call site. Use a shared rewrite for typed expressions used by [Eval.fs](../src/FScript.Language/Eval.fs) and the resolved program used by [HirLowering.fs](../src/FScript.Compiler/HirLowering.fs). Keep the rewrite consistent with type and symbol information for generated expressions.

Emit ordinary resolved applications and symbol references. Keep the original source for diagnostics, debugging and editor navigation. Avoid new runtime dispatch, backend instructions or public host bindings.

**Check** compare evaluator, LIR interpreter and compiled .NET results. Inspect HIR for the chosen symbol and absence of a field read at extension sites. Use a side-effecting factory to check single evaluation, including when a partial application is reused. Check explicit unit, chained calls and a receiver-only function returning a function.

### 4. Enforce module boundaries and declaration order

The [import resolver](../src/FScript.Language/IncludeResolver.fs) flattens dependencies. Preserve each file's direct import edges, source identity and visibility. Build each file's initial member table from its direct imports. Deduplicate the same declaration reached through aliases. Apply local declarations in order. Never mutate the imported module's table.

| Scenario | Expected result |
| --- | --- |
| Two types declare the same member name | Both resolve by receiver type. |
| Two local declarations use the same type and name | Reject the second, even with different parameters. |
| Two direct imports supply distinct implementations for one key | Reject the second import even without a call. Cite the first origin. |
| A module overrides an imported member | Calls before and after the declaration keep distinct targets. |
| A module uses a private extension internally | Its public functions still work. Importers cannot see the private member. |
| Only a dependency or sibling imports the extension | The calling file gains no member. |
| An accessible field and extension share a name | Report ambiguity at use. Respect existing field privacy. |

Update [Interactive.fs](../src/FScript.Language/Interactive.fs) to retain extension metadata and implementation identities across submissions without exposing them as ordinary functions. Check that failed submissions leave the previous table intact and earlier expressions do not run again.

**Check** run the table as multi-file tests, including private receiver types, a second alias, and a local private override. Exercise incremental CLI and browser session paths.

### 5. Document and validate the language change

Update [syntax](./specs/syntax-and-indentation.md), [supported types](./specs/supported-types.md), [compiler semantics](./specs/compiler-semantics-baseline.md), [typed IR architecture](./architecture/typed-ir-and-backends.md) and [REPL architecture](./architecture/repl-architecture.md) alongside the affected code. Include a runnable sample and a one-line Unreleased entry in [CHANGELOG.md](../CHANGELOG.md).

Run the Release suites for FScript.Language.Tests, FScript.Runtime.Tests, FScript.Compiler.Tests, FScript.Interpreter.Lir.Tests, FScript.Backend.DotNet.Tests and FScript.Conformance.Tests. Add regressions where the behavior is owned. Include ordinary field calls, qualified references, numeric types and existing privacy behavior.

Run `make format-changelog`, `make check-changelog-format`, `make verify-changelog`, `make build`, `make test` and `make smoke-tests` using the repository's latest stable Terrabuild selector. Require zero build warnings and passing checks. Review the final diff for unrelated changes.

### 6. Verify downstream adoption separately

- **LanguageServer** consumes released Language and Runtime packages. Verify completion after a dot, receiver-aware signatures, privacy, navigation to the selected declaration, references, formatting and diagnostics. Check that hidden implementations stay out of ordinary completion. Run its build, tests, release-management tests and distribution checks.
- **vscode-extension** owns TextMate highlighting. Test contextual `this` and existing identifiers. If the grammar changes, run client tests, prepare the server, package and inspect the VSIX.
- **Website** owns manual examples and playground verification. Check the same sample against the adopted browser package before claiming support.

The core change can be reviewed independently. Local integration tests can check downstream behavior early. Released consumer support requires verification with the actual packages. Publishing, tagging and deployment are separate actions.
