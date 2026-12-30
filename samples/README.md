# Run the FScript samples

Run these commands from the repository root with a matching CLI. For a development checkout follow the [source setup](../docs/guides/getting-started-tutorial.md#build-from-source) and substitute `dotnet run --project src/FScript --` for `fscript`. The interpreter checks the script and prints the final value. Use `--no-result` to see only explicit output.

## Start here

1. **Pass arguments.** Run `fscript samples/add.fss -- 20 22`. The CLI passes the two strings in `Env.Arguments` and the script parses them to produce `42`. Try a word instead of a number to see a failure.
2. **Call a function.** Run `fscript --no-result samples/hello.fss -- Ada`. The first list element supplies the name. Omitting it selects `"Unknown"`.
3. **Transform collections.** Run `fscript --no-result samples/patterns-and-collections.fss`. The even numbers double to `[4;8;12]` and sum to `24`. The last line shows only key `"a"` after removing `"b"`.
4. **Process a batch.** Run [batch pricing](batch-pricing.fss). `List.choose` keeps the positive seat counts, `List.map` prices each order, and `List.fold` adds the prices. Expect `([12;3;10], [228;87;190], 505)`.

## Compare execution modes

```sh
fscript --no-config --no-default-externs samples/batch-pricing.fss
fscript compile samples/batch-pricing.fss --target dotnet --output out/pricing
dotnet out/pricing/batch-pricing.dll
```

Both runs should produce the same tuple. The first uses only core functions. The second runs the [compiled assembly](../docs/guides/compile-to-dotnet.md). See [optimization behavior](../docs/guides/compiler-optimizations.md) for what the compiler can do with a known list callback.

## Explore by topic

- **Named and optional arguments.** Run `fscript samples/named-arguments.fss` to [compare defaults, partial application, named arguments and pipelines](named-arguments.fss).
- **Mutually recursive types.** Run `fscript samples/mutual-types.fss` to [evaluate a tree of nested function calls](mutual-types.fss). The expression `sum(product(6, 7), 1)` returns `43`.
- **Nested record updates.** Run `fscript samples/nested-records.fss` to [change two address fields](nested-records.fss). The original city stays `"Lyon"` and the copy contains `"Paris"`.
- **Nested collections.** Run `fscript --permissions Native samples/dotnet/nested-collections.fss` to [chunk and flatten lists and read a dictionary of lists](dotnet/nested-collections.fss).
- **Flag patterns.** Run `fscript --permissions Native samples/dotnet/flag-patterns.fss` to [compare an exact flag pattern with a subset guard](dotnet/flag-patterns.fss).
- **Direct .NET calls.** Run `fscript --permissions Native samples/dotnet/main.fss` to [try callbacks, object updates, output parameters and flags](dotnet/main.fss). Only grant `Native` to trusted scripts. The result ends with `"GET"` and `"blue"`. The sample calls [`Dispose()`](../docs/specs/direct-dotnet-interop.md#disposable-objects) to dispose a request without sending it.
- **Direct .NET graphics.** [Render a spinning Utah teapot](dotnet/teapot/README.md) with Raylib-cs from NuGet. Run `fscript --permissions Native samples/dotnet/teapot/main.fss` or append `-- --headless` for a display-free check.
- **Generic types and indexers.** Run `fscript --permissions Native samples/dotnet/generic-types.fss` to [sort with a comparer and index a JSON array](dotnet/generic-types.fss). Expect `("scores", 3, 42, Some 1)`. The JSON getter returns a value directly, while the list lookup returns an option.
- **NuGet indexers.** Run `fscript --permissions Native samples/nuget/indexer.fss` to [look up a time zone](nuget/indexer.fss) using the NodaTime library declared in [fscript.toml](nuget/fscript.toml). Expect `"Europe/Paris"`.
- **Layout and types.** Compare [compact literals](layout-styles.fss), [bounded integers](bounded-integers.fss), [generics](generics.fss) and [union types](types-showcase.fss).
- **Patterns.** Try [map extraction](map-matching.fss), [tree traversal](tree.fss) and [mutual recursion](mutual-recursion.fss).
- **Files.** Run [imports and exports](imports-and-exports.fss) and follow its alias to [common helpers](includes/common.fss).
- **Concurrency.** Start with [task combinators](task-combinators.fss), then [mailboxes](mailbox.fss) and [task-sharing diagnostics](task-sharing/README.md).
- **Integration.** [The graphics walkthrough](ffi/README.md) includes a headless mode. The [process sample](process/main.fss) starts a child process. The [HTTP sample](http/main.fss) contacts a public service and needs network access.

## Permissions

The CLI reads `fscript.toml` next to the entry file. The [top-level samples](fscript.toml) grant `IO` and `Threading`. A nested sample can have its own manifest. Review it before running a provider, process or network example. To try a core-only example in isolation, pass `--no-config`. For console output outside this folder, grant `--permissions IO` explicitly. These interpreter permissions do not sandbox compiled executables.
