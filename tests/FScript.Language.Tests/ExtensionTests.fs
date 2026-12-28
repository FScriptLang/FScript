namespace FScript.Language.Tests

open System.IO
open NUnit.Framework
open FScript.Language

[<TestFixture>]
type ExtensionTests() =
    let evaluate source = Helpers.evalToString source
    let typeError action =
        try
            action () |> ignore
            failwith "Expected a type error"
        with TypeException error -> error

    let imports = Map.ofList [
        "a.fss", "let private hidden (this x: int) = x + 1\nlet bump (this x: int) = x.hidden()\nlet useBump (x: int) = x.bump()"
        "b.fss", "let bump (this x: int) = x + 2"
        "wrapper.fss", "import \"a.fss\" as A\nlet useBump (x: int) = x.bump()"
    ]
    let fromModules source =
        IncludeResolver.parseProgramFromSourceWithIncludesResolver
            (Path.GetTempPath()) (Path.Combine(Path.GetTempPath(), "main.fss")) source (fun path -> imports.TryFind(Path.GetFileName path))
        |> TypeInfer.inferProgram |> Eval.evalProgram |> Pretty.valueToString

    [<TestCase("let bad x (this y: int) = x")>]
    [<TestCase("let bad (this x) = x")>]
    [<TestCase("let bad = fun (this x: int) -> x")>]
    [<TestCase("let bad x =\n    let nested (this y: int) = y\n    x")>]
    member _.``Receiver marker requires an explicit first top-level parameter`` source =
        Assert.Throws<ParseException>(System.Action(fun () -> Helpers.parse source |> ignore)) |> ignore

    [<TestCase("let this = 3\nlet id (this: int) = this\nid this", "3")>]
    [<TestCase("let plus (this x: int) y = x+y\nlet plus (this x: float) y = x+y\n(1).plus 2", "3")>]
    [<TestCase("let rec down (this x: int) = if x=0 then x else (x-1).down()\n(3).down()", "0")>]
    [<TestCase("let next (this x: int) () = x+1\n(2).next().next()", "4")>]
    [<TestCase("let times (this x: int) = fun y -> x*y\n(3).times() 4", "12")>]
    [<TestCase("type R = { X: int }\nlet read (this r: R) = r.X\nlet r = { X = 5 }\nr.read()", "5")>]
    [<TestCase("let get x = x.value\nget {| value = 5 |}", "5")>]
    [<TestCase("let r = {| value = fun () -> 5 |}\nr.value()", "5")>]
    member _.``Extensions preserve ordinary parameter application and field behavior`` (source, expected: string) =
        Assert.That(evaluate source, Is.EqualTo(expected))

    [<TestCase(true)>]
    [<TestCase(false)>]
    member _.``Exact receiver wins in either order and generic callers keep their static target`` (genericFirst: bool) =
        let generic = "let kind (this x: Box<'a>) = \"generic\""
        let specific = "let kind (this x: Box<int>) = \"int\""
        let first, second = if genericFirst then generic, specific else specific, generic
        let source =
            String.concat "\n"
                [ "type Box<'item> = Box of 'item"
                  first
                  second
                  "let describe (x: Box<'a>) = x.kind()"
                  "let a = Box 42"
                  "let b = Box \"hello\""
                  "(a.kind(), b.kind(), describe a)" ]
        Assert.That(evaluate source, Is.EqualTo("(\"int\", \"generic\", \"generic\")"))

    [<TestCase("let bump (this x: int) = x\n(1).bump", "requires invocation")>]
    [<TestCase("let bump (this x: int) = x\nbump 1", "Unbound")>]
    [<TestCase("let bump (this x: int) y = x\nlet bump (this x: int) = x", "Duplicate extension")>]
    [<TestCase("type R = { value: int }\nlet value (this r: R) = 2\nlet r = { value = 1 }\nr.value", "Ambiguous")>]
    [<TestCase("let call (x: int) = x.bump()\nlet bump (this x: int) = x", "Field access")>]
    [<TestCase("type private D = D of int\nlet get (this D x) = x", "private")>]
    member _.``Invalid extension uses fail during inference`` (source, message: string) =
        let error = typeError (fun () -> Helpers.infer source |> ignore)
        Assert.That(error.Message, Does.Contain(message).IgnoreCase)

    [<Test>]
    member _.``Dot calls bind the declaration and evaluate a captured receiver once`` () =
        let mutable calls = 0
        let factory =
            { Name = "make"; RequiredPermissions = HostPermissions.None
              Arity = 1; Scheme = Forall([], TFun(TUnit, TInt))
              Impl = fun _ _ -> calls <- calls + 1; VInt 2L }
        let source = "let times (this x: int) k = x*k\nlet f = make().times\nf 2 + f 3"
        match Helpers.evalWithExterns [factory] source with
        | VInt 10L -> Assert.That(calls, Is.EqualTo(1))
        | other -> Assert.Fail(Pretty.valueToString other)

    [<Test>]
    member _.``A private override affects later local calls only`` () =
        let source = """import "a.fss" as First
import "a.fss" as Second
let before (x: int) = x.bump()
let private bump (this x: int) = x + 5
before 1 + (1).bump() + Second.useBump 1"""
        Assert.That(fromModules source, Is.EqualTo("10"))

    [<TestCase("import \"a.fss\" as A\n(1).hidden()")>]
    [<TestCase("import \"a.fss\" as A\nA.bump 1")>]
    [<TestCase("import \"wrapper.fss\" as W\n(1).bump()")>]
    member _.``Private qualified and transitive access is unavailable`` source =
        Assert.Throws<TypeException>(System.Action(fun () -> fromModules source |> ignore)) |> ignore

    [<Test>]
    member _.``Distinct imports conflict at the second import without a call`` () =
        let source = "import \"a.fss\" as A\nimport \"b.fss\" as B"
        let error = typeError (fun () -> fromModules source |> ignore)
        Assert.That(error.Message, Does.Contain("Conflicting imports"))
        Assert.That(error.Span.Start.Line, Is.EqualTo(2))

    [<Test>]
    member _.``Failed interactive declarations preserve the original extension`` () =
        let submit session source = Interactive.submit session (Helpers.parse source)
        let first = submit (Interactive.create []) "let bump (this x: int) = x+1"
        Assert.Throws<TypeException>(System.Action(fun () -> submit first.Session "let bump (this x: int) = 99" |> ignore)) |> ignore
        let next = submit first.Session "(2).bump()"
        Assert.That(Pretty.valueToString next.State.LastValue, Is.EqualTo("3"))

    [<Test>]
    member _.``Imported named calls respect private declarations and public defaults`` () =
        let script = "let private hidden x (factor: int = 2) = x*factor\nlet scale x (factor: int = 2) = hidden x (factor => factor)"
        let run body =
            IncludeResolver.parseProgramFromSourceWithIncludesResolver
                (Path.GetTempPath()) (Path.Combine(Path.GetTempPath(), "main.fss"))
                ("import \"functions.fss\" as F\n" + body) (fun _ -> Some script)
            |> TypeInfer.inferProgram |> Eval.evalProgram |> Pretty.valueToString
        Assert.That(run "(F.scale 3, F.scale 3 (factor => 7))", Is.EqualTo("(6, 21)"))
        typeError (fun () -> run "F.hidden 3 (factor => 7)") |> ignore
