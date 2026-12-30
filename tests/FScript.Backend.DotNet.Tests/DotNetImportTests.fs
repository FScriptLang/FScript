namespace FScript.Backend.DotNet.Tests

open System
open System.IO
open FScript.Language
open FScript.Compiler
open FScript.Runtime
open NUnit.Framework

[<TestFixture>]
type DotNetImportTests() =
    let unwrap = function Ok value -> value | Error errors -> failwithf "%A" errors
    let prepareWith registration source =
        let prepared = DotNetImports.prepareSource registration [] source
        let compiled = Compiler.compileWithRegistration prepared.Registration { Program = prepared.Program; Externs = [] } |> unwrap
        let methods = prepared.Bindings |> List.map (fun b -> b.Function.Name, b.Method)
        let program = ClrBindings.bindDotNetImports prepared.NativeTypes methods compiled.Lir
        prepared, IrArtifact.deserialize (IrArtifact.serialize program) |> unwrap

    let prepare = prepareWith (HostInterop.withPermissions HostPermissions.Native HostInterop.empty)
    let permissions = HostPermissions.Native ||| HostPermissions.Threading
    let prepareAsync = prepareWith (HostInterop.ofExternsWithPermissions permissions TaskFunctions.all)
    let executeLir grants (prepared: DotNetImports.Prepared) program =
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        LirInterpreter.executeWithDotNetImports { ScriptName = None; Arguments = [] } grants bindings program

    [<Test>]
    member _.``Closed generic types and indexers survive LIR serialization and compilation``() =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Collections.Generic as Generic
import dotnet::System.Linq as Linq
import dotnet::System.Text.Json as Json

let label: Bcl.Lazy<string> = Bcl.Lazy<string> "scores"
let comparer = Generic.Comparer<int>.Default
let sorted = Linq.Enumerable.OrderBy [3;1;2] (fun n -> n) comparer
let pair = Bcl.Tuple<string,int> label.Value (List.length sorted)

let document = Json.JsonDocument.Parse "[41,42]"
let score = document.RootElement[1].GetInt32()
document.Dispose()
(pair.Item1, pair.Item2, score, sorted[0])
"""
        let expected = """("scores", 3, 42, Some 1)"""
        let result = executeLir HostPermissions.Native prepared program |> unwrap
        Assert.That(result.Value, Is.EqualTo(VTuple [VString "scores"; VInt 3L; VInt 42L; VOption(Some(VInt 1L))]))
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Nested snapshots survive serialization callbacks and compiled dictionary lookups``() =
        let prepared,program = prepare """import dotnet::System.Linq as Linq
import dotnet::System.Collections.Generic as Generic
let chunks = Linq.Enumerable.Chunk [3; 1; 2] 2
let rows = Linq.Enumerable.Reverse chunks
let table = Generic.Dictionary<string,int list> { ["z"] = [3]; ["a"] = [1;2] }
let selected = Generic.CollectionExtensions.GetValueOrDefault table "a" []
let tables = Linq.Enumerable.Repeat table 2
let deep = Linq.Enumerable.Select rows (fun row -> List.length row)
let flat = Linq.Enumerable.SelectMany rows (fun row -> row)
let nested = Generic.Dictionary<string,int list map> { ["outer"] = table }
let picked = Generic.CollectionExtensions.GetValueOrDefault nested "outer" table
let nullable = Linq.Enumerable.Reverse [[Some 1; None];[]]
let found = Linq.Enumerable.FirstOrDefault rows
[chunks = [[3;1];[2]]; rows = [[2];[3;1]]; selected = [1;2]; List.length tables = 2;
 deep = [1;2]; flat = [2;3;1]; Map.keys picked = ["a";"z"]; nullable = [[];[Some 1;None]]; found = Some [2]]"""
        let expected = "[" + String.concat ";" (List.replicate 9 "true") + "]"
        let result = executeLir HostPermissions.Native prepared program |> unwrap
        Assert.That(result.Value, Is.EqualTo(VList(List.replicate 9 (VBool true))))
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Nested updates copy CLR structs stored in FScript records``() =
        let prepared,program = prepare """import dotnet::System.Drawing as Drawing
type Shape = { Location: Drawing.Point; Label: string }
let shape: Shape = { Location = Drawing.Point 4 5; Label = "left" }
let moved = { shape with Location.X = 7; Location.Y = 10 }
(shape.Location.X, moved.Location.X, moved.Location.Y)
"""
        let expected = "(4, 7, 10)"
        match (executeLir HostPermissions.Native prepared program |> unwrap).Value with
        | VTuple values -> Assert.That(values, Is.EqualTo([VInt 4L; VInt 7L; VInt 10L]))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let result = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|result|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Async projections compose with task operations after serialization and compilation``() =
        let prepared,program = prepareAsync """import dotnet::System.IO as IO
import dotnet::System.Net.Http as Http
import dotnet::System.Threading.Tasks as Tasks
let content = Http.StringContent "hello"
let reader = IO.StringReader ""
let stream = IO.MemoryStream()
let flushed = stream.FlushAsync() |> Task.await
let eof = reader.ReadLineAsync() |> Task.await
let text = content.ReadAsStringAsync() |> Task.continueWith String.length
let bytes = content.ReadAsByteArrayAsync() |> Task.await
let results = Task.awaitAll [text; Tasks.Task.FromResult 42]
stream.Dispose()
reader.Dispose()
content.Dispose()
[flushed = (); eof = None; results = [5;42]; bytes = [104;101;108;108;111]]
"""
        Assert.That((executeLir HostPermissions.Native prepared program).IsError,Is.True)
        match (executeLir permissions prepared program |> unwrap).Value with
        | VList values -> Assert.That(values, Is.EqualTo(List.replicate 4 (VBool true)))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "[true;true;true;true]"
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let result = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|result|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Pending HTTP imports allow cancellation before await and report one failure``() =
        // No response is sent. CancelPendingRequests must run while the call is pending.
        use listener = new Net.Sockets.TcpListener(Net.IPAddress.Loopback,0)
        listener.Start()
        let port = (listener.LocalEndpoint :?> Net.IPEndPoint).Port
        let source = $"""import dotnet::System.Net.Http as Net
import dotnet::System as Bcl
let handler = {{ Net.HttpClientHandler() with UseProxy = false }}
let client = {{ Net.HttpClient handler with Timeout = Bcl.TimeSpan.FromSeconds 5.0 }}
let pending = client.GetStringAsync "http://127.0.0.1:{port}/"
client.CancelPendingRequests()
let result = Task.await pending
client.Dispose()
result"""
        let prepared,program = prepareAsync source
        match executeLir permissions prepared program with
        | Error error -> Assert.That(error.Message, Does.Contain("GetStringAsync").And.Not.Contain("Timeout"))
        | Ok _ -> Assert.Fail("LIR lost the cancellation")
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.InnerException, Is.InstanceOf<OperationCanceledException>())

    [<Test>]
    member _.``Executable LIR keeps foreground errors alongside unobserved import failures``() =
        let name = "missing-" + Guid.NewGuid().ToString("N")
        let prepared,program = prepareAsync $"import dotnet::System.IO as IO\nlet pending = IO.File.ReadAllTextAsync \"{name}\"\nif true then raise \"foreground failure\" else 42"
        match executeLir permissions prepared program with
        | Error error -> Assert.That(error.Message, Does.Contain("foreground failure").And.Contain(name))
        | Ok _ -> Assert.Fail("Expected both failures")

    [<TestCase("Task.await pending")>]
    [<TestCase("42")>]
    member _.``Async failures propagate even when the task is discarded``(finish:string) =
        let name = "missing-" + Guid.NewGuid().ToString("N")
        let prepared,program = prepareAsync $"import dotnet::System.IO as IO\nlet pending = IO.File.ReadAllTextAsync \"{name}\"\n{finish}"
        match executeLir permissions prepared program with
        | Error error -> Assert.That(error.Message, Does.Contain(name))
        | Ok _ -> Assert.Fail("LIR lost an async failure")
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException().Message, Does.Contain(name))

    [<Test>]
    member _.``Dictionary lookups share storage only for compatible reads and writes stay isolated`` () =
        let _,program = prepare """import dotnet::System.Collections.Generic as G
let m = { [2] = "two"; [1] = "one" }
let initial = G.CollectionExtensions.GetValueOrDefault m 1
let missing = G.CollectionExtensions.GetValueOrDefault m 3
let fallback = G.CollectionExtensions.GetValueOrDefault m 3 "absent"
let added = G.CollectionExtensions.TryAdd m 3 "three"
let (removed, item) = G.CollectionExtensions.Remove m 1
let opts = { [1] = Some 42; [2] = None }
let opt = G.CollectionExtensions.GetValueOrDefault opts 1
(initial, missing, fallback, added, removed, item, m[1], m[3], Map.count m, opt)"""
        let expected = """(Some "one", None, "absent", true, true, Some "one", Some "one", None, 2, Some 42)"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let result = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|result|]), Is.EqualTo(expected))

    [<Test>]
    member _.``Multiple HTTP resources and collection snapshots agree after serialization and compilation`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Collections.Generic as Generic
import dotnet::System.Net.Http as Http
import dotnet::System.Text.RegularExpressions as Rx
import dotnet::System.Linq as Linq
import dotnet::System.Diagnostics as D
let client = Http.HttpClient()
let request = Http.HttpRequestMessage Http.HttpMethod.Get "https://example.com"
let content = Http.StringContent "hello"
let matches = Rx.Regex.Matches "ab" "."
let values = matches |> List.map (fun m -> m.Value)
let empty = Generic.Dictionary<string,int>()
let nums = Linq.Enumerable.ToDictionary [3;1;2] (fun n -> n) (fun n -> n * 2)
let found = Generic.CollectionExtensions.GetValueOrDefault nums 3 0
let added = Generic.CollectionExtensions.TryAdd nums 4 8
let ro = Generic.CollectionExtensions.AsReadOnly nums
let (ok, removed) = Generic.CollectionExtensions.Remove { [1] = "one" } 2
let env: string option map = (D.ProcessStartInfo "demo").Environment
let legacy: string map = Bcl.Environment.GetEnvironmentVariables()
let nullable = Linq.Enumerable.ToDictionary [1;2] (fun n -> n = 1) (fun n -> if n = 1 then Some "yes" else None)
let results = [Map.count env = Map.count legacy; Map.values nullable = [None;Some "yes"]; request.Method.Method = "GET"; client.Timeout.TotalSeconds > 0.0; values = ["a";"b"];
 Map.count empty = 0; Map.keys nums = [1;2;3]; found = 6; added; Map.count ro = 3; (ok,removed) = (false,None)]
content.Dispose()
request.Dispose()
client.Dispose()
results"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VList values -> Assert.That(values, Is.EqualTo(List.replicate 11 (VBool true)))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "[" + String.concat ";" (List.replicate 11 "true") + "]"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Explicit disposal preserves identity order and results across serialized and compiled targets`` () =
        let prepared,program = prepare """import dotnet::System.IO as IO
import dotnet::System.Text.Json as Json
let write (data: IO.MemoryStream) =
    let stream = data
    let writer = IO.StreamWriter stream
    writer.Write "ok"
    let size = stream.Length
    writer.Dispose()
    size
let read () =
    let doc = Json.JsonDocument.Parse "42"
    let n = doc.RootElement.GetInt32()
    doc.Dispose()
    n
let data = IO.MemoryStream()
let during = write data
let manual = IO.MemoryStream()
let alias = manual
let before = alias.CanRead
manual.Dispose()
let outer = IO.MemoryStream()
let results = [during = 0; data.CanRead = false; data.ToArray() = [111;107]; before;
 alias.CanRead = false; outer.CanRead; read() = 42]
outer.Dispose()
results"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VList values -> Assert.That(values, Is.EqualTo(List.replicate 7 (VBool true)))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "[true;true;true;true;true;true;true]"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Primitive receivers retain their representation and precedence in compiled and serialized calls`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Linq as Linq
let Trim (this text: string) = "extension"
let labels = [" a "] |> List.map (fun s -> s.Trim())
let parts = " a,b ".Split "," (options: Bcl.StringSplitOptions.TrimEntries)
let hex = Linq.Enumerable.Select [42;4294967296] (fun n -> n.ToString "X")
let number = Bcl.Math.Abs (-42)
[labels = ["extension"]; parts = ["a";"b"]; hex = ["2A";"100000000"];
 "abc".ToUpperInvariant().Length = 3; number.ToString "X" = "2A";
 (1.5).CompareTo 1.0 = 1; true.ToString() = "True"]"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VList values -> Assert.That(values, Is.EqualTo(List.replicate 7 (VBool true)))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "[true;true;true;true;true;true;true]"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``A failing deferred callback aborts both LIR and compiled execution`` () =
        let prepared,program = prepare """import dotnet::System.Linq as Linq
Linq.Enumerable.Select [1;2] (fun n -> 10 / (2 - n))"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program with
        | Error error -> Assert.That(error.Message, Does.Contain("zero").IgnoreCase)
        | Ok _ -> Assert.Fail("Expected a callback failure")
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException(), Is.TypeOf<DivideByZeroException>())

    [<Test>]
    member _.``Synchronous callbacks survive serialization and execute on all managed backends`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Linq as Linq
import dotnet::System.Text.RegularExpressions as Rx
import dotnet::System.Text as Text
let factor = 2
let xs = Linq.Enumerable.Select [1;2] (fun n -> n * factor)
let ys = Linq.Enumerable.Select ["a";"b"] (fun s i -> $"{s}{i}")
let zs = Linq.Enumerable.Where [1;2;3] (fun n -> n > 1)
let sum = Linq.Enumerable.Aggregate xs (fun a b -> a + b)
let ordered = Linq.Enumerable.OrderBy [2;1;3] (fun n -> 0 - n)
let matched = Rx.Regex.Replace "abc" "." (fun m -> $"[{m.Value}]")
let exists = Bcl.Array.Exists xs (fun n -> n = 4)
let buffer = Text.StringBuilder()
let append (value: string) =
    let updated = buffer.Append value
    ()
let visits = Bcl.Array.ForEach ["A";"B"] append
let total = Linq.Enumerable.Aggregate xs 1 (fun a b -> a + b) (fun v -> v * factor)
let nested = Linq.Enumerable.Select xs (fun n -> Linq.Enumerable.Count xs (fun m -> m >= n))
[buffer.ToString() = "AB"; total = 14; nested = [2;1]; xs = [2;4]; ys = ["a0";"b1"]; zs = [2;3]; sum = 6; ordered = [3;2;1]; matched = "[a][b][c]"; exists]"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        let execute permissions = LirInterpreter.executeWithDotNetImports context permissions bindings program
        Assert.That((execute HostPermissions.None).IsError, Is.True)
        match (execute HostPermissions.Native |> unwrap).Value with
        | VList values -> Assert.That(values, Is.EqualTo(List.replicate 10 (VBool true)))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "[true;true;true;true;true;true;true;true;true;true]"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Closed generic imports retain type arguments across LIR and compiled targets`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Linq as Linq
let empty: string list = Linq.Enumerable.Empty()
let missing = Linq.Enumerable.FirstOrDefault empty
let unique = Linq.Enumerable.Distinct [Some 4; None; Some 4]
let values = Linq.Enumerable.Repeat (count: 2) (element: "x")
let random = Bcl.Random 42
let picks = random.GetItems [42] 2
let c = Bcl.HashCode.Combine "a" 123
let d = Bcl.HashCode.Combine (value2: 123) (value1: "a")
let a: int list = Bcl.GC.AllocateArray 2
(missing, unique, values, picks, c = d, a)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        let execute links = LirInterpreter.executeWithDotNetImports context HostPermissions.Native links program
        // Empty has no CLR parameters. Only its serialized type argument
        // distinguishes the two methods when the script scheme is unchanged.
        let wrong = bindings |> List.map (fun (fn,m) ->
            match m with
            | :? Reflection.MethodInfo as method when method.Name = "Empty" ->
                fn, method.GetGenericMethodDefinition().MakeGenericMethod(typeof<int64>) :> Reflection.MethodBase
            | _ -> fn,m)
        Assert.That((execute wrong).IsError, Is.True)
        match (execute bindings |> unwrap).Value with
        | VTuple [VOption None; VList [VOption(Some(VInt 4L)); VOption None]; VList [VString "x"; VString "x"]
                  VList [VInt 42L; VInt 42L]; VBool true; VList [VInt 0L; VInt 0L]] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = """(None, [Some 4;None], ["x";"x"], [42;42], true, [0;0])"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Interface dispatch uses the current principal in every executable backend`` () =
        let prepared,program = prepare """import dotnet::System.Threading as Threading
match Threading.Thread.CurrentPrincipal with
| Some p -> p.IsInRole "reader"
| None -> false"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let previous = Threading.Thread.CurrentPrincipal
        try
            Threading.Thread.CurrentPrincipal <- Security.Principal.GenericPrincipal(Security.Principal.GenericIdentity("Ada"), [|"reader"|])
            let result = LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap
            match result.Value with
            | VBool true -> ()
            | value -> Assert.Fail(sprintf "Unexpected result %A" value)
            Assert.That(Harness.execute program, Is.EqualTo("true"))
            Assert.That((target.GetMethod("Run") |> nonNull).Invoke(null,[||]), Is.EqualTo(true))
        finally
            Threading.Thread.CurrentPrincipal <- previous

    [<Test>]
    member _.``Abstract dispatch and reference arguments survive serialization and direct emission`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Text as Text
import dotnet::System.Globalization as Culture
let bytes = Text.Encoding.UTF8.GetBytes "A"
let provider = Culture.CultureInfo.InvariantCulture
let date = Bcl.DateTime.ParseExact "20261225" "yyyyMMdd" provider
let named = "20261225" |> Bcl.DateTime.ParseExact (provider: provider) (format: "yyyyMMdd")
let viaOption = Bcl.DateTime.ParseExact "20261225" "yyyyMMdd" (Some provider)
let encode (encoding: Text.Encoding) (text: string) = encoding.GetBytes text
let converted = Text.Encoding.Convert (Text.UTF8Encoding()) Text.Encoding.Unicode [65]
(bytes, date.Year, named.Month, viaOption.Day, encode Text.Encoding.UTF8 "Hello", converted)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        let expected = "([65], 2026, 12, 25, [72;101;108;108;111], [65;0])"
        let result = LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap
        match result.Value with
        | VTuple [VList [VInt 65L]; VInt 2026L; VInt 12L; VInt 25L; VList [VInt 72L; VInt 101L; VInt 108L; VInt 108L; VInt 111L]; VList [VInt 65L; VInt 0L]] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``LIR needs both the exact original binding and Native permission`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
let xs = Bcl.Environment.GetCommandLineArgs()
(Bcl.Math.Abs (-42), Bcl.Math.Abs (0.0 - 0.5), Bcl.String.Join ", " ["red"; "blue"], List.length xs > 0)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        let execute permissions links = LirInterpreter.executeWithDotNetImports context permissions links program
        let mismatched = bindings |> List.map (fun (fn,method) -> { fn with Scheme = Forall([],TFun(TUnit,TUnit)) },method)
        Assert.That((execute HostPermissions.Native mismatched).IsError, Is.True)
        Assert.That((execute HostPermissions.Native []).IsError, Is.True)
        Assert.That((execute HostPermissions.None bindings).IsError, Is.True)
        match (execute HostPermissions.Native bindings |> unwrap).Value with
        | VTuple [VInt 42L; VFloat 0.5; VString "red, blue"; VBool true] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        Assert.That(Harness.execute program, Is.EqualTo("""(42, 0.5, "red, blue", true)"""))

    [<TestCase("L.Enumerable.Sum values", 524800L)>]
    [<TestCase("values |> L.Enumerable.Reverse |> L.Enumerable.Count", 1024L)>]
    [<TestCase("values |> L.Enumerable.Reverse |> L.Enumerable.First", 1024L)>]
    [<TestCase("L.Enumerable.Sum (L.Enumerable.Reverse values)", 524800L)>]
    [<TestCase("values |> List.tail |> L.Enumerable.Reverse |> L.Enumerable.Sum", 524799L)>]
    [<TestCase("List.fold (fun acc x -> acc + x) 0 (List.rev values)", 524800L)>]
    [<TestCase("values |> List.tail |> L.Enumerable.Reverse |> List.fold (fun acc x -> acc + x) 0", 524799L)>]
    member _.``Compiled read only list pipelines run without temporary containers`` (body:string, expected:int64) =
        let _,program = prepare ("import dotnet::System.Linq as L\nlet values = [1..1024]\nlet measure (n: int) = n + (" + body + ")\nmeasure")
        let files = Harness.generate Harness.options program
        let assembly = Reflection.Assembly.Load((files |> List.find (fun f -> f.RelativePath.EndsWith(".dll"))).Content)
        let target = assembly.GetType("Generated.Program") |> nonNull
        let run = (target.GetMethod("Run") |> nonNull).Invoke(null,[||]) |> nonNull :?> Func<int64,int64>
        for i in 1L..100L do run.Invoke i |> ignore
        let before = GC.GetAllocatedBytesForCurrentThread()
        let mutable result = 0L
        for i in 1L..100L do result <- run.Invoke i
        let allocated = GC.GetAllocatedBytesForCurrentThread() - before
        Assert.That(result,Is.EqualTo(expected+100L))
        Assert.That(allocated,Is.Zero)

    [<Test>]
    member _.``Reverse pipelines respect slices order and empty inputs in both compiled outputs`` () =
        let _,program = prepare """import dotnet::System.Linq as L
let xs = [9;1;2;3]
let part = List.tail xs
let empty: int list = []
let digits = part |> List.rev |> List.fold (fun acc x -> 10 * acc + x) 0
let wide = L.Enumerable.Sum (L.Enumerable.Reverse [4294967296; -1])
let reversed = L.Enumerable.Reverse part
let any = L.Enumerable.Any (L.Enumerable.Reverse empty)
let last = L.Enumerable.Last (L.Enumerable.Reverse [2.0;1.0])
let count = L.Enumerable.LongCount (L.Enumerable.Reverse [true;false])
(digits, wide, any, last = 2.0, count, L.Enumerable.Sum part, L.Enumerable.Sum (L.Enumerable.Reverse empty), reversed, xs, List.rev part)"""
        let expected = "(321, 4294967295, false, true, 2, 6, 0, [3;2;1], [9;1;2;3], [3;2;1])"
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Reverse sum preserves checked overflow for wide integers`` () =
        let _,program = prepare """import dotnet::System.Linq as L
L.Enumerable.Sum (L.Enumerable.Reverse [9223372036854775807; 1])"""
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException(),Is.TypeOf<OverflowException>())

    [<Test>]
    member _.``Mutating CLR array calls cannot change a list or its tail`` () =
        let _, program = prepare """import dotnet::System as S
import dotnet::System.Linq as L
let xs = [3;2;1]
let tail = List.tail xs
S.Array.Reverse xs
S.Array.Reverse tail
(xs, tail, L.Enumerable.Reverse xs, L.Enumerable.Sum xs)"""
        let expected = "([3;2;1], [2;1], [1;2;3], 6)"
        Assert.That(Harness.execute program,Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|]),Is.EqualTo(expected))

    [<Test>]
    member _.``Array snapshots and method effects survive compilation and optimization`` () =
        let path = Path.GetTempFileName()
        try
            let literal = System.Text.Json.JsonSerializer.Serialize(path)
            let _, program = prepare $"""import dotnet::System.IO as IO
import dotnet::System as Bcl
let path = {literal}
IO.File.WriteAllLines path ["red"; "blue"]
let first = IO.File.ReadLines path
IO.File.WriteAllLines path ["green"]
let second = IO.File.ReadAllLines path
Bcl.String.Join "-" (first @ second)"""
            Assert.That(Harness.execute program, Is.EqualTo("\"red-blue-green\""))
            let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
            let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
            Assert.That(value, Is.EqualTo("red-blue-green"))
        finally File.Delete path

    [<Test>]
    member _.``Compiled nullable references produce options`` () =
        let name = "FSCRIPT_TEST_" + Guid.NewGuid().ToString("N")
        let _, program = prepare $"import dotnet::System as Bcl\nBcl.Environment.GetEnvironmentVariable \"{name}\""
        Assert.That(Harness.execute program, Is.EqualTo("None"))

    [<Test>]
    member _.``Closed collections numeric conversions and options round trip through LIR and compiled code`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Linq as Linq
import dotnet::System.IO as IO
let numbers = Linq.Enumerable.Range 1 4
let bytes = Bcl.Convert.FromBase64String (Bcl.Convert.ToBase64String numbers)
let maximum = Linq.Enumerable.Max [Some 3; None; Some 7]
let name = IO.Path.GetFileName (Some "src/file.txt")
let text = Bcl.String.Join None [Some "a"; None; Some "b"]
(bytes, maximum, name, text, Bcl.MathF.Sqrt 16.0)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [VList [VInt 1L; VInt 2L; VInt 3L; VInt 4L]; VOption(Some(VInt 7L)); VOption(Some(VString "file.txt")); VString "ab"; VFloat 4.0] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = """([1;2;3;4], Some 7, Some "file.txt", "ab", 4)"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<TestCase("Bcl.Convert.ToBase64String [256]")>]
    [<TestCase("Bcl.UInt64.Parse \"18446744073709551615\"")>]
    [<TestCase("Bcl.UInt64.TryParse \"18446744073709551615\"")>]
    member _.``Compiled conversions check both sides of the call`` (body: string) =
        let _, program = prepare ("import dotnet::System as Bcl\n" + body)
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException(), Is.TypeOf<OverflowException>())

    [<Test>]
    member _.``Objects preserve aliasing copy order and captured receivers across all targets`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Drawing as Drawing
import dotnet::System.Diagnostics as Diagnostics
let builder = Bcl.UriBuilder "https://example.com"
let before = builder.Port
let get () = { builder with Port = builder.Port + 1 }
let changed = { get() with Path = "/docs"; Query = builder.Path }
let after = builder.Port
let point = { Drawing.Point() with X = 1; Y = 2 }
let moved = { point with X = 10; Y = point.X }
let make () =
    let ignored = { builder with Port = builder.Port + 1 }
    Bcl.DateTime 2026 12 25
let add = (make()).AddDays
let captured = builder.Port
let dates = [1.0; 2.0] |> List.map add
let days = dates |> List.map (fun d -> d.Day)
let options = { Diagnostics.ProcessStartInfo() with FileName = "git"; Arguments = "status" }
let name (uri: Bcl.Uri) = uri.Host
let home = Bcl.Uri "https://example.com/"
let page = Bcl.Uri "https://example.com/manual"
let path = (home.MakeRelativeUri page).ToString()
(before, after, changed.Query, point.X, moved.X, moved.Y, captured, builder.Port, days, options.FileName, name page, path, Bcl.DateTime.UtcNow.Year > 2000)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [ VInt 443L; VInt 444L; VString "?/docs"; VInt 1L; VInt 10L; VInt 1L
                   VInt 445L; VInt 445L; VList [VInt 26L; VInt 27L]; VString "git"; VString "example.com"; VString "manual"; VBool true ] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = """(443, 444, "?/docs", 1, 10, 1, 445, 445, [26;27], "git", "example.com", "manual", true)"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Direct output calls preserve positions nullable objects and tuple overloads in linked programs`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Net as Net
import dotnet::System.Diagnostics.Tracing as Trace
let builder = Bcl.UriBuilder "https://example.com"
let input () =
    let ignored = { builder with Port = builder.Port + 1 }
    "42"
let parsed = Bcl.Int32.TryParse (input())
let date = Bcl.DateOnly 2026 12 25
let time = Bcl.TimeOnly 14 30 55
let (h, m) = time.Deconstruct()
let (hh, mm, ss) = time.Deconstruct()
let (ok, ip) = Net.IPAddress.TryParse "127.0.0.1"
let address =
    match ip with
    | Some value -> value.ToString()
    | None -> "missing"
let current = Trace.EventSource.CurrentThreadActivityId
let previous: Bcl.Guid = Trace.EventSource.SetCurrentThreadActivityId current
(parsed, builder.Port, Bcl.Math.DivRem 17 5, date.Deconstruct(), h, m, ss, ok, address, Net.IPAddress.TryParse "bad", previous.Equals current)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [ VTuple [VBool true; VInt 42L]; VInt 444L; VTuple [VInt 3L; VInt 2L]
                   VTuple [VInt 2026L; VInt 12L; VInt 25L]; VInt 14L; VInt 30L; VInt 55L
                   VBool true; VString "127.0.0.1"; VTuple [VBool false; VOption None]; VBool true ] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = """((true, 42), 444, (3, 2), (2026, 12, 25), 14, 30, 55, true, "127.0.0.1", (false, None), true)"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Only direct imports allow pure outputs and ref is still rejected`` () =
        let parse = typeof<Int32>.GetMethod("TryParse",[|typeof<string>; typeof<int>.MakeByRefType()|]) |> nonNull
        let increment = typeof<Threading.Interlocked>.GetMethod("Increment",[|typeof<int>.MakeByRefType()|]) |> nonNull
        Assert.Throws<ArgumentException>(fun () -> ClrBindings.methodLink parse |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> ClrBindings.directMethodLink increment |> ignore) |> ignore
        let link = ClrBindings.directMethodLink parse |> ClrBindings.tryMethodLink |> Option.get
        Assert.That(link.Parameters[1], Is.EqualTo(typeof<int>.MakeByRefType().AssemblyQualifiedName))

    [<Test>]
    member _.``Unused output calls remain effectful after optimization`` () =
        let _, program = prepare "import dotnet::System as Bcl\nlet ignored = Bcl.Math.DivRem 7 0\n42"
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException(), Is.TypeOf<DivideByZeroException>())

    [<Test>]
    member _.``Enums and dynamic flags survive IR round trip CSharp and IL`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Text.RegularExpressions as Rx
let (ok, uri) = Bcl.Uri.TryCreate "https://example.com" Bcl.UriKind.Absolute
let day = (Bcl.DateTime 2026 12 25).DayOfWeek
let weekend =
    match day with
    | Bcl.DayOfWeek.Saturday -> true
    | Bcl.DayOfWeek.Sunday -> true
    | _ -> false
let folder: Bcl.Environment.SpecialFolder = Bcl.Environment.SpecialFolder.Personal
let alias = folder = Bcl.Environment.SpecialFolder.MyDocuments
let pattern = Rx.Regex "^hello$" Rx.RegexOptions.IgnoreCase
let flags = pattern.Options
let add = flags.combine
let both = add Rx.RegexOptions.Multiline
let removed = both.remove flags
let toggled = removed.toggle flags
let matched = Rx.Regex.IsMatch "Hello" "^hello$" toggled
(ok, matched, weekend, alias, both.has flags, removed, day, [Some day] = [Some (Bcl.DayOfWeek.Friday)])"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [VBool true; VBool true; VBool false; VBool true; VBool true; VNative(_,a); VNative(_,b); VBool true] ->
            Assert.That((string a,string b), Is.EqualTo(("Multiline","Friday")))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "(true, true, false, true, true, Multiline, Friday, true)"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Flag patterns lower to exact literals across IR CSharp and IL`` () =
        let prepared,program = prepare """import dotnet::System.Text.RegularExpressions as Rx
let classify (regex: Rx.Regex) =
    match regex.Options with
    | (Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Multiline) &&& ~Rx.RegexOptions.Singleline -> 1
    | Rx.RegexOptions.IgnoreCase ^^^ Rx.RegexOptions.IgnoreCase -> 2
    | _ -> 3
let both = Rx.RegexOptions.Multiline ||| Rx.RegexOptions.IgnoreCase
(classify (Rx.Regex "a" both), classify (Rx.Regex "b"), classify (Rx.Regex "c" (Rx.RegexOptions.Multiline ||| Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Singleline)))"""
        let artifact = System.Text.Encoding.UTF8.GetString(IrArtifact.serialize program)
        Assert.That(artifact, Does.Not.Contain("Bitwise ").And.Not.Contain("Complement"))
        match (executeLir HostPermissions.Native prepared program |> unwrap).Value with
        | VTuple [VInt 1L; VInt 2L; VInt 3L] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "(1, 2, 3)"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Enum equality and flag combinations fold to literals`` () =
        let _,program = prepare """import dotnet::System as Bcl
let both = Bcl.StringSplitOptions.TrimEntries.combine Bcl.StringSplitOptions.RemoveEmptyEntries
(both, Bcl.DayOfWeek.Monday = Bcl.DayOfWeek.Tuesday)"""
        let artifact = System.Text.Encoding.UTF8.GetString(IrArtifact.serialize program)
        Assert.That(artifact, Does.Not.Contain("Bitwise OrBits").And.Not.Contain("StructuralEqual"))
        Assert.That(Harness.execute program, Is.EqualTo("(RemoveEmptyEntries, TrimEntries, false)"))

    [<Test>]
    member _.``Bitwise functions specialize to both flags and integers across executable IR and native targets`` () =
        let prepared,program = prepare """import dotnet::System.Text.RegularExpressions as Rx
let combine a b = a ||| b
let invert x = ~x
let clear x y = x &&& ~y
let mask = Rx.RegexOptions.IgnoreCase
let both = combine mask Rx.RegexOptions.Multiline
let flags = (Rx.Regex "test" both).Options
let has = flags.has
(combine 1 4, invert 5, invert flags, clear flags mask, has both, flags.remove mask, flags ^^^ both, flags &&& mask = mask)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [VInt 5L; VInt -6L; VNative(_,a); VNative(_,b); VBool true; VNative(_,c); VNative(_,d); VBool true] ->
            Assert.That([string a;string b;string c;string d], Is.EqualTo(["-4";"Multiline";"Multiline";"None"]))
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = "(5, -6, -4, Multiline, true, Multiline, None, true)"
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))

    [<Test>]
    member _.``Bitwise literals fold in serialized LIR`` () =
        let _,program = prepare """import dotnet::System as Bcl
(~5, 6 &&& 3, 5 ||| 2, 5 ^^^ 2, ~Bcl.StringSplitOptions.None)"""
        let artifact = System.Text.Encoding.UTF8.GetString(IrArtifact.serialize program)
        Assert.That(artifact, Does.Not.Contain("Bitwise ").And.Not.Contain("Complement"))
        Assert.That(Harness.execute program, Is.EqualTo("(-6, 2, 7, 7, -1)"))

    [<Test>]
    member _.``Paired span bindings survive serialized LIR and both compiled targets``() =
        let prepared,program = prepare """import dotnet::System.IO as IO
import dotnet::System.Security.Cryptography as Crypto
let relative = IO.Path.IsPathFullyQualified "notes.txt"
let hash = Crypto.SHA256.HashData [65;66]
(relative, List.length hash)"""
        for name in ["IsPathFullyQualified"; "HashData"] do
            let binding = prepared.Bindings |> List.find (fun b -> b.Method.Name = name)
            Assert.That(binding.Method.GetParameters().[0].ParameterType.IsByRefLike, Is.True, name)
        let result = executeLir HostPermissions.Native prepared program |> unwrap
        Assert.That(result.Value, Is.EqualTo(VTuple [VBool false; VInt 32L]))
        Assert.That(Harness.execute program,Is.EqualTo("(false, 32)"))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        Assert.That((target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|]),Is.EqualTo("(false, 32)"))
