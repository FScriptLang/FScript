namespace FScript.Language.Tests

open System
open System.IO
open NUnit.Framework
open FsUnit
open FScript.Language

[<TestFixture>]
type IncludeResolverTests () =
    let withTempDir (test: string -> 'a) =
        let path = Path.Combine(Path.GetTempPath(), $"fscript-include-tests-{Guid.NewGuid():N}")
        Directory.CreateDirectory(path) |> ignore
        try
            test path
        finally
            if Directory.Exists(path) then
                Directory.Delete(path, true)

    let skipSymlinkTest (ex: exn) =
        Assert.Inconclusive($"Symlink creation is not available in this environment: {ex.Message}")

    let createFileSymlinkOrInconclusive linkPath targetPath =
        try
            File.CreateSymbolicLink(linkPath, targetPath) |> ignore
        with
        | :? PlatformNotSupportedException as ex -> skipSymlinkTest ex
        | :? UnauthorizedAccessException as ex -> skipSymlinkTest ex
        | :? IOException as ex -> skipSymlinkTest ex

    [<Test>]
    member _.``Import resolver expands imports once`` () =
        withTempDir (fun dir ->
            let commonPath = Path.Combine(dir, "common.fss")
            let aPath = Path.Combine(dir, "a.fss")
            let bPath = Path.Combine(dir, "b.fss")
            let mainPath = Path.Combine(dir, "main.fss")

            File.WriteAllText(commonPath, "let common = 40")
            File.WriteAllText(aPath, "import \"common.fss\" as Common\nlet a = 1")
            File.WriteAllText(bPath, "import \"common.fss\" as Common\nlet b = 2")
            File.WriteAllText(mainPath, "import \"a.fss\" as A\nimport \"b.fss\" as B\nlet total = A.a + B.b")

            let program = IncludeResolver.parseProgramFromFile dir mainPath
            let lets =
                program
                |> List.choose (function | SLet(name, _, _, _, _, _, _) -> Some name | _ -> None)
            lets |> should contain "total"
            lets |> List.filter (fun name -> name.EndsWith(".common", StringComparison.Ordinal)) |> List.length |> should equal 1)

    [<Test>]
    member _.``Import resolver detects import cycles`` () =
        withTempDir (fun dir ->
            let aPath = Path.Combine(dir, "a.fss")
            let bPath = Path.Combine(dir, "b.fss")
            let mainPath = Path.Combine(dir, "main.fss")

            File.WriteAllText(aPath, "import \"b.fss\" as B\nlet a = 1")
            File.WriteAllText(bPath, "import \"a.fss\" as A\nlet b = 1")
            File.WriteAllText(mainPath, "import \"a.fss\" as A\nlet x = 1")

            let mutable err : ParseError option = None
            try
                IncludeResolver.parseProgramFromFile dir mainPath |> ignore
                Assert.Fail("Expected import cycle parse failure")
            with
            | ParseException parseError ->
                err <- Some parseError
            match err with
            | Some parseError -> parseError.Message |> should contain "Import cycle detected"
            | None -> Assert.Fail("Expected ParseException"))

    [<Test>]
    member _.``Import resolver blocks paths outside root`` () =
        withTempDir (fun dir ->
            let externalFile = Path.Combine(Path.GetTempPath(), $"fscript-include-external-{Guid.NewGuid():N}.fss")
            try
                File.WriteAllText(externalFile, "let outside = 1")
                let mainPath = Path.Combine(dir, "main.fss")
                File.WriteAllText(mainPath, "import \"../" + Path.GetFileName(externalFile) + "\" as Outside\nlet x = 1")
                let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
                act |> should throw typeof<ParseException>
            finally
                if File.Exists(externalFile) then
                    File.Delete(externalFile))

    [<Test>]
    member _.``Import resolver blocks symlink paths outside root`` () =
        withTempDir (fun dir ->
            let externalFile = Path.Combine(Path.GetTempPath(), $"fscript-include-external-{Guid.NewGuid():N}.fss")
            try
                File.WriteAllText(externalFile, "let outside = 1")
                let linkedPath = Path.Combine(dir, "linked.fss")
                createFileSymlinkOrInconclusive linkedPath externalFile
                let mainPath = Path.Combine(dir, "main.fss")
                File.WriteAllText(mainPath, "import \"linked.fss\" as Linked\nlet x = 1")
                let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
                act |> should throw typeof<ParseException>
            finally
                if File.Exists(externalFile) then
                    File.Delete(externalFile))

    [<Test>]
    member _.``Import resolver rejects non fss extension`` () =
        withTempDir (fun dir ->
            let txtPath = Path.Combine(dir, "shared.txt")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(txtPath, "let x = 1")
            File.WriteAllText(mainPath, "import \"shared.txt\" as Shared\nlet y = 1")
            let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import parse errors report offending file`` () =
        withTempDir (fun dir ->
            let badPath = Path.Combine(dir, "bad.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(badPath, "let = 1")
            File.WriteAllText(mainPath, "import \"bad.fss\" as Bad\nlet x = 1")

            let mutable err : ParseError option = None
            try
                IncludeResolver.parseProgramFromFile dir mainPath |> ignore
                Assert.Fail("Expected parse failure from included file")
            with
            | ParseException parseError ->
                err <- Some parseError
            match err with
            | Some parseError ->
                parseError.Span.Start.File |> should equal (Some (Path.GetFullPath badPath))
            | None -> Assert.Fail("Expected ParseException"))

    [<Test>]
    member _.``Import resolver rejects module declarations in imported files`` () =
        withTempDir (fun dir ->
            let helperPath = Path.Combine(dir, "helper.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(helperPath, "module Root\nlet x = 1")
            File.WriteAllText(mainPath, "import \"helper.fss\" as Helper\nlet ok = 1")
            let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import resolver uses explicit alias namespace`` () =
        withTempDir (fun dir ->
            let helperPath = Path.Combine(dir, "helper.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(helperPath, "let add1 x = x + 1")
            File.WriteAllText(mainPath, "import \"helper.fss\" as H\nlet value = H.add1 41")
            let program = IncludeResolver.parseProgramFromFile dir mainPath
            let names =
                program
                |> List.choose (function
                    | SLet(name, _, _, _, _, _, _) -> Some name
                    | _ -> None)
            names |> List.exists (fun name -> name.EndsWith(".add1", StringComparison.Ordinal)) |> should equal true
            names |> should contain "value")

    [<Test>]
    member _.``Import resolver enforces import then code ordering`` () =
        withTempDir (fun dir ->
            let helperPath = Path.Combine(dir, "helper.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(helperPath, "let x = 1\nimport \"other.fss\" as Other")
            File.WriteAllText(mainPath, "import \"helper.fss\" as Helper\nlet ok = 1")
            let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import resolver can parse in-memory main source with on-disk imports`` () =
        withTempDir (fun dir ->
            let helperPath = Path.Combine(dir, "_protocol.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(helperPath, "type ActionContext = { Name: string }\n")

            let source =
                "import \"_protocol.fss\" as Proto\n"
                + "let defaults (context: Proto.ActionContext) = context.Name\n"

            let program = IncludeResolver.parseProgramFromSourceWithIncludes dir mainPath source
            let letNames =
                program
                |> List.choose (function
                    | SLet(name, _, _, _, _, _, _) -> Some name
                    | _ -> None)

            letNames |> should contain "defaults")

    [<Test>]
    member _.``Import resolver can parse in-memory source with resolver-backed imports`` () =
        withTempDir (fun dir ->
            let mainPath = Path.Combine(dir, "main.fss")
            let sharedPath = Path.Combine(dir, "shared.fss")
            let source = "import \"shared.fss\" as Shared\nlet value = Shared.increment 1\n"
            let resolve path =
                if String.Equals(path, sharedPath, StringComparison.OrdinalIgnoreCase) then
                    Some "let increment x = x + 1"
                else
                    None

            let program =
                IncludeResolver.parseProgramFromSourceWithIncludesResolver
                    dir
                    mainPath
                    source
                    resolve

            let names =
                program
                |> List.choose (function
                    | SLet(name, _, _, _, _, _, _) -> Some name
                    | _ -> None)

            names |> should contain "value")

    [<Test>]
    member _.``Import resolver reports unresolved imports from resolver`` () =
        withTempDir (fun dir ->
            let mainPath = Path.Combine(dir, "main.fss")
            let source = "import \"missing.fss\" as Missing\nlet value = Missing.any"
            let act () =
                IncludeResolver.parseProgramFromSourceWithIncludesResolver
                    dir
                    mainPath
                    source
                    (fun _ -> None)
                |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import resolver rejects invalid alias`` () =
        withTempDir (fun dir ->
            let helperPath = Path.Combine(dir, "bad-name.fss")
            let mainPath = Path.Combine(dir, "main.fss")
            File.WriteAllText(helperPath, "let add1 x = x + 1")
            File.WriteAllText(mainPath, "import \"bad-name.fss\" as 1Bad\nlet value = 1")
            let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import resolver rejects duplicate aliases`` () =
        withTempDir (fun dir ->
            let leftDir = Path.Combine(dir, "left")
            let rightDir = Path.Combine(dir, "right")
            Directory.CreateDirectory(leftDir) |> ignore
            Directory.CreateDirectory(rightDir) |> ignore

            let helperLeft = Path.Combine(leftDir, "helper.fss")
            let helperRight = Path.Combine(rightDir, "helper.fss")
            let mainPath = Path.Combine(dir, "main.fss")

            File.WriteAllText(helperLeft, "let x = 1")
            File.WriteAllText(helperRight, "let y = 2")
            File.WriteAllText(mainPath, "import \"left/helper.fss\" as Helper\nimport \"right/helper.fss\" as Helper\nlet total = Helper.x")

            let act () = IncludeResolver.parseProgramFromFile dir mainPath |> ignore
            act |> should throw typeof<ParseException>)

    [<Test>]
    member _.``Import inference resolves qualified type annotation to imported type`` () =
        withTempDir (fun dir ->
            let commonPath = Path.Combine(dir, "common.fss")
            let mainPath = Path.Combine(dir, "main.fss")

            File.WriteAllText(commonPath, "type ProjectInfo = { Name: string; Language: string }\nlet describe_project (project: ProjectInfo) = project.Name")
            File.WriteAllText(mainPath, "import \"common.fss\" as Common\nlet summary (project: Common.ProjectInfo) = Common.describe_project project\nsummary { Name = \"Terrabuild\"; Language = \"F#\" }")

            let program = IncludeResolver.parseProgramFromFile dir mainPath
            let typed = TypeInfer.inferProgram program
            match typed |> List.last with
            | TypeInfer.TSExpr expr -> expr.Type |> should equal TString
            | _ -> Assert.Fail("Expected expression"))

    member private _.PrivacyProgram body =
        withTempDir (fun dir ->
            let people = """type private Status = | Active | Former
type private Secret = { Code: int }
type Person =
    { Name: string
      private Age: int }
let private (offset, status) = (2, Active)
let private secret = { Code = 40 }
let rec private count n = if n = 0 then offset else count (n - 1)
let create name = { Name = name; Age = secret.Code + count 1 }
let age (p: Person) = p.Age
let example = create "test"
let active = match status with | Active -> true | Former -> false"""
            File.WriteAllText(Path.Combine(dir, "people.fss"), people)
            let source = "import \"people.fss\" as People\nlet p = People.create \"Ada\"\n" + body
            let program = IncludeResolver.parseProgramFromSourceWithIncludes dir (Path.Combine(dir,"main.fss")) source
            program |> TypeInfer.inferResolvedProgram |> ignore
            program |> TypeInfer.inferProgram |> Eval.evalProgram |> Pretty.valueToString)

    [<Test>]
    member this.``Private helpers remain available and public updates preserve hidden fields`` () =
        let result = this.PrivacyProgram """let getName x = x.Name
let renamed = { p with Name = "Bob" }
(getName renamed, People.age renamed, renamed)"""
        result |> should equal "(\"Bob\", 42, { Name = \"Bob\" })"

    [<Test>]
    member this.``Private field identity is independent of unrelated records and public case names`` () =
        let result = this.PrivacyProgram """type Other = { Age: int }
type PublicStatus = | Active
let getAge x = x.Age
(People.example.Name, People.active, getAge { Age = 5 }, Active)"""
        result |> should equal "(\"test\", true, 5, Active)"

    [<Test>]
    member this.``Explicit public structural readers accept protected records`` () =
        this.PrivacyProgram """let read (x: {| Name: string |}) = x.Name
(read p, p |> read)""" |> should equal "(\"Ada\", \"Ada\")"

    [<Test>]
    member _.``Local field constraints can read a private field without printing it`` () =
        let declaration = "type Person = { Name: string; private Age: int }\n"
        Helpers.evalToString (declaration + """let read x = x.Age
let p = { Name = "Ada"; Age = 42 }
(read p, p)""") |> should equal "(42, { Name = \"Ada\" })"
        let forge () = Helpers.infer (declaration + """let p: Person = {| Name = "Ada"; Age = 42 |}""") |> ignore
        forge |> should throw typeof<TypeException>

    [<TestCase("People.age {| Name = \"Bob\" |}")>]
    [<TestCase("let forged: People.Person = {| Name = \"Bob\" |}")>]
    [<TestCase("People.offset")>]
    [<TestCase("People.example.Age")>]
    [<TestCase("let f (x: {| Age: int |}) = x.Age\nf p")>]
    [<TestCase("type Copy = { Name: string; Age: int }\nPeople.age { Name = \"Bob\"; Age = 0 }")>]
    [<TestCase("People.count 1")>]
    [<TestCase("nameof People.secret")>]
    [<TestCase("typeof People.Secret")>]
    [<TestCase("let f (x: People.Secret) = 1")>]
    [<TestCase("Active")>]
    [<TestCase("People.Status.Active")>]
    [<TestCase("p.Age")>]
    [<TestCase("{ p with Age = 0 }")>]
    [<TestCase("{| p with Age = 0 |}")>]
    [<TestCase("{ Name = \"Bob\"; Age = 0 }")>]
    [<TestCase("People.age {| Name = \"Bob\"; Age = 0 |}")>]
    [<TestCase("let read x = x.Age\nread p")>]
    [<TestCase("match p with | { Age = a } -> a | _ -> 0")>]
    member this.``Private names and fields cannot be recovered by importers`` source =
        let act () = this.PrivacyProgram source |> ignore
        act |> should throw typeof<TypeException>

    [<TestCase("let leak = { Code = 1 }")>]
    [<TestCase("let leak: Secret = {| Code = 1 |}")>]
    [<TestCase("let leak x = Some [{ Code = x }]")>]
    [<TestCase("let leak (x: Secret) = x.Code")>]
    [<TestCase("type Wrapper = { Item: Secret }")>]
    member _.``Private types cannot escape public signatures`` source =
        let act () = Parser.parseProgram ("type private Secret = { Code: int }\n" + source) |> TypeInfer.inferProgram |> ignore
        act |> should throw typeof<TypeException>

    [<TestCase("[<export>] let private x = 1")>]
    [<TestCase("let f x =\n    let private y = x\n    y")>]
    member _.``Private modifiers reject exports and local declarations`` source =
        let act () = Parser.parseProgram source |> ignore
        act |> should throw typeof<ParseException>


    [<Test>]
    member _.``Private groups stay hidden across repeated and transitive imports`` () =
        withTempDir (fun dir ->
            let common = """let rec private even x = if x = 0 then true else odd (x - 1)
and odd x = if x = 0 then false else even (x - 1)
let check x = even x"""
            File.WriteAllText(Path.Combine(dir,"common.fss"), common)
            File.WriteAllText(Path.Combine(dir,"middle.fss"), "import \"common.fss\" as Inner\nlet check = Inner.check")
            let parse body =
                let imports = "import \"middle.fss\" as Middle\nimport \"common.fss\" as A\nimport \"./common.fss\" as B\n"
                IncludeResolver.parseProgramFromSourceWithIncludes dir (Path.Combine(dir,"main.fss")) (imports + body)
                |> TypeInfer.inferProgram
            parse "(A.check 2, B.check 1, Middle.check 0)" |> Eval.evalProgram |> Pretty.valueToString |> should equal "(true, false, true)"
            for call in ["A.even 1"; "B.odd 2"; "__imp2.even 1"] do
                (fun () -> parse call |> ignore) |> should throw typeof<TypeException>)

    [<Test>]
    member _.``Private recursive generic types and bounded integers stay local`` () =
        let declarations = """type private Small = 0..10
type rec private Node<'a> = { Value: 'a; Next: Node<'a> option }
let private node = { Value = 4; Next = None }
let private count: Small = 1
"""
        Helpers.evalToString (declarations + "node.Value") |> should equal "4"
        for name in ["count"; "node"] do
            let leak = declarations + "let leak = " + name
            (fun () -> Helpers.infer leak |> ignore) |> should throw typeof<TypeException>

    [<Test>]
    member _.``Recursive type groups keep their identity and privacy across file imports`` () =
        withTempDir (fun dir ->
            let declarations = """type rec private Expr = | Number of int | Call of Args
and Args = { Items: Expr list }
let private build n = Call { Items = [Number n] }
let answer n = match build n with | Call { Items = Number x :: _ } -> x | _ -> 0
"""
            File.WriteAllText(Path.Combine(dir,"group.fss"), declarations)
            let parse body =
                IncludeResolver.parseProgramFromSourceWithIncludes dir (Path.Combine(dir,"main.fss")) ("import \"group.fss\" as Api\n" + body)
                |> TypeInfer.inferProgram
            parse "Api.answer 42" |> Eval.evalProgram |> Pretty.valueToString |> should equal "42"
            (fun () -> parse "let leak (x: Api.Args) = x" |> ignore) |> should throw typeof<TypeException>)
