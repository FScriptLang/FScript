namespace FScript.Runtime.Tests

open System
open System.IO
open NUnit.Framework
open FScript.Runtime
open FScript.Language
open FScript.Cli.Tests.Fixtures.Valid

[<TestFixture>]
type NuGetEnvironmentTests() =
    let get = function Ok value -> value | Error message -> failwith message
    let settings (fixture: NuGetFixture) =
        EnvironmentConfiguration.resolve (Some fixture.ConfigPath) fixture.Directory fixture.Directory None false [] |> get

    let libraryManifest name =
        $"[[runtime.packages]]\nname = '{name}'\nversion = '1.0.0'\nmode = 'library'\n"

    [<Test>]
    member _.``Packages preserve omitted versions and parse without executing or downloading`` () =
        let parsed = EnvironmentConfiguration.parse "/tmp/fscript.toml" "[[runtime.packages]]\nname = 'Missing.Package'\n[[runtime.packages]]\nname = 'Pinned'\nversion = '1.2.3-preview.1'" |> get
        Assert.That(parsed.Packages, Is.EqualTo(Some [{ Name = "Missing.Package"; Version = None; Mode = PackageMode.Provider }; { Name = "Pinned"; Version = Some "1.2.3-preview.1"; Mode = PackageMode.Provider }]))
        let effective = EnvironmentConfiguration.merge "/tmp" "/tmp" (Some parsed) None false []
        Assert.That(effective.Packages.Length, Is.EqualTo 2)

    [<Test>]
    member _.``NuGet library roots share transitive CLR types without executing providers or exposing dependencies`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        let consumer = fixture.Name + ".Consumer"
        let assembly = typeof<FScript.Cli.Tests.Fixtures.Consumer.LibraryFactory>.Assembly.Location
        fixture.AddPackage(consumer, "1.0.0", [|assembly|], $"<dependencies><group targetFramework='net11.0'><dependency id='{fixture.Name}' version='[1.0.0]'/></group></dependencies>")
        File.WriteAllText(fixture.ConfigPath, libraryManifest consumer)
        File.WriteAllText(Path.Combine(fixture.Directory,"provider-registration.requested"),"")
        let load () = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.All (settings fixture) |> get
        let env = load()
        Assert.That(env.ProviderMethods, Is.Empty)
        Assert.That(File.Exists(Path.Combine(fixture.Directory,"provider-registration.executed")),Is.False)
        let source = """import nuget::FScript.Cli.Tests.Fixtures.Consumer as Api
let item = Api.LibraryFactory.Create 42
(Api.LibraryFactory.Read item, item.Value, item.ReadAsync() |> Task.await)"""
        let script = ScriptHost.loadSourceWithEnvironment env source
        Assert.That(Pretty.valueToString script.LastValue, Is.EqualTo("(42, 42, 42)"))
        let dependency = "import nuget::FScript.Cli.Tests.Fixtures.Valid as Dep\n(Dep.LibraryItem 7).Value"
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithEnvironment env dependency |> ignore)) |> ignore
        File.AppendAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let expanded = load()
        Assert.That(Pretty.valueToString (ScriptHost.loadSourceWithEnvironment expanded dependency).LastValue,Is.EqualTo("7"))
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithEnvironment env dependency |> ignore)) |> ignore
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithEnvironment expanded (dependency.Replace("nuget::","dotnet::")) |> ignore)) |> ignore
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithEnvironment expanded "import nuget::System as Bcl\nBcl.Math.Abs 1" |> ignore)) |> ignore

    [<Test>]
    member _.``Explicit provider and library roots coexist with distinct visibility`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        let consumer = fixture.Name + ".Consumer"
        let assembly = typeof<FScript.Cli.Tests.Fixtures.Consumer.LibraryFactory>.Assembly.Location
        fixture.AddPackage(consumer, "1.0.0", [|assembly|], $"<dependencies><dependency id='{fixture.Name}' version='[1.0.0]'/></dependencies>")
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath, "mode = 'provider'\n" + libraryManifest consumer)
        let env = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.All (settings fixture) |> get
        Assert.That(env.Registration.Functions |> List.exists (fun f -> f.Name = "Consumer.readNode"),Is.False)
        let file = Path.Combine(fixture.Directory,"main.fss")
        File.WriteAllText(file,"import nuget::FScript.Cli.Tests.Fixtures.Consumer as Api\n(Api.LibraryFactory.Create Ext.answer).Value")
        Assert.That(Pretty.valueToString (ScriptHost.loadFileWithEnvironment env file).LastValue, Is.EqualTo("42"))
        Assert.Throws<TypeException>(Action(fun () -> ScriptHost.loadSourceWithEnvironment env "import nuget::FScript.Cli.Tests.Fixtures.Valid as V\n42" |> ignore)) |> ignore

    [<Test>]
    member _.``Library package loading checks Native before restore`` () =
        use fixture = new NuGetFixture()
        File.WriteAllText(fixture.ConfigPath, libraryManifest fixture.Name)
        match EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.None (settings fixture) with
        | Error message -> Assert.That(message,Does.Contain("Native"))
        | Ok _ -> Assert.Fail("Unexpected access to the package feed")
        Assert.That(Directory.Exists(Path.Combine(fixture.Directory,".fscript")),Is.False)

    [<TestCase("[[runtime.packages]]\nname = 'a'\nmode = 'other'", "mode")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nmode = true", "mode")>]
    [<TestCase("[[runtime.packages]]\nversion = '1.0.0'", "name")>]
    [<TestCase("[[runtime.packages]]\nname = ''", "name")>]
    [<TestCase("[[runtime.packages]]\nname = 42", "name")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nversion = ''", "version")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nversion = '*'", "version")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nversion = '[1.0,2.0)'", "version")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nversion = 1", "version")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\nunknown = true", "unknown")>]
    [<TestCase("[[runtime.packages]]\nname = 'a'\n[[runtime.packages]]\nname = 'A'", "Duplicate")>]
    [<TestCase("[runtime]\npackages = ['a']", "packages")>]
    member _.``Invalid package declarations fail with actionable properties`` (source, expected) =
        match EnvironmentConfiguration.parse "/tmp/fscript.toml" source with
        | Ok _ -> Assert.Fail "Invalid package declaration was accepted"
        | Error message -> Assert.That(message, Does.Contain(expected).And.Contain("fscript.toml"))

    [<TestCase("1.0.0", "1.0.0")>]
    [<TestCase("", "2.0.0")>]
    [<TestCase("3.0.0-preview.1", "3.0.0-preview.1")>]
    member _.``Pinned latest stable and explicit preview packages discover attributed providers`` (requested: string, expected: string) =
        use fixture = new NuGetFixture()
        for version in ["1.0.0"; "2.0.0"; "3.0.0-preview.1"] do fixture.AddProvider version
        fixture.WriteManifest requested
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        Assert.That(loaded.Packages.Head.Version, Is.EqualTo expected)
        Assert.That(loaded.AssemblyPaths |> List.exists File.Exists, Is.True)
        Assert.That(loaded.AssemblyPaths.Head, Does.StartWith(Path.Combine(fixture.Directory, ".fscript")))
        Assert.That(Directory.Exists(Path.Combine(fixture.Directory,".fscript","packages", fixture.Name.ToLowerInvariant())), Is.True)
        let script = ScriptHost.loadSourceWithRegistration loaded.Registration "Ext.acceptNode (Ext.node 42)"
        Assert.That(Pretty.valueToString script.LastValue, Is.EqualTo "42")
        // A second initialization reuses cached runtime assets without corrupting loaded files.
        let again = EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        Assert.That(again.Packages.Head.Version, Is.EqualTo expected)

    [<Test>]
    member _.``Latest is reevaluated when a newer stable version becomes available`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest ""
        Assert.That((EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.All (settings fixture) |> get).Packages.Head.Version, Is.EqualTo "1.0.0")
        fixture.AddProvider "2.0.0"
        Assert.That((EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.All (settings fixture) |> get).Packages.Head.Version, Is.EqualTo "2.0.0")

    [<Test>]
    member _.``Missing and non-provider packages fail atomically`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "9.0.0"
        match EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) with
        | Ok _ -> Assert.Fail "Missing version was accepted"
        | Error message -> Assert.That(message, Does.Contain("NuGet").And.Contain(fixture.Name))
        let plain = fixture.Name + ".Plain"
        fixture.AddPackage(plain, "1.0.0", [| typeof<FScript.Extensibility.HostContext>.Assembly.Location |], "")
        File.WriteAllText(fixture.ConfigPath, $"[[runtime.packages]]\nname = '{plain}'\nversion = '1.0.0'")
        match EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) with
        | Ok _ -> Assert.Fail "Package without a provider was accepted"
        | Error message -> Assert.That(message, Does.Contain("FScriptExternProvider").And.Contain(plain))

    [<Test>]
    member _.``Transitive runtime assets are staged without treating dependencies as providers`` () =
        use fixture = new NuGetFixture()
        let dependency = fixture.Name + ".Dependency"
        fixture.AddPackage(dependency, "1.0.0", [| typeof<FScript.Extensibility.HostContext>.Assembly.Location |], "")
        fixture.AddPackage(fixture.Name, "1.0.0", [| typeof<ValidExternProvider>.Assembly.Location |], $"<dependencies><group targetFramework='net11.0'><dependency id='{dependency}' version='[1.0.0]'/></group></dependencies>")
        fixture.WriteManifest "1.0.0"
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        Assert.That(loaded.AssemblyPaths |> List.exists (fun p -> Path.GetFileName(p) = "FScript.Extensibility.dll"), Is.True)
        Assert.That(loaded.Packages.Length, Is.EqualTo 1)
        Assert.That(loaded.Registration.Functions |> List.exists (fun f -> f.Name = "Ext.node"), Is.True)

    [<Test>]
    member _.``Incompatible pinned dependency constraints are errors`` () =
        use fixture = new NuGetFixture()
        let dependency = fixture.Name + ".Dependency"
        fixture.AddPackage(dependency, "1.0.0", [| typeof<FScript.Extensibility.HostContext>.Assembly.Location |], "")
        fixture.AddPackage(dependency, "2.0.0", [| typeof<FScript.Extensibility.HostContext>.Assembly.Location |], "")
        fixture.AddPackage(fixture.Name, "1.0.0", [| typeof<ValidExternProvider>.Assembly.Location |], $"<dependencies><group targetFramework='net11.0'><dependency id='{dependency}' version='[2.0.0]'/></group></dependencies>")
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath, $"\n[[runtime.packages]]\nname = '{dependency}'\nversion = '1.0.0'\n")
        match EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) with
        | Ok _ -> Assert.Fail "A dependency downgrade was accepted"
        | Error message -> Assert.That(message, Does.Contain(dependency))

    [<Test>]
    member _.``Package registrations persist in interactive submissions`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        let registration = EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        let first = Interactive.submit (Interactive.createWithRegistration registration) (FScript.parse "let node = Ext.node 42")
        let second = Interactive.submit first.Session (FScript.parse "Ext.acceptNode node")
        Assert.That(Pretty.valueToString second.State.LastValue, Is.EqualTo "42")

    [<Test>]
    member _.``Pinned package reuses manifest local cache when the source is offline`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) |> get |> ignore
        Directory.Delete(Path.Combine(fixture.Directory, "feed"), true)
        let registration = EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        let script = ScriptHost.loadSourceWithRegistration registration "Ext.answer"
        Assert.That(Pretty.valueToString script.LastValue, Is.EqualTo "42")

    [<Test>]
    member _.``Package and local provider registrations share conflict detection`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        let assembly = typeof<ValidExternProvider>.Assembly.Location
        File.AppendAllText(fixture.ConfigPath, $"\n[runtime]\nextern-assemblies = ['{assembly}']\n")
        match EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) with
        | Ok _ -> Assert.Fail "Duplicate package and local registrations were accepted"
        | Error message -> Assert.That(message, Does.Contain("conflicts").And.Contain("Ext.answer"))

    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``Two packages exchange shared opaque payloads in one isolated dependency context`` (explicitOwner: bool) =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        let consumer = fixture.Name + ".Consumer"
        let assembly = typeof<FScript.Cli.Tests.Fixtures.Consumer.ConsumerExternProvider>.Assembly.Location
        fixture.AddPackage(consumer, "1.0.0", [| assembly |], $"<dependencies><group targetFramework='net11.0'><dependency id='{fixture.Name}' version='[1.0.0]'/></group></dependencies>")
        fixture.WriteManifest "1.0.0"
        if not explicitOwner then File.WriteAllText(fixture.ConfigPath, "")
        File.AppendAllText(fixture.ConfigPath, $"\n[[runtime.packages]]\nname = '{consumer}'\nversion = '1.0.0'\n")
        let registration = EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
        let consumed = ScriptHost.loadSourceWithRegistration registration "Consumer.readNode (Ext.node 42)"
        Assert.That(Pretty.valueToString consumed.LastValue, Is.EqualTo "42")
        let node = ScriptHost.loadSourceWithRegistration registration "Ext.node 42"
        match node.LastValue with
        | VHostManaged host ->
            // The test host already references this assembly; NuGet must use its own copy.
            Assert.That(obj.ReferenceEquals(host.Payload.GetType().Assembly, typeof<ProviderNode>.Assembly), Is.False)
            let another = EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) |> get
            let second = ScriptHost.loadSourceWithRegistration another "Ext.node 42"
            match second.LastValue with
            | VHostManaged other -> Assert.That(obj.ReferenceEquals(host.Payload.GetType().Assembly, other.Payload.GetType().Assembly), Is.False)
            | _ -> Assert.Fail "Expected opaque Node"
        | _ -> Assert.Fail "Expected opaque Node"

    [<Test>]
    member _.``Different packages cannot introduce conflicting CLR assembly identities`` () =
        use fixture = new NuGetFixture()
        let original = typeof<ValidExternProvider>.Assembly.Location
        let alternate = Path.Combine(fixture.Directory, "Alternate.dll")
        File.Copy(original, alternate)
        // A valid PE with the same assembly name but different content under another filename.
        use stream = new FileStream(alternate, FileMode.Append)
        stream.WriteByte 0uy
        stream.Close()
        let dependency = fixture.Name + ".Collision"
        fixture.AddPackage(dependency, "1.0.0", [| alternate |], "")
        fixture.AddPackage(fixture.Name, "1.0.0", [| original |], $"<dependencies><group targetFramework='net11.0'><dependency id='{dependency}' version='[1.0.0]'/></group></dependencies>")
        fixture.WriteManifest "1.0.0"
        match EnvironmentLoader.loadWithPermissions FScript.Language.HostPermissions.All (settings fixture) with
        | Ok _ -> Assert.Fail "Conflicting CLR identities were accepted"
        | Error message -> Assert.That(message, Does.Contain("conflicting runtime assemblies"))

    [<Test>]
    member _.``REPL keeps both aliases and object identity without replaying prior calls``() =
        use fixture = new NuGetFixture()
        fixture.AddProvider("1.0.0")
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.All (settings fixture) |> get
        let submit (prior:ClrInteractive.Submission) text = ClrInteractive.submit prior.Session (FScript.parse text)
        let first = ClrInteractive.create loaded (FScript.parse "let initial = 40")
        let current =
            [ "let add n (extra: int = 2) = n + extra"
              "import dotnet::System.IO as IO"
              "let reader = IO.StringReader \"first\\nsecond\""
              "let first = reader.ReadLine()"
              "let read () = reader.ReadLine()"
              "import nuget::FScript.Cli.Tests.Fixtures.Valid as Lib"
              "let value = Lib.LibraryItem (add initial)"
              "type Box = { Number: int }" ] |> List.fold submit first
        for invalid in ["import nuget::Missing as Fail";"import dotnet::System as IO";"let broken = value.Missing"] do
            try
                submit current invalid |> ignore
                Assert.Fail($"Unexpected success: {invalid}")
            with TypeException _ -> ()
        let result = submit current "(first, read(), value.ReadAsync() |> Task.await, add 1 (extra: 3))"
        Assert.That(Pretty.valueToString result.State.LastValue, Is.EqualTo("""(Some "first", Some "second", 42, 4)"""))
        submit result "reader.Dispose()" |> ignore

    [<Test>]
    member _.``NuGet debug launches use the selected graph and avoid invoking computed properties``() =
        use fixture = new NuGetFixture()
        fixture.AddProvider("1.0.0")
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name + "[runtime]\npermissions=['Native','Threading']\n")
        let path = Path.Combine(fixture.Directory,"main.fss")
        File.WriteAllText(path,"import nuget::FScript.Cli.Tests.Fixtures.Valid as Lib\nlet value = Lib.LibraryItem 42\nvalue.ReadAsync() |> Task.await")
        use session = DebugLaunch.createForCli path (Some fixture.ConfigPath) false None [||] false
        let stops = new System.Collections.Concurrent.BlockingCollection<DebugEvent>()
        session.Events.Add(fun e -> if e.Kind = "stopped" then stops.Add e)
        session.SetBreakpoints(path,[(3,1)]) |> ignore
        let run = System.Threading.Tasks.Task.Run(Action session.Run)
        let mutable stop = Unchecked.defaultof<DebugEvent>
        Assert.That(stops.TryTake(&stop,5000),Is.True)
        let frame = session.StackTrace(stop.TaskId)[0]
        let value = session.Evaluate(frame.Id,"value")
        Assert.That(value.Type,Is.EqualTo "FScript.Cli.Tests.Fixtures.Valid.LibraryItem")
        let fields = session.Variables(value.VariablesReference,0,100)
        Assert.That(fields |> Array.exists (fun f -> f.Name = "Value" && f.Value = "<getter not evaluated>"),Is.True)
        Assert.Throws<ArgumentException>(Action(fun () -> session.Evaluate(frame.Id,"value.Value") |> ignore)) |> ignore
        session.Resume(stop.TaskId,"continue",true)
        Assert.That(run.Wait(5000),Is.True)
        Assert.That(session.ResultSummary,Is.EqualTo "42")

    [<Test>]
    member _.``NuGet nested collections snapshot each level and preserve nullability and checked widths``() =
        use fixture = new NuGetFixture()
        fixture.AddProvider("1.0.0")
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.Native (settings fixture) |> get
        let submit (prior:ClrInteractive.Submission) text = ClrInteractive.submit prior.Session (FScript.parse text)
        let first = ClrInteractive.create loaded []
        let state = submit first "import nuget::FScript.Cli.Tests.Fixtures.Valid as Api"
        let result = submit state """let row = [1]
let rows = [row;row]
let table = { ["z"] = [3]; ["a"] = row }
let arrays = Api.NestedCollections.Rows rows
let groups = Api.NestedCollections.Groups rows
let tables = Api.NestedCollections.Tables table
let nullable = Api.NestedCollections.NullableRows [None;Some ["hi"]]
(arrays, groups, rows, List.map Map.values tables, Map.values table, nullable)"""
        Assert.That(Pretty.valueToString result.State.LastValue,
                    Is.EqualTo("""([[42];[1]], [[1;42];[1]], [[1];[1]], [[[42];[3]]], [[1];[3]], [None;Some ["hi"]])"""))
        let queues = submit result "Api.NestedCollections.Queues()"
        Assert.That(Pretty.valueToString queues.State.LastValue, Is.EqualTo("[[42]]"))
        Assert.Throws<EvalException>(Action(fun () -> submit result "Api.NestedCollections.Tables { [\"a\"] = [256] }" |> ignore)) |> ignore
        for expr in ["Api.NestedCollections.Invalid rows"; "Api.NestedCollections.Recursive()"] do
            Assert.Throws<TypeException>(Action(fun () -> submit result expr |> ignore)) |> ignore

    [<Test>]
    member _.``Generic NuGet classes implement typed indexers and interfaces in the REPL``() =
        use fixture = new NuGetFixture()
        fixture.AddProvider("1.0.0")
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.Native (settings fixture) |> get
        let submit (prior:ClrInteractive.Submission) text = ClrInteractive.submit prior.Session (FScript.parse text)
        let factory = submit (ClrInteractive.create loaded []) "import nuget::FScript.Cli.Tests.Fixtures.Valid as Api"
        let indexed = submit factory "(Api.Slots.Make 17)[0]"
        Assert.That(Pretty.valueToString indexed.State.LastValue, Is.EqualTo("17"))
        let source = """import nuget::FScript.Cli.Tests.Fixtures.Valid as Api
let slot: Api.Slot<int> = Api.Slot<int> 10
let view: Api.IReadSlot<int> = Api.Slots.View slot
let before = slot[0]
let updated = { slot with Value = 42 }
let text = Api.Slots.StringSlot "abc"
(before, slot["first"], view[0], Api.Slots.Read slot, updated.Echo "ok", text.Value)
"""
        let result = source.Split('\n',StringSplitOptions.RemoveEmptyEntries) |> Array.fold submit (ClrInteractive.create loaded [])
        Assert.That(Pretty.valueToString result.State.LastValue,Is.EqualTo("""(10, 42, 42, 42, "ok", "abc")"""))
        for expr in ["Api.ReferenceOnly<int> 1"; "slot[true]"; "Api.Slots.Read text"; "slot.Item"; "slot.get_Item 1"] do
            Assert.Throws<TypeException>(Action(fun () -> submit result expr |> ignore),expr) |> ignore
        Assert.Throws<EvalException>(Action(fun () -> submit result "slot[2]" |> ignore)) |> ignore

    [<Test>]
    member _.``Explicit interface members preserve public and extension precedence and diagnose collisions`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let env = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.Native (settings fixture) |> get
        let run body =
            let source = "import nuget::FScript.Cli.Tests.Fixtures.Valid as Api\nlet item = Api.ExplicitResource 40\n" + body
            (ScriptHost.loadSourceWithEnvironment env source).LastValue |> Pretty.valueToString
        let result = run """let updated = { item with Value = 41 }
let values = (item.Value, updated[1], item.Read (offset: 2), item.Read "ok", item.Label(), Api.IAlternate.Shared item, Api.IReading.Label item, Api.IReading.Value item, Api.IReading.Read item (offset: 3))
item.Dispose()
(values, item.Closed)"""
        Assert.That(result,Is.EqualTo("""((41, 42, 43, "ok", "public", -41, "interface", 41, 44), true)"""))
        Assert.That(run "let Read (this r: Api.ExplicitResource) n = 7\nitem.Read 1",Is.EqualTo("7"))
        let error = Assert.Throws<TypeException>(Action(fun () -> run "item.Shared()" |> ignore)) |> nonNull
        Assert.That(error.Message,Does.Contain("IReading").And.Contain("IAlternate"))

    [<Test>]
    member _.``Only unique matching read-only span pairs replace ordinary imports`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        File.WriteAllText(fixture.ConfigPath,libraryManifest fixture.Name)
        let env = EnvironmentLoader.loadWithInfoAndPermissions HostPermissions.Native (settings fixture) |> get
        let run body =
            let source = "import nuget::FScript.Cli.Tests.Fixtures.Valid as Api\n" + body
            (ScriptHost.loadSourceWithEnvironment env source).LastValue |> Pretty.valueToString
        let result = run """let probe = Api.SpanProbe()
let values = List.tail [99; 40; 2]
let sum = Api.SpanProbe.Sum
let selected = (sum values, sum [], Api.SpanProbe.Text "", Api.SpanProbe.First values, probe.Combine (values: [40]) (text: "ok"), Api.SpanProbe.Output values)
let unchanged = (Api.SpanProbe.Renamed values, Api.SpanProbe.Nullable None, Api.SpanProbe.Nullable "x", Api.SpanProbe.Ambiguous "x" "y", Api.SpanProbe.Mutable values)
(selected, unchanged)"""
        Assert.That(result,Is.EqualTo("((42, 0, 0, 40, 42, 2), (1, 3, 4, 6, 9))"))
        Assert.Throws<TypeException>(Action(fun () -> run "Api.SpanProbe.SpanOnly [1]" |> ignore)) |> ignore
        Assert.Throws<EvalException>(Action(fun () -> run "(Api.SpanProbe()).Combine \"x\" [256]" |> ignore)) |> ignore
        let different = run """let xs = [1;2]
(Api.SpanProbe.Width xs, Api.SpanProbe.Result xs, Api.SpanProbe.Constrained xs, Api.SpanProbe.Default xs)"""
        Assert.That(different,Is.EqualTo("(11, 13, 15, 18)"))
