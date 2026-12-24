namespace FScript.Runtime.Tests

open NUnit.Framework
open FScript.Language
open FScript.Runtime

[<TestFixture>]
type ExportMetadataTests() =
    let registration = HostInterop.ofExterns []

    [<Test>]
    member _.``Inspection returns typed static metadata without executing top level code`` () =
        let exports = ScriptHost.inspectSourceWithRegistration registration """
type Cacheability = Never | Remote
type Flag = Dispatch | Cache of Cacheability
[<export([Dispatch; Cache Never])>]
let dispatch context = context
raise "must not execute"
"""
        let exported = List.exactlyOne exports
        Assert.That(exported.Name, Is.EqualTo("dispatch"))
        Assert.That(exported.Signature.Value.ParameterNames, Is.EqualTo(["context"]))
        Assert.That((match exported.Metadata with Some(VList [VUnionCase("Flag", "Dispatch", None); VUnionCase("Flag", "Cache", Some(VUnionCase("Cacheability", "Never", None)))]) -> true | _ -> false), Is.True)
        Assert.That(exported.MetadataType, Is.EqualTo(Some(TList(TNamed "Flag"))))
        Assert.That(exported.Span.Start.Line, Is.EqualTo(5))

    [<Test>]
    member _.``Loaded exports carry metadata independently of final expression`` () =
        let loaded = ScriptHost.loadSourceWithRegistration registration """
[<export({ Name = "build"; Values = [1; 2]; Pair = (true, -2.5); Optional = Some "ok" })>]
let build context = context
42
"""
        Assert.That((match loaded.LastValue with VInt 42L -> true | _ -> false), Is.True)
        match (List.exactlyOne loaded.Exports).Metadata with
        | Some(VRecord fields) -> Assert.That((match fields.["Values"] with VList [VInt 1L; VInt 2L] -> true | _ -> false), Is.True)
        | _ -> Assert.Fail("Expected record metadata")

    [<TestCase("[<export>] let run x = x")>]
    [<TestCase("[<export>]\nlet run x = x")>]
    [<TestCase("[<export([])>]\nlet run x = x")>]
    [<TestCase("[<export([])>] let run x = x")>]
    member _.``Bare exports and empty lists require no host expected type`` source =
        Assert.That(ScriptHost.inspectSourceWithRegistration registration source |> List.length, Is.EqualTo(1))

    [<TestCase("flags")>]
    [<TestCase("getFlags ()")>]
    [<TestCase("1 + 2")>]
    [<TestCase("if true then [] else []")>]
    [<TestCase("fun x -> x")>]
    [<TestCase("nameof run")>]
    [<TestCase("$\"hello\"")>]
    member _.``Executable syntax cannot occur in metadata`` metadata =
        Assert.Throws<ParseException>(System.Action(fun () ->
            ScriptHost.inspectSourceWithRegistration registration ($"[<export({metadata})>] let run x = x") |> ignore)) |> ignore

    [<TestCase("[1; true]")>]
    [<TestCase("Unknown")>]
    [<TestCase("Some")>]
    [<TestCase("None 1")>]
    [<TestCase("Factory 1")>]
    member _.``Metadata checks types and resolves only union constructors`` metadata =
        Assert.Throws<TypeException>(System.Action(fun () ->
            ScriptHost.inspectSourceWithRegistration registration ($"let Factory x = x\n[<export({metadata})>] let run x = x") |> ignore)) |> ignore

    [<Test>]
    member _.``Constructors in imported module metadata retain their identity`` () =
        let program = FScript.parseSourceWithIncludesResolver "/tmp" "/tmp/main.fss" "import \"child.fss\" as Child" (fun path ->
            if path.EndsWith("child.fss") then Some "type Flag = Enabled\n[<export([Enabled])>] let run x = x" else None)
        let exported = ScriptHost.inspectProgramWithRegistration registration program |> List.exactlyOne
        Assert.That(exported.Name, Does.EndWith(".run"))
        Assert.That((match exported.Metadata with Some(VList [VUnionCase(name, "Enabled", None)]) -> name = exported.Name.Replace(".run", ".Flag") | _ -> false), Is.True)

    [<Test>]
    member _.``Recursive exports share static metadata across the group`` () =
        let exports = ScriptHost.inspectSourceWithRegistration registration """
[<export("group")>]
let rec even n = if n = 0 then true else odd (n - 1)
and odd n = if n = 0 then false else even (n - 1)
"""
        Assert.That(exports |> List.map _.Name, Is.EqualTo(["even"; "odd"]))
        Assert.That(exports |> List.forall (fun exported -> match exported.Metadata with Some(VString "group") -> true | _ -> false), Is.True)

    [<Test>]
    member _.``Static export metadata supports the minimum hexadecimal integer`` () =
        let source = "[<export(-$8000_0000_0000_0000)>] let run x = x"
        let exported = ScriptHost.inspectSourceWithRegistration registration source |> List.exactlyOne
        match exported.Metadata with
        | Some(VInt n) -> Assert.That(n, Is.EqualTo(System.Int64.MinValue))
        | _ -> Assert.Fail("Expected integer metadata")
