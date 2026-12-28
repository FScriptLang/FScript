# FScript REPL Architecture

## Purpose
This document describes how interactive REPL mode works in the `FScript` CLI host.

## Entry selection

The CLI chooses mode in `src/FScript/Program.fs`:

1. If a script path is provided, run file mode.
2. If stdin is redirected, run stdin mode.
3. Otherwise, run REPL mode.

This keeps pipelines (`cat file | fscript`) deterministic and prevents accidental REPL startup in redirected environments.

## Core loop

REPL mode is implemented in `runRepl` with these mutable state values:

- `session`: retained inference bindings, runtime environment, and top-level declarations.
- `pendingLines`: current buffered input.
- `pendingBlankLines`: blank-line counter while pending.
- `running`: loop flag.

Prompt behavior:

- `> ` when `pendingLines` is empty.
- `. ` when collecting a multiline input.

## Execution pipeline

When input is submitted, REPL runs the same language pipeline as non-interactive execution:

1. Parse pending source into AST statements.
2. Type-infer the submitted statements against retained binding schemes.
3. Evaluate the submitted statements against the retained runtime environment.
4. Read `LastValue` from the resulting session state.
5. Print result for expression submissions.

The CLI creates one `ClrInteractive` session from the loaded environment.
Before the first direct import it delegates to `Interactive`. The initial submission uses the whole-program pipeline. Later submissions are incremental. A submission containing a type declaration falls back to whole-program inference and evaluation because a new type can change how earlier record shapes resolve.

After a direct import, `DotNetImports.prepareInteractive` resolves retained
aliases and source declarations together with the new input. Inference sees
the complete declaration history for overloads, named arguments and types.
`Eval.resumeWithBindings` links constructors and resolved calls against the
previous live environment. Only the new typed suffix runs. Closures retain
their call sites and transient bindings are removed from the session. A failure
leaves the previous session selected. Effects on live objects can persist.

## Retention model

After successful execution:

- Non-expression statements from current input are retained by the interactive session.
- Expression statements are not retained.

Result:

- Definitions (`let`, types) persist across turns.
- Standalone expressions do not accumulate as top-level program entries.

## Multiline semantics

At an empty prompt, `#begin` starts a single submission. The REPL buffers
all lines including blanks until a line containing only `#end` or EOF. The
entire block then goes through parsing, resolution and evaluation once.
These delimiters belong to the CLI and are absent from script syntax.
Automatic VS Code sessions use blocks for multiline input with direct imports.

Outside a block the REPL attempts execution after each entered line.

- If parse is incomplete, it keeps collecting lines.
- While there is pending input, double-Enter triggers forced submission (second blank line).
- On EOF (`Ctrl+D`) with pending input, REPL tries one final submission before exit.

## Output semantics

- Non-function results are printed via `Pretty.valueToString`.
- Function results are formatted as typed signatures by combining inferred type info with closure parameter names when available.

This improves usability versus printing raw closure internals.

## Error handling

REPL catches and reports language-layer exceptions:

- `ParseException`
- `TypeException`
- `EvalException`

Behavior:

- Incomplete parse during line-by-line typing is treated as "still pending".
- Forced submissions that still fail parse print a parse error.
- Type/eval errors print diagnostics and reset pending input.

## Signals and termination

- `Ctrl+C`: cancels and exits process (`Environment.Exit(0)`).
- `Ctrl+D`: exits REPL loop (after trying to run pending input, if any).

## Runtime context

REPL builds `HostContext` with the resolved root directory (`-r/--root` or default current directory) and loads externs from `Registry.all`, matching normal CLI execution behavior.

## Extension declarations

An ordinary external signature cannot reconstruct a receiver declaration.
Sessions containing extensions infer the retained declarations and new input
together to preserve member visibility and stable implementation identities.
For a submission without new types the evaluator runs only the new suffix
against the previous state. A failed submission leaves the previous session intact.
