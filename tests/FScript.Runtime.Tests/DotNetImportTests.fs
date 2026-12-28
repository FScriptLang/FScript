namespace FScript.Runtime.Tests

open System
open System.IO
open NUnit.Framework
open FScript.Language
open FScript.Runtime

[<TestFixture>]
type DotNetImportTests() =
    let trusted = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
    let run source = (ScriptHost.loadSourceWithDotNetImports trusted source).LastValue |> Pretty.valueToString
    let prelude = "import dotnet::System as Bcl\n"

    [<Test>]
    member _.``A complete call wins over longer partial overloads`` () =
        let result = run (prelude + """Bcl.String.Concat "a" "b" """)
        Assert.That(result, Is.EqualTo("\"ab\""))

    [<Test>]
    member _.``An enabled host resolves overloaded methods independently without exposing other namespaces`` () =
        let result = run (prelude + """let words = ["red"; "blue"]
let n = 0 - 42
let text = Bcl.String.Join ", " words
let args: string list = Bcl.Environment.GetCommandLineArgs()
(Bcl.Math.Abs n, Bcl.Math.Abs (0.0 - 0.5), text, List.length args > 0)""")
        Assert.That(result, Is.EqualTo("""(42, 0.5, "red, blue", true)"""))

    [<Test>]
    member _.``Array projection copies inputs and supports empty lists and higher order methods`` () =
        let result = run (prelude + """let join = Bcl.String.Join "-"
let lines = [join []; join ["a"; "b"]]
lines |> List.map Bcl.String.IsNullOrEmpty""")
        Assert.That(result, Is.EqualTo("[true;false]"))

    [<Test>]
    member _.``Ordinary hosts require opt-in even when trusted and Native is checked again on invocation`` () =
        let source = prelude + "Bcl.Math.Abs (-42)"
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithRegistration trusted source |> ignore)) |> ignore
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithDotNetImports HostInterop.empty source |> ignore)) |> ignore
        let prepared = DotNetImports.prepareSource trusted [] source
        let fn = prepared.Bindings.Head.Function
        Assert.Throws<EvalException>(Action(fun () -> Eval.invokeValue Map.empty (VExternal(fn, [])) [VInt 42L] |> ignore)) |> ignore

    [<TestCase("Bcl.Math.Abs", "Ambiguous")>]
    [<TestCase("Bcl.Int32.TryParse \"42\"", "signature")>]
    [<TestCase("Bcl.Unknown.Method()", "type")>]
    [<TestCase("Bcl.Environment.Missing()", "static method")>]
    [<TestCase("Bcl.Math.Abs true", "overload")>]
    member _.``Unsupported calls report the use site`` (body: string, reason: string) =
        try
            run (prelude + body) |> ignore
            Assert.Fail("Expected a diagnostic")
        with TypeException error ->
            Assert.That(error.Span.Start.Line, Is.EqualTo(2))
            Assert.That(error.Message, Does.Contain(reason))

    [<Test>]
    member _.``Dotnet aliases are scoped to one file and cannot bypass file resolution`` () =
        let directory = Directory.CreateTempSubdirectory()
        try
            let child = Path.Combine(directory.FullName, "child.fss")
            let entry = Path.Combine(directory.FullName, "entry.fss")
            File.WriteAllText(child, prelude + "let x = Bcl.Math.Abs (-12)")
            let source = "import \"child.fss\" as Child\n"
            File.WriteAllText(entry, source + "Child.x")
            let result = ScriptHost.loadFileWithDotNetImports trusted entry
            Assert.That(Pretty.valueToString result.LastValue, Is.EqualTo("12"))
            File.WriteAllText(entry, source + "Bcl.Math.Abs Child.x")
            Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadFileWithDotNetImports trusted entry |> ignore)) |> ignore
            Assert.Throws<ParseException>(Action(fun () -> run (source + "Child.x") |> ignore)) |> ignore
            Assert.Throws<ParseException>(Action(fun () -> run (prelude + "import \"child.fss\" as Bcl\n1") |> ignore)) |> ignore
            Assert.Throws<ParseException>(Action(fun () -> run ("let x = 1\n" + prelude + "x") |> ignore)) |> ignore
        finally directory.Delete(true)

    [<Test>]
    member _.``Null and thrown results fail at the call without reflection wrappers`` () =
        for body in ["Bcl.Environment.GetEnvironmentVariable \"FSCRIPT_MISSING_" + Guid.NewGuid().ToString("N") + "\""; "Bcl.Int64.Parse \"bad\""] do
            try
                run (prelude + body) |> ignore
                Assert.Fail("Expected call failure")
            with EvalException error ->
                Assert.That(error.Span.Start.Line, Is.EqualTo(2))
                Assert.That(error.Message, Does.Contain("System."))
