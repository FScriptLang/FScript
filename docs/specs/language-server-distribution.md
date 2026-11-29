# Language-server distribution

Language-server source, tests, portable release assets, and this distribution
contract moved to
[FScriptLang/LanguageServer](https://github.com/FScriptLang/LanguageServer/blob/main/docs/specs/language-server-distribution.md).

Future FScript releases publish the language, runtime, CLI, and debugger;
they no longer build or publish LSP assets. Historical FScript release assets
remain available for older extensions. Server, extension, and FScript versions
are independent. The LSP consumes released Language and Runtime NuGet packages
without changing their assembly versions.
