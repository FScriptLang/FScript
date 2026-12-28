# FScript Assemblies, Roles, and Usage

## Purpose
This document describes how FScript is split into assemblies and how they are used together in applications.

## Assembly overview

### `FScript`
Role:
- Command-line tool (`fscript`) to execute `.fss` files.

Responsibilities:
- Parse CLI arguments.
- Resolve execution mode (file, stdin, `version`, REPL), sandbox root, and script arguments after `--`.
- Build runtime context and extern registry.
- Inject CLI environment value (`let Env`) into script execution (with stdlib `Environment` type).
- Execute parse -> type inference -> evaluation pipeline.
- Print final result and report parse/type/eval errors.

Use this when:
- You want to run scripts directly from terminal/CI.
- You want a ready-to-use executable without writing host integration code.

### `FScript.Language`
Role:
- Embeddable language engine.

Responsibilities:
- Core language model and AST.
- Lexer and parser.
- Type system and Hindley-Milner inference, including identity-bearing `TNumeric` variables restricted to `int`, bounded integers or `float`; substitution, generalization, and instantiation preserve their constraints, while renderers display unresolved variables as `numeric`.
- Optional per-inference local-variable type capture for editor features; ordinary script inference does not allocate this telemetry.
- Evaluator and value model. The interpreter specializes generic host signatures with inferred range types before validating a call. It keeps the registered descriptor unchanged so separate calls can use different ranges.
- Incremental inference and evaluation state for REPL-like hosts.
- Pretty-printing of evaluation results.

Use this when:
- You want to embed the language in another .NET application.
- You need language processing independently from default runtime extern catalog.

### Interpreter list access

The AST interpreter recognizes the original built-in descriptors by reference.
A typed script call to one of these descriptors skips the generic host argument
and result walks. Permission checks still run before dispatch. Copied descriptors,
host functions and direct host applications of built-ins retain validation.

`ListAccess` keys metadata by list head identity using a .NET
`ConditionalWeakTable` or a JavaScript `WeakMap`. The interpreter caches the
length on demand. Reads below index 32 walk the list directly. On the third
deeper lookup, the interpreter starts recording a reference to every 32nd tail
up to the requested position. At 4,096 references it drops every other entry
and doubles the stride. This bounds storage per indexed head. A first lookup
can still take linear time. Each .NET entry has its own lock, held only while
reading or extending metadata and traversing immutable list cells.

### Runtime property validation

`FScript.Runtime.Tests` has friend access to Runtime's internal codec modules so
generated tests exercise the actual JSON/XML implementations. Other provider
properties use public descriptors or `ScriptHost`, with independent data models
and a shared FsCheck runner. The generated C#/.NET serializers and compiled SDK
adapter separately reject non-finite JSON numbers to preserve runtime behavior.
See [runtime FFI properties](../guides/runtime-ffi-property-tests.md).

### `FScript.Compiler`
Role:
- Reusable .NET compiler pipeline for typed HIR, executable LIR, and IR artifacts.

Responsibilities:
- Consume the resolved typed result produced by `FScript.Language`.
- Validate and lower HIR to backend-independent LIR.
- Serialize and validate whole-program `.fsir` artifacts.

`FScript.Compiler` depends on `FScript.Language` and is intentionally excluded from the Fable JavaScript package.

### `FScript.Interpreter.Lir`
Role:
- Backend-independent execution engine for validated LIR.

Responsibilities:
- Execute LIR values, closures, decision trees, aggregates, intrinsics, and failures.
- Validate caller-provided LIR and return one structured execution diagnostic on failure.
- Supply script identity and arguments through `InterpreterContext`.
- Reject reachable unsupported target or host linkage with interpreter diagnostics.

`FScript.Interpreter.Lir` depends on `FScript.Compiler`; the core compiler has no dependency on the interpreter.

### `FScript.Backend.CSharp` and `FScript.Backend.DotNet`
Role:
- Consume validated LIR to emit an independent C# project or optimized .NET assembly.
- Share concrete HM specialization and simplification in `FScript.Compiler`.
- Bind FFI calls and external types to the CLR; report target-specific diagnostics.
- Optionally publish self-contained or Native AOT executables through the .NET SDK.

Consumer tests follow the same boundary: `FScript.Interpreter.Lir.Tests` owns LIR execution; `FScript.Backend.DotNet.Tests` owns native generation. `FScript.Compiler.Tests` covers HIR, lowering, LIR validation, and artifacts.
`FScript.Conformance.Tests` compares source, artifact-round-tripped LIR, generated C#,
and optimized .NET execution using bounded typed programs with shrinking and replay.

NuGet:
- `MagnusOpera.FScript.Language`

Fable:
- The project is Fable-compatible for source package consumers.
- Fable hosts should use the JavaScript facade rather than consuming raw F# discriminated unions directly.

### `FScript.JavaScript`
Role:
- Fable-compiled JavaScript facade for Node and browser-compatible ESM hosts.

Responsibilities:
- Compile `FScript.Language` to JavaScript through Fable.
- Expose stable JS entry points such as `run`, `parse`, `infer`, `evaluate`, `load`, and `invoke`.
- Provide a small stateful session API for browser sandbox and REPL-like JavaScript hosts.
- Convert between FScript runtime values and tagged JavaScript objects.
- Carry complete type/union/function registrations through compilation, evaluation, exports, and sessions.
- Provide JavaScript type/function descriptor helpers with explicit types; preserve opaque payloads through authenticated weak-key handles and bind script callbacks to active runtimes.
- Accept JavaScript-provided externs with explicit type schemes.
- Resolve imports through host-provided virtual source maps or resolver callbacks.

Use this when:
- You want to run or embed FScript from JavaScript.
- You need repeated invocation of exported script functions from a JS host.
- You want to provide JS externs without loading the .NET runtime extern catalog.

npm:
- `@magnusopera/fscript`

### `FScript.Runtime`
Role:
- Runtime integration layer and extern catalog.

Responsibilities:
- Host context model (`RootDirectory` and related host constraints).
- Built-in external function modules (filesystem, JSON/XML, regex, hash, GUID).
- Extern registry composition.
- Host-oriented decoding helpers and sandbox-aware path checks.

Use this when:
- You want the built-in extern ecosystem ready to use.
- You want a baseline runtime integration layer to extend with custom externs.

NuGet:
- `MagnusOpera.FScript.Runtime`

### Independently maintained language server

`FScript.CSharpInterop` and `FScript.LanguageServer`, including their regression
suite and release assets, live in
[FScriptLang/LanguageServer](https://github.com/FScriptLang/LanguageServer).
The server consumes released Language/Runtime NuGet packages. It has its own
version; it does not require FScript source or an installed CLI to run.

## Typical composition

### CLI execution path
1. `FScript` reads CLI args, splits script arguments after `--`, and picks mode: file path, piped stdin, `version`, or interactive REPL.
2. For execution modes, `FScript` builds `HostContext` root and resolves externs:
   - `HostContext` includes `RootDirectory` and root-relative `DeniedPathGlobs`
   - default runtime externs from `Registry.all` (unless `--no-default-externs`)
   - optional user extern assemblies via `--extern-assembly`
   - duplicate extern names are rejected as fatal CLI errors
3. `FScript` injects `Environment`/`Env` metadata:
   - file mode: `ScriptName = Some <file name>`, `Arguments = [..]`
   - stdin mode: `ScriptName = None`, `Arguments = [..]`
   - REPL mode: `ScriptName = None`, `Arguments = []`
4. `FScript` invokes `FScript.Language` parse/infer/eval pipeline.
5. `FScript` prints result (or version in `version` mode).

### Embedded host path
1. Host app references `FScript.Language` and (optionally) `FScript.Runtime`.
2. Host builds `HostContext` and extern list.
3. Host runs parse/infer/eval programmatically.
4. Host decides output, logging, and error handling behavior.

### JavaScript host path
1. Host app imports `@magnusopera/fscript` as an ESM package.
2. Host provides optional JS externs through `extern({ name, arity, scheme, invoke })`.
3. Host executes `run` for one-shot evaluation or `load` plus `invoke` for repeated calls.
4. Host receives tagged JS values and structured JS errors.
5. Host resolves imports from virtual paths using `sources` or `resolveImport`; no file-backed resolver is available in Fable builds.

## Dependency direction
- `FScript.Language` has no dependency on `FScript.Runtime`.
- `FScript.Compiler` depends only on `FScript.Language`.
- `FScript.Interpreter.Lir` and `FScript.Backend.CSharp` each depend on `FScript.Compiler`.
- `FScript.Backend.CSharp` depends on `FScript.Compiler`; `FScript.Backend.DotNet` uses that emitter and Roslyn to produce PE assemblies.
- `FScript.JavaScript` depends on `FScript.Language` and Fable packages.
- `FScript.Runtime` depends on `FScript.Language` types.
- The independent `FScript.CSharpInterop` consumes released `FScript.Language` and `FScript.Runtime` NuGet packages.
- `FScript.LanguageServer` depends on `FScript.CSharpInterop` in the LanguageServer repository.
- `FScript` depends on `FScript.Language`, `FScript.Runtime`, `FScript.Compiler`, `FScript.Interpreter.Lir`, `FScript.Backend.CSharp`, and `FScript.Backend.DotNet`.

This keeps the language engine reusable while runtime capabilities remain host-configurable. The JavaScript facade is intentionally separate from `.NET` runtime externs: v1 exposes core language hosting, virtual imports, tagged values, and JS-provided externs, while filesystem, console, task, and other runtime modules stay in the .NET runtime layer.

## Host-managed value transport

`FScript.Language` owns host type descriptors, `ExtensionRegistration`, `HostInterop`, and `VHostManaged`. The value contains visible field snapshots, type metadata, and an opaque host payload. Inference resolves registered types separately from constructible records. Internal record-shape variables retain the whole argument type and carry a constructibility requirement for record updates; they participate in substitution, generalization, and instantiation. No new script syntax or language trait is added.

`FScript.Runtime.ScriptHost`, interactive sessions, and the CLI pass a registration through inference and evaluation. The SDK provider attribute accepts SDK function lists or registrations; Runtime adapts these to Language. No process-global host type registry or second invocation bridge is used. Field projection, matching, equality, and display share visible-field behavior; serialization never traverses the opaque payload. See the [host-managed type specification](../specs/host-managed-types.md).

## Shared external-function environments

`FScript.Runtime` owns TOML parsing, effective environment settings and the provider loader extracted from the CLI. Parsing is independent of executable loading. `FScript.Language` continues to depend on neither Runtime nor TOML. CLI and LSP use the same registration metadata and validation.

The VS Code extension, maintained in [FScriptLang/vscode-extension](https://github.com/FScriptLang/vscode-extension), owns discovery, persisted selection, trust gating and a base language-client/server process per workspace folder, with lazy additional isolated processes for document-specific automatic environments and a separate default client for standalone/untitled documents. Automatic selection chooses the nearest containing manifest within the owning folder; explicit selections/settings stay folder-wide. Configuration paths and trust enter through initialization options. The server reports effective settings/watch paths through `fscript/environmentInfo`; JavaScript does not parse TOML or duplicate signatures. Process replacement reloads assemblies and discards analysis caches together. Document ownership filters isolate nested workspace roots and distinct automatic manifests within a root; imports use the requesting environment. Folder routing changes serialize process replacement before resynchronizing open buffers. See [environment configuration](../specs/environment-configuration.md).

## CLR projection helpers

`FScript.Extensibility.HostTypes` owns opt-in CLR type/property attributes, reflection over visible properties, and a shared field mapping used to derive descriptors and snapshot values. It creates SDK descriptors and snapshots; Runtime translates these into Language representations through `ExtensionBridge`, while inference and evaluation retain native validation. Typed retrieval checks expected projection metadata and payload CLR type without evaluating getters. Reflection helpers do not add a global registration cache, CLR method discovery, or a dependency from Language to Runtime.

The reflection attribute's `ScriptConstructible` option selects the existing ordinary-record descriptor encoding (`HostManaged = false`) or opaque encoding. Constructible F# records require all constructor fields to be visible at descriptor initialization. SDK projection converts SDK record values back into CLR records with recursive container conversion and checked integer narrowing; Language continues to operate on ordinary records and has no dependency on CLR construction. Opaque mode retains its payload validation and transport rules.


## Export declarations

The parser recognizes `[<export>]` and `[<export(staticData)>]` at top-level let declarations and marks the existing visibility flag. Metadata uses the dedicated `StaticData` AST, which cannot represent executable expressions. Attributed declarations retain it through include rewriting and resolved inference. Type inference resolves union constructors and checks static payloads without the evaluator. `ExportSignatures.fromResolvedProgram` exposes names, optional function signatures, metadata values and types, and source spans. Runtime `ScriptHost.LoadedScript.Exports` carries the same information; inspection APIs return it without executing the program. Terrabuild-specific types and validation remain entirely in the host. HIR preserves source attribute metadata.


## Typed host function adapters

`FScript.Extensibility.HostFunctions` inspects the declared F# function type once to prepare its curried invocation steps, scheme, arity, and argument/result codecs. `HostTypes` owns the shared CLR-to-script type projection and snapshot/restoration logic for both object fields and function boundaries. The adapter validates explicit registrations during construction and validates values before handler execution and after result conversion. It returns the existing `ExternalFunction`; no new invocation mechanism, global registry, Language dependency, assembly discovery protocol, or JavaScript authoring API is introduced.

## FFI graphics sample

`samples/ffi` separates script-owned geometry and scene decisions from the native renderer. Its F# provider library lives in `samples/ffi/Provider`, beside `Renderer` and `Tests`, so Terrabuild can discover each project separately. It references the independent Extensibility SDK and a small C# GLFW/OpenGL backend; the backend has no Language or Runtime dependency. `teapot.fss` tessellates Bézier control points and supplies vertices/normals/indices; `scene.fss` supplies camera, light, material, and animation. `main.fss` starts execution through callback-based `Graphics.run`/`Graphics.runHeadless` externs; the provider invokes setup and frame closures through `ExternalCallContext.Apply` on the window thread. Static compiler companions instead bind typed CLR calls and unary setup/render delegates, allowing the same script to compile to Native AOT without SDK dispatch. The renderer calls its small set of GLFW/OpenGL entry points through unmanaged function pointers. GLFW runtime binaries and their license are embedded in the renderer assembly and extracted by content hash only on graphical startup; no managed assembly path or dynamic delegate generation is required. Geometry uses array-backed native records while preserving script list semantics. No sample executable project is required. Sample tests use a recording backend and require no display; graphical checks remain explicit. These sample-only dependencies do not enter the CLI, Runtime package, or JavaScript build.

The macOS release entitlement permits external native dependency signatures for explicitly loaded providers. The graphics backend resolves its bundled native assets relative to its provider assembly; the CLI installation directory and system search paths are not modified.

## CLI manifest discovery

The CLI supplies the entry script directory (or cwd for stdin/REPL) to Runtime’s `EnvironmentConfiguration.resolveForCli`. This selects only that directory’s `fscript.toml`, then delegates to the existing explicit parser/merger and atomic provider loader. Discovery never changes roots, searches parents, or loads per-import environments. Embedders and the language server retain explicit `resolve` semantics. VS Code’s run task passes its selected `--config`, or `--no-config` when no environment is selected, so CLI discovery cannot override editor selection. Runtime parses optional compile defaults alongside environment settings without depending on a compiler. The CLI's `CompileOptions` module resolves those defaults with explicit positive/negative flags and conventional output paths before provider loading or generation. Compiler embedding APIs keep explicit options and do not discover configuration.

## Foreign union registration

Language owns `HostUnionDescriptor` and the registration’s `Unions` collection. Registered union definitions populate the existing inference constructor map and evaluation environment, including qualified names. Runtime alone reflects attributed F# unions and reconstructs CLR cases; multiple payload fields map to script tuples. Its shared codec also maps F# sets to lists and reconstructs sets with CLR ordering/deduplication. EnvironmentLoader merges union descriptors atomically with records/functions, and LSP completion/hover consumes the same registration.

## Release assembly identity

The independent LanguageServer tag workflow versions only server-owned assemblies with its LSP release version. Language and Runtime retain their matching released NuGet assembly identities, and Extensibility retains its SDK identity. The staged-server suite verifies these identities and actual provider loading before publishing portable server assets. FScript releases no longer package the LSP.

## Independent extension SDK

`FScript.Extensibility.dll` belongs to its own sibling repository and NuGet release lifecycle. FScript uses SDK 3.0.1 so the SDK and the host reference the same FSharp.Core 11 assembly identity during Roslyn compilation. Extension assemblies reference `MagnusOpera.FScript.Extensibility` without Language or Runtime. Attributes, CLR projection helpers, SDK descriptors, type schemes, values, and opaque callable/task interfaces live there. Public record and union shapes are frozen within 3.x; its unsigned assembly version stays `3.0.0.0`.

Runtime depends on the SDK and translates registrations through `ExtensionBridge.toLanguageRegistration`. The bridge transports generic opaque metadata and exposes library asynchronous I/O without worker scheduling. Task spawning and awaiting remain script operations; Mailbox workers stay private to Runtime. Language retains its native inference types and values and has no SDK dependency, including in Fable builds. Providers receive SDK `HostContext` with adapted default functions. Configured loading still merges registrations atomically and performs native validation before analysis or evaluation.

Runtime implements and registers the default library operations. It owns the filesystem root and denied-glob checks, and it injects `FsKind` and `Mailbox<'message, 'state>` through the normal registration path. The compiler receives the bundled mailbox's typed CLR bindings from the CLI host. Source and compiled mailboxes share the queue implementation.

Callbacks and tasks cross through host-owned handles tied to an evaluation session. Contexts expire on handler return; sessions expire after evaluation/invocation. Conversion retains visible snapshots, payloads, and nominal metadata, while callback errors preserve interpreter source locations. The bridge never exports ASTs, closure environments, or worker state.

Builds default to the independently published SDK package. Set `/p:UseLocalFScriptExtensibility=true` to use the sibling SDK checkout for development.

## NuGet environment resolution

Runtime owns `NuGetEnvironment`, backed by the netstandard-compatible NuGet.Commands 6.14.3 client and an embedded portable RID graph from .NET SDK 10.0.401 (MIT; see Runtime's third-party notice). Environment parsing records package IDs, optional versions and provider or library mode without I/O. Loading resolves the full graph against the manifest's NuGet.Config hierarchy, chooses framework/RID runtime assets, stages them atomically in the manifest-local `.fscript` cache, and applies existing attributed SDK provider discovery once per compatible assembly, including marked provider dependencies. No SDK installation, MSBuild subprocess, package targets, or scripts are involved. A per-environment filesystem lock protects concurrent restores. Selected package versions and staged assembly paths are returned by `loadWithInfo`; `load` delegates and returns only the registration.

For each mode, the loader follows dependency edges in the selected NuGet target.
Provider discovery uses the provider closure excluding explicit library roots.
Only managed assemblies belonging to library roots contribute namespace entries.
Their dependency closure supplies signature types. The library catalog is
scoped to the loaded environment and is separate from the SDK registration.
The Language layer only parses and routes the alias. It has no NuGet dependency.
The independent language server can use `DotNetImports.prepareDocument` for
source overlays and `DotNetImports.EditorCatalog` for projected member metadata.
The catalog shares the importer's discovery rules and caches members for the
lifetime of one loaded environment. The framework index is process-wide.
NuGet library staging also copies adjacent XML documentation for offline lookup.

CLI and LSP share the provider pipeline. LSP invokes it only after workspace trust, exposes resolved packages through environment-info and the configuration tooltip, and watches staged DLLs using existing restart handling. Failed restoration never exposes a partial registration. One non-collectible `ExtensionLoadContext` owns the complete resolved NuGet environment, with SDK and FSharp.Core types unified to the host. All package providers share one copy of their numerical core dependencies, while host implementation dependencies remain separate. Consumers can reference an owner’s script descriptor in their schemes without registering it twice. Explicit and transitive provider references are deduplicated. Local DLL injection retains `Assembly.LoadFrom`. This follows the [shared-contract plugin model](https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support). Runtime owns all NuGet dependencies; Language/Fable and the independent Extensibility SDK remain unchanged.

## Nested record updates

The parser lowers dotted paths to ordinary field reads and copy updates.
Private let bindings evaluate each receiver once and thread the latest root
through interleaved assignments. Inference, CLR property resolution and all
backends consume these existing expressions.

## Debugger execution

`DebugLaunch` passes the selected environment, prelude and source loader to
`DotNetImports.prepareDocument`. The debug session uses the corresponding
catalog for property metadata and reads only safe snapshots. The evaluator
skips generated argument frames and keeps script callback frames.


Language owns the shared evaluator with eager completion and resumable continuations and .NET-only low-level debug
hooks. Runtime owns `DebugSession`: logical tasks, frames, breakpoint policy, safe
inspection, and watch validation. `FScript.DebugAdapter` translates DAP without
implementing language semantics. The CLI hosts adapter and script-process modes;
VS Code selects the environment and launches the installed CLI. Script terminal
I/O and authenticated debugger IPC are separate.

The main task preserves its process main thread. Background script continuations
release scheduler workers on pause/await; synchronous native calls use task-owned
threads, allowing callback suspension without scheduler starvation. Fable uses
the synchronous continuation driver and contains no debugger API. See the
[debugger specification](../specs/debugger.md).

## Interpreter host policy

Language owns the permission enum, native descriptor requirements, registration grants, evaluator checks, and propagation through task/callback contexts and retained states. Runtime classifies standard externs, filters host registries, retains policy on loaded scripts, and gates provider loading. The Extensibility SDK retains its stable record layout: Runtime associates forwarded default implementations with their original requirements using weak implementation identity metadata; unknown SDK implementations require Native. Forwarding delegates also check the original requirement at execution, so wrapping or renaming cannot remove the check. Provider code cannot choose grants. CLI execution and analysis resolve exact permission selections from command-line flags, then the selected manifest, then None. Environment settings preserve omitted versus explicit empty selections; the loader intersects selections with the host ceiling. Editor and debugger environments apply the same default-deny selection. Compilation explicitly clears the manifest permission selection and loads All; generated programs do not enforce interpreter policy. Terrabuild supplies IO and Threading without Interactive or Native.

## Container-backed build graph

`make build` and `make test` delegate to the Terrabuild executable on `PATH` through `.build/run-terrabuild.sh`, which checks both the process exit code and the JSON completion status. The test graph builds prerequisites and caches successful test results independently. Missing Terrabuild or a failed graph fails the command without falling back to the host .NET SDK. `make test` also checks changelog formatting; release and build-tool regression suites remain separate on-demand Make targets.

Tag pushes run the shared CI workflow on the tagged commit while a separate job builds the versioned release packages. The macOS ARM64 runner verifies the unsigned CLI archive directly from the packaging job. After both CI and macOS verification pass, the tag workflow extracts the tagged changelog section and creates the GitHub draft with the verified artifacts.

GitHub PR and branch-push workflows use the shared `setup-tools` composite action for Terrabuild installation and workspace authentication, then call a shared workflow with a build job, seven parallel test shards, and a result join. The shared workflow holds a concurrency lock keyed by source repository and branch, with in-progress cancellation enabled, so a new push or PR run cancels the active run for the same branch while shards remain parallel. Shards directly select real test projects and targets with Terrabuild `--restore`, which materializes cached reports without dummy executing consumers or unnecessary build prerequisites. Core uses two explicit selections to isolate the special managed FFI target; the web shard selects only the JavaScript package tests. The standalone [VS Code extension repository](https://github.com/FScriptLang/vscode-extension) owns client/grammar tests, VSIX packaging, and marketplace publication; the independent [LanguageServer repository](https://github.com/FScriptLang/LanguageServer) owns server tests and publication, while CLI/DAP tests remain here. The two Native AOT teapot variants use independent test targets and cache entries. CLI and FFI test targets directly consume referenced builds to restore the CLI on fresh runners. Website builds and tests run independently in [FScriptLang/FScriptLang.github.io](https://github.com/FScriptLang/FScriptLang.github.io). Release workflow regression tests use their own pinned npm dependencies under `.github/scripts`, installed explicitly before running those checks. Local `make test` uses the same cached test graph as `make tb-test`. Runs without cache credentials use local caching. The local `reports` target retains its existing behavior. GitHub uses explicit selected-output restoration for cached TRX and JUnit files, saves per-selection diagnostics, and runs every selection while preserving any failure status. Each selection declares its required report paths; CI clears stale copies and checks execution counters after producing or restoring those reports. Missing reports or reports with no executed tests fail the shard. CI integration and shard-coverage regressions run on demand when changing the build setup. An on-demand Docker regression is available to validate cached binaries and an empty NuGet package cache when changing build or toolchain behavior. The join retains shard report paths and fails unless the build and every shard succeed. The build and all shards pass the same repository/run-ID/run-attempt group to Terrabuild, so Insights correlates each workflow attempt as one build group and keeps reruns separate. The shared wrapper also adds `--retry` whenever `GITHUB_RUN_ATTEMPT` is greater than one, so rerun build jobs and test shards execute failed cache entries again even when workflow flags override Make defaults; existing explicit retry flags are preserved without duplication. CI logging flags also retain Make’s default `--retry` when no explicit cache flags are supplied. A shared `collect-build-results` action uploads test files and Terrabuild diagnostics and publishes .NET and Node test summaries even after failures.

The root `WORKSPACE` and project-local `PROJECT` files define the Terrabuild build/test graph. Build targets use partitioned native batching: compatible dependency-connected .NET projects share a generated solution and one MSBuild invocation. Tests remain unbatched to preserve per-project TRX paths and shard selection. .NET builds use container-hosted `@dotnet`, JavaScript builds use container-hosted `@npm`, and repository checks use a container-hosted FScript extension. Build-tool versions live in `WORKSPACE` under `locals.versions`. A toolchain phase passes the SDK and Node versions to Docker to create the local image with Clang and zlib headers. The native `@docker build` extension handles image hashing and CI publishing under the `~external` artifact policy. Images use `ghcr.io/fscriptlang/fscript/<project>`, and extension containers consume `ghcr.io/fscriptlang/fscript/toolchain:<Terrabuild hash>`. The toolchain includes `WORKSPACE` as a source input so SDK and Node changes invalidate the image. GitHub Actions reads the same version literals through the shared `workspace-versions` action before installing tools. The Docker extension runs on the host during the toolchain phase. GitHub build jobs publish toolchain images to GHCR, and test shards reuse the external-artifact cache and pull images with read-only package access. Explicit Linux platform settings keep ARM64 and AMD64 build/test artifacts in different cache identities.

Build outputs and test reports are declared per target. Tests depend on their build outputs, explicitly restore NuGet packages on execution, and then use `--no-build --no-restore` with a named TRX logger; build actions use normal SDK project-reference handling to recreate transitive compiler inputs not materialized by a cached direct dependency. The independent SDK check copies current source to a temporary directory before publishing different product versions, avoiding changes to outputs used by concurrent tests. Native AOT integration tests remain part of the normal graph. Graph execution and local cache reuse need no Insights account; shared caching is configured separately. Terrabuild 0.207.0 automatically batches remote-cache authorization and prefetches summary metadata; its nested `cache-prefetch` phase and offline `compare` command help analyze cache costs and changes across saved CI reports. See [Terrabuild workflow](../guides/terrabuild.md).

## Process execution

Runtime supplies Process functions and data types in its default registration.
`Process.exec` requires Native; immutable `Process.defaults`, ProcessOptions, and
ProcessResult require no grants. No external provider import is needed.

Helpers under Runtime's Processes folder implement cancellable process I/O,
SDK signatures, and typed CLR companions. `ProcessExterns` adapts the internal
SDK functions through ExtensionBridge using SDK 3 `ExposeAsync`. The host calls
the I/O factory inline and tracks its platform task without queuing a worker or
blocking on completion. Script task operations retain Threading checks.
The ordinary compiled-provider registry binds the CLR companions; no process
intrinsic is added. See [process execution](./process-execution.md).

## Nested script execution

Runtime's `StandardLibrary` builds ordinary default registrations; the public Registry composes the FScript library through recursive registration factories. Helpers under `Runtime/Scripts` parse and infer source with Language APIs directly, avoiding a ScriptHost/Registry dependency cycle. Every child is interpreted, including calls from compiled programs through CompiledFScript's CLR FFI companions. No new projects, compiler catalog entries, or LIR operations are involved.

Internal FileSystemPolicy values preserve original ancestor HostContexts. Public filesystem factory APIs wrap a root policy; child registrations use policy-aware implementations for reads/writes, metadata, and enumeration pruning. HostContext's public layout is unchanged. Language invocation metadata exposes active grants and an asynchronous FFI bridge without changing native or SDK context records. The generic evaluator cancellation token reaches expression checks, task workers, delays, and descendant script operations and exposed asynchronous I/O. Dedicated child evaluation threads allow synchronous interpreter entry points to await nested work while tracked task drivers remain asynchronous. Execution scopes carry depth and inherited cancellation; only string results leave child state. Matching Scripts test folders cover interpreted and compiled entry points.

## Project test runner

The CLI registers the test API in the interpreter's extension registration for each test file. Initialization captures the named closures, any inputs supplied by `Test.each`, and the evaluator's type definitions. The runner invokes each selected case with its own evaluator invocation and the project's permission policy. The assertions use the interpreter's value equality. On failure, the CLI reads the call span from the evaluator's host invocation metadata and raises a located evaluation error.

With `--profile`, the CLI records elapsed time around file initialization and case invocation, including exceptions. The timing data lives in the runner.

Runtime shares test registration and assertions between the CLI and debugger. The debugger evaluates the original test file and calls the selected closure inside the existing debug session. The language server uses the same signatures for test-file inference, with executable handlers disabled.

The repository's `.build/workflow.fss` is a build bootstrap script consumed by the latest stable Terrabuild release, selected with `latest` in `WORKSPACE`, rather than by the FScript source being built. CI installs that latest stable release; local builds use the latest stable executable on `PATH`. Do not pin Terrabuild to a numbered release. The bootstrap uses export attributes with static cache metadata and must remain compatible with the latest release. Direct `dotnet build FScript.sln -c Release` and `dotnet test FScript.sln -c Release` remain available to bootstrap the language packages.

## Evaluator scopes

The AST evaluator keeps short-lived parameters, loop variables and local bindings in
immutable frames above the global map. Lookup starts at the innermost frame. Closures
capture a persistent map snapshot, so a later call or loop iteration cannot change
an escaped value. Recursive groups share a reference to their completed map. Debugger
observations and public program state retain the existing map representation.

## Inference environments

Each immutable inference environment indexes the subset of schemes that may
contain unbound type variables. Rebinding and substitution update the index
together with the full name map, including when a closed scheme shadows an
open one. Generalization only scans this subset. Opaque effect substitution
remains independent because live effects can outlast a scheme substitution.
