# Editor and language-server publication

[FScriptLang/LanguageServer](https://github.com/FScriptLang/LanguageServer)
owns the language-server implementation, its CSharpInterop analysis library,
server tests, LSP specifications, and portable GitHub Release assets. It consumes
released Language and Runtime NuGet packages. Its release version is independent
of both the language and the VS Code extension. See its
[architecture](https://github.com/FScriptLang/LanguageServer/blob/main/docs/architecture/README.md)
and [distribution specification](https://github.com/FScriptLang/LanguageServer/blob/main/docs/specs/language-server-distribution.md).

[FScriptLang/vscode-extension](https://github.com/FScriptLang/vscode-extension)
owns the VS Code client, grammar, editor smoke test, VSIX, and marketplaces. The
identity remains MagnusOpera.fscript. Its VSIX declares a minimum LSP version,
without an upper bound, and downloads verified releases from LanguageServer.
Server updates do not require an extension release unless client behavior must
change. Cached servers are isolated by source repository, and the selected
server declares its required .NET runtime. Custom server paths remain available
for local development.

FScript owns Language, Runtime, compiler, CLI, debugger, and language changelog.
Its tag workflow no longer builds or publishes the server. Existing server
assets on historical FScript releases remain immutable for older clients. New
LSP releases package exact, matching Language/Runtime NuGet versions and preserve
their assembly identities; only server-owned assemblies use the LSP version.

When a language change needs editor support, publish the language packages,
then an LSP release adopting them. Update the extension only when its client
needs changes or a higher minimum server version. CLI installation and selection
remain separate for script execution, tests, REPL, and debugging. LSP updates do
not replace or upgrade the user's CLI. Website deployment remains independent
and follows public npm availability for language releases.

The server repository uses credential-free build/test CI and a restricted
GitHub Release publication job. Native CLI signing/notarization and NuGet/npm/
Homebrew distribution remain here; VSIX and marketplace publication remain in
the extension repository. No cross-repository publishing credentials are needed.
