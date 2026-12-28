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
    member _.``Conversion errors and exceptions fail at the call without reflection wrappers`` () =
        for body in ["Bcl.Convert.ToBase64String [256]"; "Bcl.Convert.ToBase64String [-1]"; "Bcl.UInt64.Parse \"18446744073709551615\""; "Bcl.Int64.Parse \"bad\""] do
            try
                run (prelude + body) |> ignore
                Assert.Fail("Expected call failure")
            with EvalException error ->
                Assert.That(error.Span.Start.Line, Is.EqualTo(2))
                Assert.That(error.Message, Does.Contain("System."))

    [<Test>]
    member _.``Numeric and nullable collection conversions compose`` () =
        let result = run (prelude + """import dotnet::System.Linq as Linq
let numbers = Linq.Enumerable.Range 1 4
let encoded = Bcl.Convert.ToBase64String numbers
let decoded = Bcl.Convert.FromBase64String encoded
let largest = Linq.Enumerable.Max [Some 3; None; Some 7]
let plain = Linq.Enumerable.Max numbers
(decoded, encoded, largest, plain, Bcl.MathF.Sqrt 16.0)""")
        Assert.That(result, Is.EqualTo("""([1;2;3;4], "AQIDBA==", Some 7, 4, 4)"""))

    [<Test>]
    member _.``Nullable references are directional and preserve conditional contracts`` () =
        let result = run (prelude + """import dotnet::System.IO as IO
let file: string = IO.Path.GetFileName "src/file.txt"
let missing: string option = IO.Path.GetFileName None
let name = IO.Path.GetFileName (Some "src/file.txt")
let text = Bcl.String.Join None [Some "a"; None; Some "b"]
(file, missing, name, text)""")
        Assert.That(result, Is.EqualTo("""("file.txt", None, Some "file.txt", "ab")"""))
        let key = "FSCRIPT_MISSING_" + Guid.NewGuid().ToString("N")
        Assert.That(run (prelude + $"Bcl.Environment.GetEnvironmentVariable \"{key}\""), Is.EqualTo("None"))

    [<Test>]
    member _.``Exact integer width and arrays win while signed and unsigned ties are errors`` () =
        let methodFor body = (DotNetImports.prepareSource trusted [] (prelude + body)).Bindings.Head.Method
        let parameters body = (methodFor body).GetParameters() |> Array.map _.ParameterType
        Assert.That(parameters "Bcl.Math.Abs 1", Is.EqualTo([|typeof<int64> |]))
        Assert.That(parameters "Bcl.String.Join None [Some \"a\"]", Is.EqualTo([|typeof<string>; typeof<string[]> |]))
        try
            methodFor "Bcl.Math.BigMul 1 2" |> ignore
            Assert.Fail("Expected an ambiguous call")
        with TypeException error ->
            Assert.That(error.Message, Does.Contain("Ambiguous").And.Contain("Int32").And.Contain("UInt32"))

    [<Test>]
    member _.``Generic list arguments are fresh mutable copies of immutable values`` () =
        let source = VList [VInt 42L]
        for target in [ typeof<Collections.Generic.List<int>>; typeof<Collections.Generic.IList<int>>
                        typeof<Collections.Generic.IReadOnlyList<int>>; typeof<Collections.Generic.ICollection<int>>
                        typeof<Collections.Generic.IReadOnlyCollection<int>>; typeof<Collections.Generic.IEnumerable<int>> ] do
            let copy = DotNetImports.argument target source |> nonNull
            Assert.That(target.IsInstanceOfType(copy), Is.True)
            let snapshot = DotNetImports.decode (TList TInt) copy
            (copy :?> Collections.Generic.IList<int>)[0] <- 0
            Assert.That(Pretty.valueToString snapshot, Is.EqualTo("[42]"))
            Assert.That(Pretty.valueToString source, Is.EqualTo("[42]"))

    [<Test>]
    member _.``Enumeration runs once and disposes even on an unexpected null element`` () =
        let mutable starts, finishes = 0, 0
        let items : seq<string | null> = seq {
            starts <- starts + 1
            try
                yield "first"
                yield null
            finally finishes <- finishes + 1 }
        let snapshot = DotNetImports.decode (TList(TOption TString)) items
        Assert.That(Pretty.valueToString snapshot, Is.EqualTo("""[Some "first";None]"""))
        Assert.That((starts,finishes), Is.EqualTo((1,1)))
        Assert.Throws<InvalidOperationException>(Action(fun () -> DotNetImports.decode (TList TString) items |> ignore)) |> ignore
        Assert.That((starts,finishes), Is.EqualTo((2,2)))
        Assert.That(Pretty.valueToString (DotNetImports.decode (TOption(TList TString)) null), Is.EqualTo("None"))

    [<Test>]
    member _.``Single conversion rounds and rejects finite overflow`` () =
        let convert n = DotNetImports.argument typeof<single> (VFloat n) |> unbox<single>
        Assert.That(convert 0.1, Is.EqualTo(0.1f))
        Assert.That(convert infinity, Is.EqualTo(Single.PositiveInfinity))
        Assert.That(Single.IsNaN(convert nan), Is.True)
        Assert.Throws<OverflowException>(Action(fun () -> convert Double.MaxValue |> ignore)) |> ignore
