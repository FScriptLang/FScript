namespace FScript.Runtime.Tests

open System
open System.IO
open NUnit.Framework
open FScript.Language
open FScript.Runtime

// Exercise backing widths even when the target framework exposes no such enum.
type private Signed8 = Zero = 0y
type private Unsigned8 = Zero = 0uy
type private Signed16 = Zero = 0s
type private Unsigned16 = Zero = 0us
type private Signed32 = Zero = 0
type private Unsigned32 = Zero = 0u
type private Signed64 = Zero = 0L
type private Unsigned64 = Zero = 0UL

[<TestFixture>]
type DotNetImportTests() =
    let trusted = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
    let run source = (ScriptHost.loadSourceWithDotNetImports trusted source).LastValue |> Pretty.valueToString
    let prelude = "import dotnet::System as Bcl\n"

    let genericImports = prelude + "import dotnet::System.Linq as Linq\n"

    let io = prelude + "import dotnet::System.IO as IO\n"

    let collectionImports = genericImports + "import dotnet::System.Collections.Generic as Generic\n"

    let asyncHost = HostInterop.ofExternsWithPermissions (HostPermissions.Native ||| HostPermissions.Threading) TaskFunctions.all

    [<Test>]
    member _.``Flag patterns respect aliases complement and bitwise precedence``() =
        let result = run """import dotnet::System.Text.RegularExpressions as Rx
import dotnet::System.Text.RegularExpressions as Other
let check value =
    match value with
    | Rx.RegexOptions.IgnoreCase ||| Other.RegexOptions.Multiline &&& Rx.RegexOptions.None -> 1
    | (Rx.RegexOptions.Multiline ||| Rx.RegexOptions.IgnoreCase) &&& ~Rx.RegexOptions.IgnoreCase -> 2
    | Rx.RegexOptions.IgnoreCase ^^^ Rx.RegexOptions.Multiline -> 3
    | ~Rx.RegexOptions.None -> 4
    | _ -> 0
let a = Rx.RegexOptions.IgnoreCase
let b = Rx.RegexOptions.Multiline
(check a, check b, check (a ||| b), check (~Rx.RegexOptions.None), check Rx.RegexOptions.Singleline)"""
        Assert.That(result, Is.EqualTo("(1, 2, 3, 4, 0)"))

    [<Test>]
    member _.``Flag patterns nested in option payloads match exact bits including zero``() =
        let result = run (prelude + """let classify item =
    match item with
    | Some (Bcl.StringSplitOptions.TrimEntries ||| Bcl.StringSplitOptions.RemoveEmptyEntries) -> 2
    | Some (Bcl.StringSplitOptions.TrimEntries ^^^ Bcl.StringSplitOptions.TrimEntries) -> 0
    | _ -> 1
let trim = Bcl.StringSplitOptions.TrimEntries
let both = trim ||| Bcl.StringSplitOptions.RemoveEmptyEntries
let empty = Bcl.StringSplitOptions.None
(classify (Some both), classify (Some empty), classify (Some trim), classify None)""")
        Assert.That(result, Is.EqualTo("(2, 0, 1, 1)"))

    [<TestCase("Bcl.DayOfWeek.Monday ||| Bcl.DayOfWeek.Tuesday", "[Flags]")>]
    [<TestCase("~Bcl.DayOfWeek.Monday", "[Flags]")>]
    [<TestCase("Bcl.StringSplitOptions.None ||| Bcl.StringComparison.Ordinal", "[Flags]")>]
    [<TestCase("Bcl.StringSplitOptions.None ||| Bcl.AttributeTargets.All", "same enum")>]
    [<TestCase("Bcl.StringSplitOptions.None ||| Bcl.StringSplitOptions.Missing", "Unknown enum constant")>]
    member _.``Flag patterns reject ordinary mixed and unknown enum members`` (pattern: string, reason: string) =
        let source = prelude + "match Bcl.StringSplitOptions.None with\n| " + pattern + " -> true\n| _ -> false"
        let err = Assert.Throws<TypeException>(Action(fun () -> run source |> ignore)) |> nonNull
        Assert.That(err.Message, Does.Contain(reason))

    [<Test>]
    member _.``Nested generic classes preserve type arguments and collection projections``() =
        let body = """let t: Bcl.Lazy<Bcl.Lazy<int>> = Bcl.Lazy<Bcl.Lazy<int>> (Bcl.Lazy<int> 10)
let nums = Bcl.Lazy<int list> [1;2]
let pair = Bcl.Tuple.Create "a" 23
(t.Value.Value, nums.Value[0], pair.Item1, pair.Item2)"""
        Assert.That(run (prelude + body), Is.EqualTo("""(10, Some 1, "a", 23)"""))

    [<Test>]
    member _.``Indexer receivers can be inferred in callbacks``() =
        let source = """import dotnet::System.Text.Json as J
use document = J.JsonDocument.Parse "[41,42]"
List.map (fun x -> x[1].GetInt32()) [document.RootElement]"""
        Assert.That(run source, Is.EqualTo("[42]"))

    [<Test>]
    member _.``Partial JSON serialization selects the overload requiring closed generic metadata``() =
        let prepared = DotNetImports.prepareSource trusted [] "import dotnet::System.Text.Json as Json\nJson.JsonSerializer.Serialize 42"
        let serialize = prepared.Bindings |> List.find (fun b -> b.Method.Name = "Serialize")
        let metadata = serialize.Method.GetParameters().[1].ParameterType
        Assert.That(metadata.GetGenericTypeDefinition().FullName, Is.EqualTo("System.Text.Json.Serialization.Metadata.JsonTypeInfo`1"))

    [<TestCase("Bcl.Lazy<int, int, int>()")>]
    [<TestCase("Bcl.Lazy<string> (fun () -> \"hi\")")>]
    [<TestCase("let cell: Bcl.Lazy<int> = Bcl.Lazy<string> \"hi\"\ncell.Value")>]
    [<TestCase("Linq.Enumerable.OrderBy [3;2;1] (fun n -> n) Generic.Comparer<string>.Default")>]
    member _.``Generic types enforce arity identity and callback restrictions``(body:string) =
        Assert.Throws<TypeException>(Action(fun () -> run (collectionImports + body) |> ignore)) |> ignore

    [<Test>]
    member _.``Async imports support default tokens and preserve nullable results and collection projections``() =
        let source = """import dotnet::System.IO as IO
import dotnet::System.Net.Http as Http
import dotnet::System.Threading.Tasks as Tasks
use content = Http.StringContent "hello"
use reader = IO.StringReader ""
use stream = IO.MemoryStream()
let flushed = stream.FlushAsync() |> Task.await
let eof = reader.ReadLineAsync() |> Task.await
let text = content.ReadAsStringAsync() |> Task.continueWith String.length
let bytes = content.ReadAsByteArrayAsync() |> Task.await
let results = Task.awaitAll [text; Tasks.Task.FromResult 42]
[flushed = (); eof = None; results = [5;42]; bytes = [104;101;108;108;111]]
"""
        let result = ScriptHost.loadSourceWithDotNetImports asyncHost source
        Assert.That(Pretty.valueToString result.LastValue, Is.EqualTo("[true;true;true;true]"))

    [<Test>]
    member _.``Async HTTP calls type check without sending a request``() =
        let source = """import dotnet::System.Net.Http as Http
let read (client: Http.HttpClient) (url: string) =
    use response = client.GetAsync url |> Task.await
    response.Content.ReadAsStringAsync() |> Task.await
let get (client: Http.HttpClient) (url: string) = client.GetStringAsync url
42"""
        Assert.That((ScriptHost.loadSourceWithDotNetImports asyncHost source).LastValue |> Pretty.valueToString,Is.EqualTo("42"))

    [<Test>]
    member _.``Async calls require Threading before starting any I/O``() =
        let error = Assert.Throws<TypeException>(Action(fun () ->
            run (io + "IO.File.ReadAllTextAsync \"never-read\"") |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain("Threading"))

    [<TestCase("import dotnet::System.Threading as Th\nIO.File.ReadAllTextAsync \"x\" (cancellationToken: Th.CancellationToken.None)")>]
    [<TestCase("import dotnet::System.Threading.Tasks as Tasks\nTasks.Task.Run (fun () -> 1)")>]
    [<TestCase("let stream = IO.MemoryStream()\nstream.DisposeAsync()")>]
    [<TestCase("IO.File.ReadLinesAsync \"x\"")>]
    member _.``Explicit tokens async delegates ValueTask and async enumerables stay unsupported``(body:string) =
        Assert.Throws<TypeException>(Action(fun () -> DotNetImports.prepareSource asyncHost [] (io+body) |> ignore)) |> ignore

    [<TestCase("Task.await pending")>]
    [<TestCase("42")>]
    member _.``Failed async reads surface at await or scope exit``(finish:string) =
        let name = "missing-" + Guid.NewGuid().ToString("N")
        let source = io + $"let pending = IO.File.ReadAllTextAsync \"{name}\"\n{finish}"
        let error = Assert.Throws<EvalException>(Action(fun () -> ScriptHost.loadSourceWithDotNetImports asyncHost source |> ignore)) |> nonNull
        match error :> exn with
        | EvalException e -> Assert.That(e.Message,Does.Contain(name).And.Contain("ReadAllTextAsync"))
        | _ -> Assert.Fail()

    [<Test>]
    member _.``HTTP messages and content can be inspected without sending a request`` () =
        let source = """import dotnet::System.Net.Http as Http
use client = Http.HttpClient()
use request = Http.HttpRequestMessage Http.HttpMethod.Post "https://example.com"
use content = Http.StringContent "hello"
let updated = { request with Content = content }
(request.Method.Method, client.Timeout.TotalSeconds > 0.0, Option.isSome updated.Content)"""
        Assert.That(run source, Is.EqualTo("""("POST", true, true)"""))
        Assert.Throws<TypeException>(Action(fun () -> DotNetImports.prepareSource HostInterop.empty [] source |> ignore)) |> ignore

    [<Test>]
    member _.``Concrete enumerable results become lists with typed elements`` () =
        let result = run (collectionImports + """import dotnet::System.Text.RegularExpressions as Rx
let matches = Rx.Regex.Matches "a1b2" "[0-9]"
let values = matches |> List.map (fun m -> m.Value)
let items = Generic.CollectionExtensions.AsReadOnly [3;2;1]
(values,items)""")
        Assert.That(result, Is.EqualTo("""(["1";"2"], [3;2;1])"""))

    [<Test>]
    member _.``Nested generic collection arguments and results keep options and order``() =
        let result = run (collectionImports + """let rows = Linq.Enumerable.Chunk [3;1;2] 2
let empty: int list list = Linq.Enumerable.Empty()
let selected = Linq.Enumerable.SelectMany rows (fun row -> row)
let grouped = Linq.Enumerable.ToDictionary [3;1] (fun n -> n) (fun n -> [n;n])
let copies = Linq.Enumerable.Repeat grouped 2
let (ok,missing) = Generic.CollectionExtensions.Remove grouped 5
let nullable = Linq.Enumerable.Reverse [[Some 1;None];[]]
(empty, selected, List.map Map.values copies, ok, missing, nullable)""")
        Assert.That(result,Is.EqualTo("([], [3;1;2], [[[1;1];[3;3]];[[1;1];[3;3]]], false, None, [[];[Some 1;None]])"))

    [<Test>]
    member _.``CLR generic equality compares the fresh inner arrays by identity``() =
        let result = run (collectionImports + "let row = [1]\nLinq.Enumerable.Distinct [row;row]")
        Assert.That(result,Is.EqualTo("[[1];[1]]"))

    [<Test>]
    member _.``Dictionary construction and mutation use independent ordered snapshots`` () =
        let result = run (collectionImports + """let empty = Generic.Dictionary<string,int>()
let original = { ["z"] = 1; ["A"] = 2 }
let copy = Generic.Dictionary<string,int> original
let added = Generic.CollectionExtensions.TryAdd copy "new" 3
let (ok,removed) = Generic.CollectionExtensions.Remove copy "A"
let found = Generic.CollectionExtensions.GetValueOrDefault copy "missing" 42
(Map.count empty, added, ok, removed, found, Map.keys copy, Map.values original)""")
        Assert.That(result, Is.EqualTo("""(0, true, true, 2, 42, ["A";"z"], [2;1])"""))

    [<Test>]
    member _.``Nullable map values and missing generic reference outputs retain options`` () =
        let result = run (collectionImports + """let nullable = Linq.Enumerable.ToDictionary [1;2] (fun n -> n = 1) (fun n -> if n = 1 then Some "yes" else None)
let view = Generic.CollectionExtensions.AsReadOnly nullable
let (ok,missing) = Generic.CollectionExtensions.Remove { [1] = "one" } 2
let (present,found) = Generic.CollectionExtensions.Remove { [1] = "one" } 1
(Map.values view, ok, missing, present, found)""")
        Assert.That(result, Is.EqualTo("""([None;Some "yes"], false, None, true, Some "one")"""))

    [<Test>]
    member _.``Dictionary boundaries check integer widths and detect collapsed keys`` () =
        let data = VMap(Map.ofList [MKInt 256L,VBool true])
        Assert.Throws<OverflowException>(Action(fun () ->
            DotNetImports.argument typeof<Collections.Generic.IDictionary<byte,bool>> data |> ignore)) |> ignore
        let pairs = Collections.Generic.Dictionary<string,int>(HashIdentity.Reference)
        pairs.Add(String('x',1),1)
        pairs.Add(String('x',1),2)
        Assert.Throws<InvalidOperationException>(Action(fun () ->
            DotNetImports.decode (TMap(TString,TInt)) pairs |> ignore)) |> ignore

    [<Test>]
    member _.``ToDictionary preserves duplicate key failures at the call`` () =
        Assert.Throws<EvalException>(Action(fun () ->
            run (collectionImports + "Linq.Enumerable.ToDictionary [1;2] (fun n -> 1)") |> ignore)) |> ignore

    [<TestCase("Generic.Dictionary<string,int map[float]>()")>]
    [<TestCase("Generic.Dictionary<int list,string>()")>]
    [<TestCase("Generic.Dictionary<float,int>()")>]
    [<TestCase("Generic.List<int>()")>]
    [<TestCase("Linq.Enumerable.ToDictionary [1;2] (fun n -> 1.0)")>]
    [<TestCase("Linq.Enumerable.ToDictionary [1;2] (fun n -> Some n)")>]
    member _.``Unsupported keys generic constructors are rejected during preparation`` (body: string) =
        Assert.Throws<TypeException>(Action(fun () ->
            DotNetImports.prepareSource trusted [] (collectionImports + body) |> ignore)) |> ignore

    [<Test>]
    member _.``Nested use flushes a writer before closing the stream and preserves the body value`` () =
        let result = run (io + """let write (data: IO.MemoryStream) =
    use stream: IO.MemoryStream = data
    use writer = IO.StreamWriter stream
    writer.Write "ok"
    stream.Length
let data = IO.MemoryStream()
let during = write data
(during, data.CanRead, data.ToArray())""")
        Assert.That(result, Is.EqualTo("(0, false, [111;107])"))

    [<Test>]
    member _.``Use disposes the original even with shadowing and a Dispose extension`` () =
        let result = run (io + """let Dispose (this value: IO.MemoryStream) = ()
let first = IO.MemoryStream()
let second = IO.MemoryStream()
let read () =
    use stream = first
    let stream = second
    stream.CanRead
let before = read()
(before, first.CanRead, second.CanRead)""")
        Assert.That(result, Is.EqualTo("(true, false, true)"))

    [<Test>]
    member _.``Let keeps aliases open until explicit Dispose and use supports IDisposable`` () =
        let result = run (io + """let close (stream: IO.Stream) = stream.Dispose()
let closeInterface (item: Bcl.IDisposable) =
    use _ = item
    ()
let stream = IO.MemoryStream()
let alias = stream
let before = alias.CanRead
stream.Dispose()
(before,alias.CanRead)""")
        Assert.That(result, Is.EqualTo("(true, false)"))

    [<Test>]
    member _.``Top level use cleans up after computing the script result`` () =
        let host = ScriptHost.loadSourceWithDotNetImports trusted (io + """use stream = IO.MemoryStream()
(stream.CanRead,stream)""")
        match host.LastValue with
        | VTuple [VBool true; VHostManaged value] -> Assert.That((value.Payload :?> MemoryStream).CanRead, Is.False)
        | value -> Assert.Fail(sprintf "Unexpected value %A" value)

    [<Test>]
    member _.``Use evaluates the initializer once and a captured alias observes disposal`` () =
        let result = run (io + """let counter = IO.MemoryStream()
let acquire () =
    counter.WriteByte 1
    IO.MemoryStream()
let create () =
    use stream =
        acquire()
    fun () -> stream.CanRead
let after = create()
let count = counter.Length
counter.Dispose()
(count, after())""")
        Assert.That(result, Is.EqualTo("(1, false)"))

    [<TestCase("use n = 1")>]
    [<TestCase("use uri = Bcl.UriBuilder()")>]
    [<TestCase("use stream = Some (IO.MemoryStream())")>]
    member _.``Use requires a synchronous disposable object`` (source: string) =
        let error = Assert.Throws<TypeException>(Action(fun () -> run (io + source) |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain("IDisposable"))

    [<Test>]
    member _.``A System import alone enables primitive properties and methods with canonical widths`` () =
        let source = """import dotnet::System as Framework
let format (n: int) = n.ToString "X"
let big = 4294967296
let text = "  hello ".Trim().ToUpperInvariant()
(text, text.Length, format big, (42).ToString "X", big.CompareTo 1, (1.5).CompareTo 1.0, true.ToString())"""
        Assert.That(run source, Is.EqualTo("""("HELLO", 5, "100000000", "2A", 1, 1, "True")"""))
        let prepared = DotNetImports.prepareSource trusted [] source
        let owners = prepared.Bindings |> List.map (fun b -> b.Method.DeclaringType) |> List.distinct
        Assert.That(owners, Is.EquivalentTo([typeof<string>; typeof<int64>; typeof<double>; typeof<bool>]))
        Assert.That(prepared.Bindings |> List.forall (fun b -> b.Function.RequiredPermissions = HostPermissions.Native), Is.True)

    [<Test>]
    member _.``Primitive lookup handles overloaded producers named options and imported interface arguments`` () =
        let result = run (genericImports + """import dotnet::System.Globalization as Culture
let largest = Linq.Enumerable.Max [1;2]
let text = " a,b "
let plain = text.Split ","
let trimmed = text.Split "," (options: Bcl.StringSplitOptions.TrimEntries)
let n = Bcl.Math.Abs (-42)
let price = 3.5
(plain, trimmed, n.ToString "X", price.ToString "F2" Culture.CultureInfo.InvariantCulture, largest.ToString "X")""")
        Assert.That(result, Is.EqualTo("""([" a";"b "], ["a";"b"], "2A", "3.50", "2")"""))

    [<Test>]
    member _.``Primitive extensions win even when the receiver is inferred from a callback`` () =
        let result = run (genericImports + """let Trim (this value: string) = "extension"
let ToString (this n: int) = "integer"
let fromList = ["abc"] |> List.map (fun s -> s.Trim())
let fromLinq = Linq.Enumerable.Select [1;2] (fun n -> n.ToString())
(" a ".Trim(), (42).ToString(), fromList, fromLinq, false.ToString())""")
        Assert.That(result, Is.EqualTo("""("extension", "integer", ["extension"], ["integer";"integer"], "False")"""))

    [<TestCase("\"abc\".Trim()")>]
    [<TestCase("import dotnet::System.Text as Text\n\"abc\".Length")>]
    [<TestCase("import dotnet::System.Linq as Linq\nLinq.Enumerable.Select [1] (fun n -> n.ToString())")>]
    [<TestCase("import dotnet::System as Bcl\n\"abc\".ToCharArray()")>]
    [<TestCase("import dotnet::System as Bcl\n(42).GetType()")>]
    [<TestCase("import dotnet::System as Bcl\n\"abc\".Equals 42")>]
    [<TestCase("import dotnet::System as Bcl\n\"a,b\".Split \",\" Bcl.StringSplitOptions.None")>]
    member _.``Primitive CLR access respects opt in and existing projection rules`` (source: string) =
        Assert.Throws<TypeException>(Action(fun () -> run source |> ignore)) |> ignore

    [<Test>]
    member _.``System receiver opt in does not cross file boundaries in either direction`` () =
        let directory = Directory.CreateTempSubdirectory()
        try
            let child = Path.Combine(directory.FullName, "child.fss")
            let entry = Path.Combine(directory.FullName, "entry.fss")
            let includeChild = "import \"child.fss\" as Child\n"
            let declaration = "let text = \" a \".Trim()"
            let load () = ScriptHost.loadFileWithDotNetImports trusted entry
            File.WriteAllText(child, prelude + declaration)
            File.WriteAllText(entry, includeChild + "Child.text")
            Assert.That(Pretty.valueToString (load()).LastValue, Is.EqualTo("\"a\""))
            File.WriteAllText(entry, includeChild + "Child.text.Length")
            Assert.Throws<TypeException>(Action(fun () -> load() |> ignore)) |> ignore
            File.WriteAllText(entry, prelude + includeChild + "Child.text.Length")
            Assert.That(Pretty.valueToString (load()).LastValue, Is.EqualTo("1"))
            File.WriteAllText(child, declaration)
            Assert.Throws<TypeException>(Action(fun () -> load() |> ignore)) |> ignore
        finally directory.Delete(true)

    [<Test>]
    member _.``Indexed and nested callbacks infer their argument and result types`` () =
        let result = run (genericImports + """let factor = 2
let multiply n = n * factor
let ys = Linq.Enumerable.Select [1;2] multiply
let names = Linq.Enumerable.Select ["a";"b"] (fun s i -> $"{s}{i}")
let counts = Linq.Enumerable.Select ys (fun n -> Linq.Enumerable.Count [1;2;3] (fun m -> m >= n))
let years = Linq.Enumerable.Select [Bcl.DateTime 2026 1 1] (fun d -> d.Year)
let lifted = Linq.Enumerable.Select (selector: (fun n -> Some n)) (source: ys)
let values = Linq.Enumerable.Select [Some 1; None] (fun n -> Option.defaultValue 0 n)
(names, counts, years, lifted, values)""")
        Assert.That(result, Is.EqualTo("""(["a0";"b1"], [2;0], [2026], [Some 2;Some 4], [1;0])"""))

    [<Test>]
    member _.``Custom delegates support member access while plain string replacements still work`` () =
        let result = run """import dotnet::System.Text.RegularExpressions as Rx
let pattern = Rx.Regex "."
let prefix = ">"
let text = pattern.Replace "ab" (fun m -> $"{prefix}{m.Value}")
(text, Rx.Regex.Replace "ab" "." "x")"""
        Assert.That(result, Is.EqualTo("""(">a>b", "xx")"""))

    [<Test>]
    member _.``Actions comparisons predicates converters and zero argument callbacks use ordinary functions`` () =
        let result = run (prelude + """import dotnet::System.Threading as Threading
let values = [2;1]
let sorted = Bcl.Array.Sort values (fun a b -> a - b)
let visited = Bcl.Array.ForEach values (fun n -> ())
let found = Bcl.Array.Exists values (fun n -> n = 1)
let converted = Bcl.Array.ConvertAll values (fun n -> $"item {n}")
let ready = Threading.SpinWait.SpinUntil (fun () -> true) 100
(values, sorted, visited, found, converted, ready)""")
        Assert.That(result, Is.EqualTo("""([2;1], (), (), true, ["item 2";"item 1"], true)"""))

    [<Test>]
    member _.``Lazy LINQ failures propagate while the imported result is being copied`` () =
        let error = Assert.Throws<EvalException>(Action(fun () ->
            run (genericImports + "Linq.Enumerable.Select [1;2] (fun n -> 10 / (2 - n))") |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain("zero"))

    [<Test>]
    member _.``Callbacks reject cross thread and late invocation before touching the script`` () =
        let mutable calls = 0
        let context : ExternalCallContext =
            { Session = obj(); IsActive = fun () -> true
              CheckPermissions = ignore; CheckRuntime = fun () -> calls <- calls + 1
              SetExitCode = ignore; SpawnTask = id; AwaitTask = id
              Apply = fun _ value -> value }
        let factory = DotNetImports.callbackFactory typeof<Func<int64,int64>> (TFun(TInt,TInt))
        let scope = new DotNetImports.CallbackScope()
        let callback = factory scope context VUnit :?> Func<int64,int64>
        let invoke () = callback.Invoke(42L) |> ignore
        let mutable rejected = false
        let worker = Threading.Thread(Threading.ThreadStart(fun () ->
            try invoke () with :? InvalidOperationException -> rejected <- true))
        worker.Start()
        worker.Join()
        Assert.That(rejected, Is.True)
        Assert.That(callback.Invoke(42L), Is.EqualTo(42L))
        (scope :> IDisposable).Dispose()
        Assert.Throws<InvalidOperationException>(Action invoke) |> ignore
        Assert.That(calls, Is.EqualTo(1))

    [<Test>]
    member _.``Generic calls infer canonical types independently and prefer an exact non generic overload`` () =
        let prepared = DotNetImports.prepareSource trusted [] (genericImports + """let a = Linq.Enumerable.Distinct [1;1;2]
let b = Linq.Enumerable.Distinct ["a";"b"]
let c = Bcl.HashCode.Combine true 1.5
let d = Linq.Enumerable.Max [1;2]
let e = Linq.Enumerable.Repeat Bcl.DayOfWeek.Friday 2
(a,b,c,d,e)""")
        let methods name =
            prepared.Bindings |> List.filter (fun b -> b.Method.Name = name) |> List.map _.Method
        let inferred name = methods name |> List.collect (fun m -> m.GetGenericArguments() |> List.ofArray)
        Assert.That(inferred "Distinct", Is.EquivalentTo([typeof<int64>; typeof<string>]))
        Assert.That(inferred "Combine", Is.EqualTo([typeof<bool>; typeof<double>]))
        Assert.That(inferred "Repeat", Is.EqualTo([typeof<DayOfWeek>]))
        Assert.That((methods "Max").Head.IsGenericMethod, Is.False)
        Assert.That(prepared.Bindings |> List.exists (fun b -> b.Method.ContainsGenericParameters), Is.False)

    [<Test>]
    member _.``Generic results accept annotations and forwarding an alias fixes one specialization`` () =
        let result = run (genericImports + """let empty: int list = Linq.Enumerable.Empty()
let unique: string list = Linq.Enumerable.Distinct []
let reverse = Linq.Enumerable.Reverse
let day: Bcl.DayOfWeek = Bcl.Enum.Parse "Friday"
let fromEmpty = Linq.Enumerable.FirstOrDefault unique
let joined = Bcl.String.Join "-" [1;2;3]
(empty, unique, reverse [true;false], day, fromEmpty, joined)""")
        Assert.That(result, Is.EqualTo("""([], [], [false;true], Friday, None, "1-2-3")"""))

    [<Test>]
    member _.``A tuple annotation determines the generic type of an out parameter`` () =
        let result = run (prelude + "let day: (bool * Bcl.DayOfWeek) = Bcl.Enum.TryParse \"Friday\"\nday")
        Assert.That(result, Is.EqualTo("(true, Friday)"))

    [<Test>]
    member _.``Generic method arguments can be named and optional`` () =
        let result = run (genericImports + """let c = Bcl.HashCode.Combine "a" 123
let d = Bcl.HashCode.Combine (value2: 123) (value1: "a")
let a: int list = Bcl.GC.AllocateArray 2
let b: int list = Bcl.GC.AllocateArray 2 (pinned: true)
let random = Bcl.Random 42
(c = d, a, b, random.GetItems [42] 2)""")
        Assert.That(result, Is.EqualTo("(true, [0;0], [0;0], [42;42])"))

    [<TestCase("Linq.Enumerable.Empty()", "annotation")>]
    [<TestCase("Linq.Enumerable.Distinct []", "annotation")>]
    [<TestCase("Linq.Enumerable.Concat [1] [\"a\"]", "Argument 2")>]
    [<TestCase("Linq.Enumerable.Distinct [(1,2)]", "scalar or nominal")>]
    [<TestCase("let day: string = Bcl.Enum.Parse \"Friday\"\nday", "enum type")>]
    [<TestCase("Bcl.ArgumentOutOfRangeException.ThrowIfNegative \"abc\"", "constraints")>]
    [<TestCase("Linq.Enumerable.Where [1] (fun n -> n)", "Argument 2")>]
    [<TestCase("Bcl.GC.RegisterNoGCRegionCallback 1 (fun () -> ())", "synchronous")>]
    [<TestCase("import dotnet::System.Text.Json as Json\nJson.JsonSerializer.Serialize 42 None", "dynamic code")>]
    member _.``Invalid generic calls fail during preparation`` (body: string, reason: string) =
        let error = Assert.Throws<TypeException>(Action(fun () -> DotNetImports.prepareSource trusted [] (genericImports + body) |> ignore))
        Assert.That((nonNull error).Message, Does.Contain(reason))

    [<Test>]
    member _.``A single generic reference cannot be reused at different types`` () =
        Assert.Throws<TypeException>(Action(fun () ->
            run (genericImports + """let distinct = Linq.Enumerable.Distinct
(distinct [1], distinct ["a"])""") |> ignore)) |> ignore

    [<Test>]
    member _.``A partial imported call accepts a concrete provider and preserves identity`` () =
        let result = run (prelude + """import dotnet::System.Globalization as Culture
let parse = Bcl.DateTime.ParseExact "20261225" "yyyyMMdd"
(Culture.CultureInfo.InvariantCulture |> parse).Day""")
        Assert.That(result, Is.EqualTo("25"))
        let bound = run (prelude + """import dotnet::System.Globalization as Culture
let parse = Bcl.DateTime.ParseExact "20261225" "yyyyMMdd"
let date = parse Culture.CultureInfo.InvariantCulture
date.Year""")
        Assert.That(bound, Is.EqualTo("2026"))
        let provider = Globalization.CultureInfo.InvariantCulture
        let wrapped = DotNetImports.decode (TNamed(Types.dotNetPrefix + typeof<Globalization.CultureInfo>.FullName)) provider
        Assert.That(DotNetImports.argument typeof<IFormatProvider> wrapped, Is.SameAs(provider))

    [<Test>]
    member _.``Interface results dispatch to the implementing object and include inherited members`` () =
        let previous = Threading.Thread.CurrentPrincipal
        try
            Threading.Thread.CurrentPrincipal <- Security.Principal.GenericPrincipal(Security.Principal.GenericIdentity("Ada"), [|"reader"|])
            let result = run (prelude + """import dotnet::System.Threading as Threading
let render (v: Bcl.ISpanFormattable) = v.ToString None None
match Threading.Thread.CurrentPrincipal with
| Some p -> p.IsInRole "reader"
| None -> false""")
            Assert.That(result, Is.EqualTo("true"))
        finally
            Threading.Thread.CurrentPrincipal <- previous

    [<Test>]
    member _.``Interface specificity orders only comparable reference types`` () =
        let types = Collections.Generic.Dictionary<string,System.Type>()
        let nominal (t: System.Type) =
            let name = Types.dotNetPrefix + t.FullName
            types[name] <- t
            TNamed name
        let concrete = nominal typeof<Globalization.CultureInfo>
        let provider = nominal typeof<IFormatProvider>
        let clone = nominal typeof<ICloneable>
        let narrower = DotNetImports.moreSpecific types
        Assert.That(narrower [concrete] [provider], Is.True)
        Assert.That(narrower [nominal typeof<Text.UTF8Encoding>] [nominal typeof<Text.Encoding>], Is.True)
        Assert.That(narrower [provider] [clone] || narrower [clone] [provider], Is.False)
        Assert.That(narrower [concrete;provider] [provider;concrete], Is.False)
        Assert.That(narrower [nominal typeof<DateTime>] [nominal typeof<IFormattable>], Is.False)

    [<TestCase("Bcl.IFormatProvider()")>]
    [<TestCase("Text.Encoding()")>]
    [<TestCase("let f (s: Bcl.IAsyncDisposable) = 42\n42")>]
    [<TestCase("import dotnet::System.Threading.Tasks as Tasks\nlet f (s: Tasks.Task) = 42\n42")>]
    [<TestCase("let f (s: Text.Encoding) = 42\nf (Text.UTF8Encoding())")>]
    [<TestCase("let x: Text.UTF8Encoding = Text.Encoding.UTF8\nx")>]
    [<TestCase("let f: Text.UTF8Encoding -> Text.Encoding -> int list -> int list = Text.Encoding.Convert\n42")>]
    [<TestCase("Bcl.DateTime.ParseExact \"20261225\" \"yyyyMMdd\" (Bcl.UriBuilder())")>]
    member _.``Only imported call arguments permit reference widening`` (body: string) =
        let imports = prelude + "import dotnet::System.Text as Text\nimport dotnet::System.IO as IO\n"
        Assert.Throws<TypeException>(Action(fun () -> run (imports + body) |> ignore)) |> ignore

    [<Test>]
    member _.``CLR instance calls insert and override Boolean defaults`` () =
        let result = run (prelude + """let random = Bcl.Random 42
let upper = random.GetHexString 24
let lower = random.GetHexString 24 (lowercase: true)
(upper = String.toUpper upper, lower = String.toLower lower)""")
        Assert.That(result,Is.EqualTo("(true, true)"))

    [<Test>]
    member _.``CLR optional structs are inserted or overridden by name`` () =
        run """import dotnet::System.Text.Json as Json
let a = Json.JsonElement.Parse "42"
let b = Json.JsonElement.Parse (options: Json.JsonDocumentOptions()) (json: "7")
(a.GetInt32(), b.GetInt32())""" |> fun result -> Assert.That(result,Is.EqualTo("(42, 7)"))

    [<Test>]
    member _.``CLR constructors methods and out calls use source parameter names`` () =
        let result = run (prelude + """let day =
    Bcl.DateTime
        (day: 25)
        (year: 2026)
        (month: 12)
let next = day.AddDays (value: 1.0)
let (ok,n) = Bcl.Int32.TryParse (s: "43")
(next.Day, ok, n, Bcl.Math.Pow (y: 2.0) (x: 3.0), 3.0 |> Bcl.Math.Pow (y: 2.0))""")
        Assert.That(result,Is.EqualTo("(26, true, 43, 9, 9)"))

    [<Test>]
    member _.``FScript default values can be imported enum constants`` () =
        let result = run (prelude + """let day (d: Bcl.DayOfWeek = Bcl.DayOfWeek.Monday) = d
day() = Bcl.DayOfWeek.Monday""")
        Assert.That(result,Is.EqualTo("true"))

    [<TestCase("Bcl.Int32.TryParse (s: \"1\") (result: 2)")>]
    [<TestCase("Bcl.Math.Pow 2.0 (x: 3.0)")>]
    [<TestCase("Bcl.Math.Pow (x: 2.0) (x: 3.0)")>]
    [<TestCase("import dotnet::System.Text.Json as Json\nJson.JsonElement.Parse \"42\" (Json.JsonDocumentOptions())")>]
    member _.``Invalid CLR named calls fail before evaluation`` (body: string) =
        Assert.Throws<TypeException>(Action(fun () -> run (prelude + body) |> ignore)) |> ignore

    [<TestCase("Bcl.Math.Pow (x: 2.0) 3.0")>]
    [<TestCase("Bcl.Math.Pow (x: 2.0, y: 3.0)")>]
    [<TestCase("(Bcl.Math.Pow (x: 2.0)) (y: 3.0)")>]
    member _.``CLR named arguments require separate parentheses after positional inputs`` (body: string) =
        Assert.Throws<ParseException>(Action(fun () -> run (prelude + body) |> ignore)) |> ignore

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
    [<TestCase("Bcl.Int32.TryParse \"42\" 0", "mismatch")>]
    [<TestCase("Bcl.Unknown.Method()", "type")>]
    [<TestCase("let missing (x: Bcl.Unknown) = x", "type")>]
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
        for body in ["Bcl.Convert.ToBase64String [256]"; "Bcl.Convert.ToBase64String [-1]"; "Bcl.UInt64.Parse \"18446744073709551615\""
                     "Bcl.UInt64.TryParse \"18446744073709551615\""; "Bcl.Int64.Parse \"bad\""] do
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
            methodFor "let n: int = Bcl.Math.BigMul 1 2\nn" |> ignore
            Assert.Fail("Expected an ambiguous call")
        with TypeException error ->
            Assert.That(error.Message, Does.Contain("Ambiguous").And.Contain("Int32").And.Contain("UInt32"))

    [<Test>]
    member _.``Primitive snapshots preserve scalar widths and independently owned buffers`` () =
        let check (source:Value) semantic (element:System.Type) =
            for target in [element.MakeArrayType(); typedefof<ResizeArray<_>>.MakeGenericType(element)] do
                let copy = DotNetImports.argument target source |> nonNull
                Assert.That(copy.GetType(),Is.EqualTo(target))
                let snapshot = DotNetImports.decode (TList semantic) copy
                (copy :?> Collections.IList)[0] <- Activator.CreateInstance(element)
                Assert.That(Pretty.valueToString snapshot, Is.EqualTo(Pretty.valueToString source))
                Assert.That(DotNetImports.argument target source, Is.Not.SameAs(copy))
        check (VList [VInt Int64.MaxValue]) TInt typeof<int64>
        check (VList [VInt -42L]) TInt typeof<int32>
        check (VList [VInt 255L]) TInt typeof<byte>
        check (VList [VFloat 1.5]) TFloat typeof<double>
        check (VList [VBool true]) TBool typeof<bool>
        for target,n in [typeof<int32[]>,Int64.MaxValue; typeof<ResizeArray<byte>>,-1L] do
            Assert.Throws<OverflowException>(Action(fun () ->
                DotNetImports.argument target (VList [VInt n]) |> ignore)) |> ignore

    [<Test>]
    member _.``Integer array snapshots never reinterpret signedness or suppress overflow`` () =
        let snapshot array = DotNetImports.decode (TList TInt) array |> Pretty.valueToString
        Assert.That(snapshot [|-1y|], Is.EqualTo("[-1]"))
        Assert.That(snapshot [|UInt32.MaxValue|], Is.EqualTo("[4294967295]"))
        Assert.Throws<OverflowException>(Action(fun () -> snapshot [|UInt64.MaxValue|] |> ignore)) |> ignore

    [<Test>]
    member _.``Passing integer lists allocates one scalar buffer without per element boxing`` () =
        let count = 4096
        let source = VList [for i in 1..count -> VInt(int64 i)]
        let copy () = DotNetImports.argument typeof<seq<int64>> source
        copy() |> ignore
        let start = GC.GetAllocatedBytesForCurrentThread()
        let result = copy()
        let allocated = GC.GetAllocatedBytesForCurrentThread() - start
        GC.KeepAlive(result)
        // Allow 4 KiB for the list header, reflection metadata and bookkeeping.
        Assert.That(allocated, Is.LessThanOrEqualTo(int64 (count * sizeof<int64> + 4096)))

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

    [<Test>]
    member _.``Class updates preserve aliases and evaluate receiver and assignments in order`` () =
        let result = run (prelude + """let builder = Bcl.UriBuilder "https://example.com"
let before = builder.Port
let get () = { builder with Port = builder.Port + 1 }
let updated =
    { get() with
        Path = "/hello"
        Query = builder.Path }
let ignored = { updated with Host = "changed.com" }
(before, builder.Port, builder.Query, updated.Uri.Host)""")
        Assert.That(result, Is.EqualTo("""(443, 444, "?/hello", "changed.com")"""))

    [<Test>]
    member _.``Struct updates copy and ordinary records keep their semantics`` () =
        Assert.That(run (prelude + "Bcl.DateTime().Year"), Is.EqualTo("1"))
        let result = run """import dotnet::System.Drawing as Drawing
type Position = { X: int; Y: int }
let original = Drawing.Point 1 2
let moved = { original with X = 10; Y = original.X }
let record = { X = 3; Y = original.Y }
let copy = { record with X = 9 }
(original.X, original.Y, moved.X, moved.Y, record.X, copy.X)"""
        Assert.That(result, Is.EqualTo("(1, 2, 10, 1, 3, 9)"))

    [<Test>]
    member _.``Extension lookup precedes native properties and opaque formatting never invokes ToString`` () =
        let result = run (prelude + """let Host (this uri: Bcl.Uri) = "extension"
let page: Bcl.Uri = Bcl.Uri "https://example.com/"
(page.Host(), page)""")
        Assert.That(result, Is.EqualTo("""("extension", <System.Uri>)"""))

    [<Test>]
    member _.``Native objects flow through callbacks and partial methods capture once`` () =
        let result = run (prelude + """let builder = Bcl.UriBuilder "https://example.com"
let make () =
    let ignored = { builder with Port = builder.Port + 1 }
    Bcl.DateTime 2026 12 25
let add = (make()).AddDays
let captured = builder.Port
let days = [1.0; 2.0] |> List.map add
let numbers = days |> List.map (fun d -> d.Day)
(captured, builder.Port, numbers)""")
        Assert.That(result, Is.EqualTo("(444, 444, [26;27])"))

    [<TestCase("let u = Bcl.Uri \"https://example.com\"\n{ u with Host = \"other\" }", "writable")>]
    [<TestCase("let u = Bcl.Uri \"https://example.com\"\nu.get_Host()", "instance")>]
    [<TestCase("let u = Bcl.UriBuilder()\nu.set_Port 3", "instance")>]
    [<TestCase("let u = Bcl.UriBuilder()\nu = u", "equality")>]
    [<TestCase("let u = Bcl.UriBuilder()\nu.DoesNotExist", "instance")>]
    [<TestCase("import dotnet::System.IO as IO\nIO.Stream()", "constructor")>]
    [<TestCase("import dotnet::System.Drawing as Drawing\nlet p = Drawing.Point 1 2\np.Offset 1 2", "signature")>]
    member _.``Unsupported native object operations are diagnosed before execution`` (body: string, reason: string) =
        let error = Assert.Throws<TypeException>(Action(fun () -> run (prelude + body) |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain(reason))

    [<Test>]
    member _.``Constructor and property exceptions are reported at the call`` () =
        for body in ["Bcl.DateTime 2026 2 30"; "{ Bcl.UriBuilder() with Port = 100000 }"] do
            let error = Assert.Throws<EvalException>(Action(fun () -> run (prelude + body) |> ignore)) |> nonNull
            Assert.That(error.Message, Does.Contain("System."))

    [<Test>]
    member _.``Pure out parameters preserve ordinary return values defaults and nullable objects`` () =
        let result = run (prelude + """import dotnet::System.Net as Net
let parseNumber text =
    match Bcl.Int32.TryParse text with
    | (true, value) -> Some value
    | _ -> None
let numbers = ["42"; "bad"; "666"] |> List.map parseNumber
let (ok, address) = Net.IPAddress.TryParse "127.0.0.1"
let (valid, date) = Bcl.DateTime.TryParse "2026-12-25"
(numbers, Bcl.Int32.TryParse None, ok, address, Net.IPAddress.TryParse "bad", valid, date.Year)""")
        Assert.That(result, Is.EqualTo("([Some 42;None;Some 666], (false, 0), true, Some <System.Net.IPAddress>, (false, None), true, 2026)"))

    [<Test>]
    member _.``Tuple patterns select output arity while unconstrained shapes remain ambiguous`` () =
        let source = prelude + "let time = Bcl.TimeOnly 14 30 55 123\n"
        let result = run (source + """let (h, m) = time.Deconstruct()
let (hh, mm, ss) = time.Deconstruct()
let (a, b, c, ms) = time.Deconstruct()
(h, m, ss, ms, Bcl.Math.DivRem 17 5, Bcl.Math.BigMul 1 2)""")
        Assert.That(result, Is.EqualTo("(14, 30, 55, 123, (3, 2), (0, 2))"))
        let error = Assert.Throws<TypeException>(Action(fun () -> run (source + "time.Deconstruct()") |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain("Ambiguous").And.Contain("Deconstruct"))

    [<Test>]
    member _.``Void plus one output projects the value while the ordinary overload wins by default`` () =
        let source = prelude + """import dotnet::System.Diagnostics.Tracing as Trace
let current = Trace.EventSource.CurrentThreadActivityId
"""
        let call = "Trace.EventSource.SetCurrentThreadActivityId current"
        Assert.That(run (source + call), Is.EqualTo("()"))
        Assert.That(run (source + "let old: Bcl.Guid = " + call + "\nold.Equals current"), Is.EqualTo("true"))

    [<Test>]
    member _.``Reference inputs and readonly references remain unsupported`` () =
        for source in [ "import dotnet::System.Threading as Threading\nThreading.Interlocked.Increment 1"
                        prelude + "let result: (bool * Bcl.Uri option) = Bcl.Uri.TryCreate \"https://example.com\"" ] do
            Assert.Throws<TypeException>(Action(fun () -> run source |> ignore)) |> ignore

    [<Test>]
    member _.``Failed calls propagate even when an output tuple is unused`` () =
        let error = Assert.Throws<EvalException>(Action(fun () -> run (prelude + "let ignored = Bcl.Math.DivRem 7 0\n42") |> ignore)) |> nonNull
        Assert.That(error.Message, Does.Contain("DivRem"))

    [<Test>]
    member _.``Enum aliases nested patterns and returned properties use nominal equality`` () =
        let source = prelude + """import dotnet::System as Other
let folder: Bcl.Environment.SpecialFolder = Bcl.Environment.SpecialFolder.MyDocuments
let alias =
    match folder with
    | Other.Environment.SpecialFolder.Personal -> true
    | _ -> false
let date = Bcl.DateTime 2026 12 25
let day: Other.DayOfWeek = date.DayOfWeek
let (ok, uri) = Bcl.Uri.TryCreate "https://example.com" Bcl.UriKind.Absolute
(alias, day, [Some day] = [Some (Bcl.DayOfWeek.Friday)], ok, Option.isSome uri)"""
        Assert.That(run source, Is.EqualTo("(true, Friday, true, true, true)"))

    [<Test>]
    member _.``Flag extensions support partial application composite and zero masks without mutation`` () =
        let source = prelude + """import dotnet::System.Text.RegularExpressions as Rx
let original = Rx.RegexOptions.IgnoreCase
let add = original.combine
let both = add Rx.RegexOptions.Multiline
let removed = both.remove original
let toggled = removed.toggle original
let matched = Rx.Regex.IsMatch "Hello" "^hello$" both
(matched, both.has original, original.has both, original.has Rx.RegexOptions.None, toggled = both, removed, original)"""
        Assert.That(run source, Is.EqualTo("(true, true, false, true, true, Multiline, IgnoreCase)"))

    [<TestCase("Bcl.DayOfWeek.Monday = 1")>]
    [<TestCase("Bcl.DayOfWeek.Monday = Bcl.UriKind.Absolute")>]
    [<TestCase("Bcl.DayOfWeek.Unknown")>]
    [<TestCase("Bcl.DayOfWeek.Monday.combine Bcl.DayOfWeek.Tuesday")>]
    [<TestCase("Bcl.StringSplitOptions.None.has Bcl.Base64FormattingOptions.None")>]
    [<TestCase("match Bcl.DayOfWeek.Friday with | Bcl.DayOfWeek.Friday -> true")>]
    [<TestCase("match Bcl.DayOfWeek.Friday with | Bcl.UriKind.Absolute -> true | _ -> false")>]
    member _.``Enums reject mixed types unknown values invalid flags and incomplete matches`` (body: string) =
        Assert.Throws<TypeException>(Action(fun () -> run (prelude + body) |> ignore)) |> ignore

    [<Test>]
    member _.``Enum collections options and unknown bits round trip without numeric coercion`` () =
        let name = Types.enumPrefix + typeof<DayOfWeek>.FullName
        let days = [| DayOfWeek.Friday; enum<DayOfWeek> 100 |]
        let values = DotNetImports.decode (TList(TNamed name)) days
        Assert.That(Pretty.valueToString values, Is.EqualTo("[Friday;100]"))
        Assert.That(DotNetImports.argument typeof<DayOfWeek[]> values, Is.EqualTo(days))
        let optional = DotNetImports.decode (TOption(TNamed name)) DayOfWeek.Monday
        Assert.That(DotNetImports.argument typeof<Nullable<DayOfWeek>> optional, Is.EqualTo(DayOfWeek.Monday))
        let flags = enum<StringSplitOptions> 128
        let flagType = TNamed(Types.flagsPrefix + typeof<StringSplitOptions>.FullName)
        let unknown = DotNetImports.decode flagType flags
        Assert.That(Pretty.valueToString unknown, Is.EqualTo("128"))
        Assert.That(DotNetImports.argument typeof<StringSplitOptions> unknown, Is.EqualTo(flags))

    [<Test>]
    member _.``All enum widths preserve the highest bit and print unknown numbers with the correct sign`` () =
        for typ in [ typeof<Signed8>; typeof<Unsigned8>; typeof<Signed16>; typeof<Unsigned16>
                     typeof<Signed32>; typeof<Unsigned32>; typeof<Signed64>; typeof<Unsigned64> ] do
            let value = Enum.ToObject(typ,-1L)
            let script = DotNetImports.decode (TNamed(Types.enumPrefix + typ.FullName)) value
            Assert.That(Pretty.valueToString script, Is.EqualTo(string value))
            Assert.That(DotNetImports.argument typ script, Is.EqualTo(value))
            match script with
            | VHostManaged host ->
                let e = unbox<EnumValue> host.Payload
                Assert.That(e.Complement().Bits, Is.EqualTo(0L))
                Assert.That(e.Complement().Complement(), Is.EqualTo(e))
            | _ -> Assert.Fail("Expected an enum payload")

    [<Test>]
    member _.``Explicit script extensions take precedence over flag extensions`` () =
        let source = prelude + """let has (this flags: Bcl.StringSplitOptions) other = false
let flags = Bcl.StringSplitOptions.TrimEntries
flags.has flags"""
        Assert.That(run source, Is.EqualTo("false"))

    [<Test>]
    member _.``Bitwise functions accept int and matching flags and preserve extension semantics`` () =
        let source = prelude + """let combine a b = a ||| b
let invert (x: bitwise) = ~x
let a = Bcl.StringSplitOptions.TrimEntries
let b = Bcl.StringSplitOptions.RemoveEmptyEntries
let both = combine a b
(combine 1 4, invert 0, both = a.combine b, both &&& ~a = both.remove a, both ^^^ a = both.toggle a, both.has a, invert (invert both) = both)"""
        Assert.That(run source, Is.EqualTo("(5, -1, true, true, true, true, true)"))

    [<TestCase("~Bcl.DayOfWeek.Monday")>]
    [<TestCase("Bcl.DayOfWeek.Monday ||| Bcl.DayOfWeek.Friday")>]
    [<TestCase("Bcl.StringSplitOptions.None &&& 0")>]
    [<TestCase("Bcl.StringSplitOptions.None ^^^ Bcl.Base64FormattingOptions.None")>]
    [<TestCase("let f a b = a ||| b\nf Bcl.StringSplitOptions.None 1")>]
    member _.``Bitwise operators require the same flag type`` (body: string) =
        Assert.Throws<TypeException>(Action(fun () -> run (prelude + body) |> ignore)) |> ignore

    [<Test>]
    member _.``Flag tests evaluate receiver and mask once in source order`` () =
        let source = """import dotnet::System as Bcl
let builder = Bcl.UriBuilder "https://example.com:1"
let next digit =
    let changed = { builder with Port = builder.Port * 10 + digit }
    Bcl.StringSplitOptions.TrimEntries
let direct = (next 2).has (next 3)
let check = (next 4).has
(direct, check (next 5), builder.Port)"""
        Assert.That(run source, Is.EqualTo("(true, true, 12345)"))

[<TestFixture>]
type DotNetDiagnosticTests() =
    let trusted = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
    let prepare body = DotNetImports.prepareSource trusted [] ("import dotnet::System as Bcl\n" + body)
    let diagnostic body =
        let error = Assert.Throws<TypeException>(Action(fun () -> prepare body |> ignore)) |> nonNull
        let detail = DotNetDiagnostics.tryGet error |> Option.get
        let value = match (error :> exn) with TypeException value -> value | _ -> raise error
        Assert.That(value.Span, Is.EqualTo(detail.Span))
        Assert.That(value.Message, Is.EqualTo(DotNetDiagnostics.format detail))
        Assert.That(value.Message, Does.Not.Contain("#dotnet"))
        detail

    [<Test>]
    member _.``Lookup failures distinguish absent types, members and unprojectable signatures`` () =
        let issue body = (diagnostic body).Issue
        Assert.That(issue "Bcl.DoesNotExist.Call()", Is.EqualTo(DotNetDiagnostics.UnknownType))
        Assert.That(issue "import dotnet::System.Net.Http as Http\nHttp.DoesNotExist.Get",
                    Is.EqualTo(DotNetDiagnostics.UnknownType))
        Assert.That(issue "Bcl.Math.NoSuchMethod()", Is.EqualTo(DotNetDiagnostics.MissingMember "public static method or property"))
        let task = diagnostic "import dotnet::System.Threading.Tasks as Tasks\nTasks.Task.WhenAll []"
        Assert.That(task.Issue, Is.EqualTo(DotNetDiagnostics.UnsupportedSignature))

    [<Test>]
    member _.``Advice distinguishes ambiguous references from identical projections`` () =
        let abs = diagnostic "Bcl.Math.Abs"
        Assert.That(abs.Issue, Is.EqualTo(DotNetDiagnostics.Ambiguous))
        Assert.That(abs.Candidates |> List.map _.ScriptType, Is.EquivalentTo([TFun(TInt,TInt); TFun(TFloat,TFloat)]))
        Assert.That(DotNetDiagnostics.format abs, Does.Contain("Add a type annotation"))
        let product = diagnostic "let product: int = Bcl.Math.BigMul 3 4"
        Assert.That(DotNetDiagnostics.format product, Does.Contain("cannot distinguish"))

    [<TestCase("Bcl.Math.Abs \"42\"", 1, 14)>]
    [<TestCase("\"42\" |> Bcl.Math.Abs", 1, 1)>]
    [<TestCase("Bcl.Math.Pow 1.0 \"x\"", 2, 18)>]
    [<TestCase("let power = Bcl.Math.Pow 1.0\npower \"x\"", 2, 7)>]
    member _.``Invalid arguments point to the expression including pipes and aliases`` (body: string,index: int,column: int) =
        let detail = diagnostic body
        Assert.That(detail.Span.Start.Column, Is.EqualTo(column))
        match detail.Issue with
        | DotNetDiagnostics.ArgumentMismatch(i,TString,expected) ->
            Assert.That(i, Is.EqualTo(index))
            Assert.That(expected, Is.EquivalentTo(if index = 1 then [TInt;TFloat] else [TFloat]))
        | other -> Assert.Fail(string other)

    [<Test>]
    member _.``Incorrect callback results point to the delegate argument`` () =
        let detail = diagnostic "import dotnet::System.Text.RegularExpressions as Rx\nRx.Regex.Replace \"ab\" \".\" (fun m -> 42)"
        Assert.That(detail.Span.Start.Column, Is.EqualTo(27))
        match detail.Issue with
        | DotNetDiagnostics.ArgumentMismatch(3,_,[TFun(TNamed name,TString)]) ->
            Assert.That(name, Does.EndWith("System.Text.RegularExpressions.Match"))
        | other -> Assert.Fail(string other)

    [<Test>]
    member _.``Partial application is legal until the result is used as an object`` () =
        let source = "let power = Bcl.Math.Pow 2.0\n"
        prepare (source + "power 3.0") |> ignore
        let detail = diagnostic (source + "power.ToString()")
        Assert.That(detail.Span.Start.Line, Is.EqualTo(3))
        match detail.Issue with
        | DotNetDiagnostics.IncompleteApplication [[p]] ->
            Assert.That(p.Name, Is.EqualTo("y"))
            Assert.That(p.ClrType, Is.EqualTo("System.Double"))
            Assert.That(p.Optional, Is.False)
        | other -> Assert.Fail(string other)

    [<Test>]
    member _.``Lowered instance methods and setters exclude the receiver from argument positions`` () =
        let method = diagnostic "let day = Bcl.DateTime 2026 12 25\nday.AddDays \"bad\""
        Assert.That(method.Span.Start.Column, Is.EqualTo(13))
        Assert.That(method.Issue, Is.EqualTo(DotNetDiagnostics.ArgumentMismatch(1,TString,[TFloat])))
        let setter = diagnostic "let u = Bcl.UriBuilder()\n{ u with Port = \"bad\" }"
        Assert.That(setter.Span.Start.Column, Is.EqualTo(17))
        Assert.That(setter.Issue, Is.EqualTo(DotNetDiagnostics.ArgumentMismatch(1,TString,[TInt])))

    [<Test>]
    member _.``Document resolution respects overlays and preserves import locations without invoking members``() =
        let root = Path.GetTempPath()
        let child = Path.Combine(root,"other.fss")
        let path = Path.Combine(root,"entry.fss")
        let read (file:string) =
            Assert.That(file,Is.EqualTo child)
            Some "import dotnet::System.IO as IO\nlet lines = IO.File.ReadAllLines \"missing.fss\""
        let prepared,_,aliases =
            DotNetImports.prepareDocument None trusted [] (Some root) path "import \"other.fss\" as Other\nOther.lines" read
        Assert.That(aliases.ContainsKey child,Is.True)
        Assert.That(prepared.Bindings |> List.exists (fun b -> b.Method.Name = "ReadAllLines"),Is.True)
        Assert.That(prepared.Program |> List.exists (fun s -> (Ast.spanOfStmt s).Start.File = Some child),Is.True)
        Assert.Throws<ParseException>(Action(fun () ->
            DotNetImports.prepareDocument None trusted [] None path "import \"other.fss\" as Other\nOther.lines" read |> ignore)) |> ignore

    [<Test>]
    member _.``Editor catalog projects consumable signatures and excludes non-importable members``() =
        let catalog = DotNetImports.EditorCatalog(None)
        Assert.That(catalog.Namespaces true,Is.Empty)
        Assert.That(catalog.Types false "System.IO",Does.Contain "File")
        let members = catalog.Static false "System.IO" "File"
        Assert.That(members |> List.exists (fun m -> m.Name = "ReadAllLines" && m.Signature = TFun(TString,TList TString)),Is.True)
        Assert.That(members |> List.exists (fun m -> m.Name = "ReadAllBytes" && m.Signature = TFun(TString,TList TInt)),Is.True)
        Assert.That(members |> List.exists (fun m -> m.Name.StartsWith("get_")),Is.False)
        Assert.That(catalog.Instance false [] TString,Is.Empty)
        Assert.That(catalog.Instance true [] TString |> List.exists (fun m -> m.Name = "Length" && m.Property && m.Signature = TInt),Is.True)
