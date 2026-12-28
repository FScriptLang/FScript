namespace FScript.Language.Tests

open NUnit.Framework
open FsUnit
open FScript.Language
open FScript.Runtime

[<TestFixture>]
type EvalTests () =
    let assertInt expected actual =
        match actual with
        | VInt v -> v |> should equal expected
        | _ -> Assert.Fail("Expected int value")

    let assertFloat expected actual =
        match actual with
        | VFloat v -> v |> should equal expected
        | _ -> Assert.Fail("Expected float value")

    let assertBool expected actual =
        match actual with
        | VBool v -> v |> should equal expected
        | _ -> Assert.Fail("Expected bool value")

    let assertListInt expected actual =
        match actual with
        | VList values ->
            let ints =
                values
                |> List.map (function | VInt i -> i | _ -> -1L)
            ints |> should equal expected
        | _ -> Assert.Fail("Expected int list value")

    [<TestCase("List.length (List.distinct (List.init 10000 (fun i -> i)))",10000L)>]
    [<TestCase("List.length (List.distinctBy (fun i -> i % 5000) (List.init 10000 (fun i -> i)))",5000L)>]
    [<TestCase("List.length (List.groupBy (fun i -> i) (List.init 10000 (fun i -> i)))",10000L)>]
    [<TestCase("List.length (List.countBy (fun i -> i % 5000) (List.init 10000 (fun i -> i)))",5000L)>]
    member _.``Keyed collections support many different scalar keys`` (source:string,expected:int64) =
        Helpers.eval source |> assertInt expected

    [<Test>]
    member _.``Stable merge resumes a suspended list comparator``() =
        let host = { Permissions = FScript.Language.HostPermissions.All; RootDirectory = System.IO.Directory.GetCurrentDirectory(); DeniedPathGlobs = [] }
        let source = """let compare x y =
    Task.await (Task.delay 1)
    x % 2 - y % 2
List.sortWith compare [3;2;1;4]"""
        Helpers.evalWithExterns (Registry.all host) source |> Pretty.valueToString
        |> should equal "[2;4;3;1]"

    [<Test>]
    member _.``Evaluates arithmetic precedence`` () =
        Helpers.eval "1 + 2 * 3" |> assertInt 7L

    [<Test>]
    member _.``Evaluates numeric operators`` () =
        Helpers.eval "7 - 2" |> assertInt 5L
        Helpers.eval "2 * 3" |> assertInt 6L
        Helpers.eval "8 / 2" |> assertInt 4L
        Helpers.eval "7 % 4" |> assertInt 3L

    [<Test>]
    member _.``Evaluates float arithmetic`` () =
        Helpers.eval "1.5 + 2.5" |> assertFloat 4.0

    [<Test>]
    member _.``Evaluates lists and append`` () =
        Helpers.eval "[1;2] @ [3]" |> assertListInt [ 1L; 2L; 3L ]
        Helpers.eval "1 :: [2;3]" |> assertListInt [ 1L; 2L; 3L ]

    [<Test>]
    member _.``Evaluates integer ranges`` () =
        Helpers.eval "[1..5]" |> assertListInt [ 1L; 2L; 3L; 4L; 5L ]
        Helpers.eval "[5..1]" |> assertListInt [ 5L; 4L; 3L; 2L; 1L ]
        Helpers.eval "[3..3]" |> assertListInt [ 3L ]

    [<Test>]
    member _.``Evaluates tuples and records`` () =
        match Helpers.eval "(1, true)" with
        | VTuple [ VInt 1L; VBool true ] -> ()
        | _ -> Assert.Fail("Expected tuple value")
        Helpers.eval "type Person = { Name: string; Age: int }\n{ Name = \"a\"; Age = 42 }.Age" |> assertInt 42L

    [<Test>]
    member _.``Evaluates tuple let bindings`` () =
        match Helpers.eval "let (a, b) = (1, 2)\na + b" with
        | VInt 3L -> ()
        | _ -> Assert.Fail("Expected 3")

        match Helpers.eval "(let (left, right) = (10, 3)\n    left - right\n)" with
        | VInt 7L -> ()
        | _ -> Assert.Fail("Expected 7")

    [<Test>]
    member _.``Raises when let tuple pattern does not match`` () =
        let act () = Helpers.eval "let (1, value) = (2, 3)\nvalue" |> ignore
        act |> should throw typeof<EvalException>

    [<Test>]
    member _.``Evaluates map literals`` () =
        match Helpers.eval "{ [\"a\"] = 1; [\"b\"] = 2 }" with
        | VMap m ->
            m.Count |> should equal 2
            match m.[MKString "a"] with
            | VInt 1L -> ()
            | _ -> Assert.Fail("Expected key a to map to 1")
            match m.[MKString "b"] with
            | VInt 2L -> ()
            | _ -> Assert.Fail("Expected key b to map to 2")
        | _ -> Assert.Fail("Expected map value")

    [<Test>]
    member _.``Evaluates int bool and union map lookup`` () =
        let cases =
            [ "{ [1] = 2 }[1]", 2L
              "{ [true] = 3 }[true]", 3L
              "type Color = | Red | Blue\n{ [Red] = 4 }[Red]", 4L ]
        for source, expected in cases do
            match Helpers.eval source with
            | VOption(Some(VInt actual)) -> actual |> should equal expected
            | _ -> Assert.Fail("Expected matching map value")

    [<Test>]
    member _.``Matches bool and union map keys`` () =
        let cases =
            [ "match { [true] = 7 } with | { [true] = value } -> value | _ -> 0", 7L
              "type Color = | Red | Blue\nmatch { [Red] = 8 } with | { [Red] = value } -> value | _ -> 0", 8L ]
        for source, expected in cases do
            match Helpers.eval source with
            | VInt actual -> actual |> should equal expected
            | _ -> Assert.Fail("Expected matched map value")

    [<Test>]
    member _.``Union map keys retain their type identity`` () =
        let source = "type First = | Shared\ntype Second = | Shared\n{ [First.Shared] = 1 }"
        match Helpers.eval source with
        | VMap entries ->
            entries.ContainsKey(MKUnionCase("First", "Shared")) |> should equal true
            entries.ContainsKey(MKUnionCase("Second", "Shared")) |> should equal false
        | _ -> Assert.Fail("Expected union-keyed map")

    [<Test>]
    member _.``Evaluates map literals with duplicate keys as last-wins`` () =
        match Helpers.eval "{ [\"a\"] = 1; [\"a\"] = 2 }" with
        | VMap m ->
            m.Count |> should equal 1
            match m.[MKString "a"] with
            | VInt 2L -> ()
            | _ -> Assert.Fail("Expected key a to map to 2")
        | _ -> Assert.Fail("Expected map value")

    [<Test>]
    member _.``Evaluates empty map literal`` () =
        match Helpers.eval "{}" with
        | VMap m -> m.Count |> should equal 0
        | _ -> Assert.Fail("Expected empty map value")

    [<Test>]
    member _.``Evaluates map literal spread with left precedence`` () =
        match Helpers.eval "let tail = { [\"a\"] = 2; [\"b\"] = 3 }\n{ [\"a\"] = 1; ..tail }" with
        | VMap m ->
            m.Count |> should equal 2
            match m.[MKString "a"] with
            | VInt 1L -> ()
            | _ -> Assert.Fail("Expected key a to map to 1")
            match m.[MKString "b"] with
            | VInt 3L -> ()
            | _ -> Assert.Fail("Expected key b to map to 3")
        | _ -> Assert.Fail("Expected map value")

    [<Test>]
    member _.``Evaluates map indexer lookup as option`` () =
        match Helpers.eval "let m = { [\"a\"] = 1 }\nm[\"a\"]" with
        | VOption (Some (VInt 1L)) -> ()
        | _ -> Assert.Fail("Expected Some 1 from map indexer")

        match Helpers.eval "let m = { [\"a\"] = 1 }\nm[\"b\"]" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for missing map key")

    [<Test>]
    member _.``Evaluates list indexer lookup as option`` () =
        match Helpers.eval "[1;2;3][0]" with
        | VOption (Some (VInt 1L)) -> ()
        | _ -> Assert.Fail("Expected Some 1 from list indexer")

        match Helpers.eval "[1;2;3][2]" with
        | VOption (Some (VInt 3L)) -> ()
        | _ -> Assert.Fail("Expected Some 3 from list indexer")

        match Helpers.eval "[1;2;3][3]" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for out-of-range list index")

        match Helpers.eval "[1;2;3][0 - 1]" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for negative list index")

    [<Test>]
    member _.``Accepts int keyed map indexer lookup`` () =
        match Helpers.eval "let m = { [1] = 42 }\nm[1]" with
        | VOption(Some(VInt 42L)) -> ()
        | _ -> Assert.Fail("Expected int-keyed lookup")

    [<Test>]
    member _.``Rejects non-int list indexer lookup`` () =
        let act () = Helpers.eval "[1;2;3][\"0\"]" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Rejects indexer on non-list non-map values`` () =
        let act () = Helpers.eval "1[0]" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Rejects map append via append operator`` () =
        let act () = Helpers.eval "{ [\"a\"] = 1 } @ { [\"b\"] = 2 }" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Evaluates record copy-update immutably`` () =
        Helpers.eval "type Person = { Name: string; Age: int }\nlet p = { Name = \"a\"; Age = 1 }\nlet p2 = { p with Age = 2 }\np.Age" |> assertInt 1L
        Helpers.eval "type Person = { Name: string; Age: int }\nlet p = { Name = \"a\"; Age = 1 }\nlet p2 = { p with Age = 2 }\np2.Age" |> assertInt 2L

    [<Test>]
    member _.``Evaluates structural record copy-update`` () =
        Helpers.eval "let p = {| Name = \"a\"; Age = 1 |}\nlet p2 = {| p with Age = 2 |}\np.Age" |> assertInt 1L
        Helpers.eval "let p = {| Name = \"a\"; Age = 1 |}\nlet p2 = {| p with Age = 2 |}\np2.Age" |> assertInt 2L

    [<Test>]
    member _.``Evaluates structural record copy-update with new fields`` () =
        match Helpers.eval "let home = {| City = \"Paris\"; Zip = 75000 |}\nlet home = {| home with Name = \"toto\"\n                        Country = \"toto\" |}\nhome.Name" with
        | VString "toto" -> ()
        | _ -> Assert.Fail("Expected structural update to add Name field")

    [<Test>]
    member _.``Evaluates match on list`` () =
        let src = "match [1;2] with\n    | x::xs -> x\n    | [] -> 0"
        Helpers.eval src |> assertInt 1L

    [<Test>]
    member _.``Evaluates match on non-empty list literal pattern`` () =
        let src = "match [1] with\n    | [x] -> x\n    | _ -> 0"
        Helpers.eval src |> assertInt 1L

    [<Test>]
    member _.``Evaluates match on Some with non-empty list literal pattern`` () =
        let src = "match Some [1] with\n    | Some [x] -> x\n    | _ -> 0"
        Helpers.eval src |> assertInt 1L

    [<Test>]
    member _.``Evaluates multiline map fold with match and cons`` () =
        let src =
            "let apply f x = f x\n" +
            "let f value = apply (fun item ->\n" +
            "    match item with\n" +
            "    | \"workspace:*\" -> value :: []\n" +
            "    | _ -> []) value\n" +
            "f \"workspace:*\""
        match Helpers.eval src with
        | VList [ VString "workspace:*" ] -> ()
        | _ -> Assert.Fail("Expected [\"workspace:*\"]")

    [<Test>]
    member _.``Evaluates block with explicit final expression after let`` () =
        let src =
            "let a =\n" +
            "  let f x = x >= 10\n" +
            "  f\n" +
            "a 3"
        match Helpers.eval src with
        | VBool false -> ()
        | _ -> Assert.Fail("Expected a to evaluate as function int -> bool")

    [<Test>]
    member _.``Evaluates option values`` () =
        match Helpers.eval "Some 4" with
        | VOption (Some (VInt 4L)) -> ()
        | _ -> Assert.Fail("Expected Some 4")
        match Helpers.eval "None" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None")

    [<Test>]
    member _.``Evaluates scalar parse and toString builtins`` () =
        match Helpers.eval "Int.tryParse \"42\"" with
        | VOption (Some (VInt 42L)) -> ()
        | _ -> Assert.Fail("Expected Some 42")

        match Helpers.eval "Int.tryParse \"x\"" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for invalid int")

        match Helpers.eval "Float.tryParse \"3.14\"" with
        | VOption (Some (VFloat value)) -> value |> should equal 3.14
        | _ -> Assert.Fail("Expected Some 3.14")

        match Helpers.eval "Float.tryParse \"abc\"" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for invalid float")

        match Helpers.eval "Bool.tryParse \"true\"" with
        | VOption (Some (VBool true)) -> ()
        | _ -> Assert.Fail("Expected Some true")

        match Helpers.eval "Bool.tryParse \"nope\"" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for invalid bool")

        match Helpers.eval "Int.toString 42" with
        | VString "42" -> ()
        | _ -> Assert.Fail("Expected int to string")

        match Helpers.eval "Bool.toString false" with
        | VString "false" -> ()
        | _ -> Assert.Fail("Expected bool to string")

        match Helpers.eval "Float.toString 2.5" with
        | VString value -> value |> should equal "2.5"
        | _ -> Assert.Fail("Expected float to string")

    [<TestCase("", "x", "abc", "abc")>]
    [<TestCase("", "x", "", "")>]
    [<TestCase("a", "", "banana", "bnn")>]
    [<TestCase("aa", "b", "aaaa", "bb")>]
    member _.``String replacement always returns`` (oldValue: string, newValue: string, source: string, expected: string) =
        match Helpers.eval ($"String.replace \"{oldValue}\" \"{newValue}\" \"{source}\"") with
        | VString actual -> Assert.That(actual, Is.EqualTo(expected))
        | _ -> Assert.Fail("Expected a string")

    [<Test>]
    member _.``Evaluates string manipulation builtins`` () =
        match Helpers.eval "String.replace \"world\" \"fscript\" \"hello world\"" with
        | VString "hello fscript" -> ()
        | _ -> Assert.Fail("Expected replaced string")

        match Helpers.eval "let value = \"D/D.csproj\"\nvalue |> String.replace \"\\\"\" \"&quot;\" |> String.replace \"'\" \"&apos;\"" with
        | VString "D/D.csproj" -> ()
        | _ -> Assert.Fail("Expected pipeline-friendly String.replace to preserve unquoted path")

        match Helpers.eval "String.indexOf \"ll\" \"hello\"" with
        | VOption (Some (VInt 2L)) -> ()
        | _ -> Assert.Fail("Expected index Some 2")

        match Helpers.eval "String.indexOf \"zz\" \"hello\"" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for missing index")

        match Helpers.eval "String.toLower \"HeLLo\"" with
        | VString "hello" -> ()
        | _ -> Assert.Fail("Expected lower-cased string")

        match Helpers.eval "String.toUpper \"HeLLo\"" with
        | VString "HELLO" -> ()
        | _ -> Assert.Fail("Expected upper-cased string")

        match Helpers.eval "String.substring 1 3 \"abcdef\"" with
        | VOption (Some (VString "bcd")) -> ()
        | _ -> Assert.Fail("Expected Some substring")

        match Helpers.eval "String.substring 4 8 \"abcdef\"" with
        | VOption None -> ()
        | _ -> Assert.Fail("Expected None for invalid range")

        match Helpers.eval "String.concat \",\" [\"a\";\"b\";\"c\"]" with
        | VString "a,b,c" -> ()
        | _ -> Assert.Fail("Expected joined string")

        match Helpers.eval "String.concat \",\" []" with
        | VString "" -> ()
        | _ -> Assert.Fail("Expected empty string for empty list")

        match Helpers.eval "String.split \",\" \"a,b,c\"" with
        | VList [ VString "a"; VString "b"; VString "c" ] -> ()
        | _ -> Assert.Fail("Expected split string list")

        match Helpers.eval "String.endsWith \".csproj\" \"A/B.csproj\"" with
        | VBool true -> ()
        | _ -> Assert.Fail("Expected true for matching suffix")

        match Helpers.eval "String.endsWith \".fsproj\" \"A/B.csproj\"" with
        | VBool false -> ()
        | _ -> Assert.Fail("Expected false for non-matching suffix")

    [<Test>]
    member _.``Evaluates match on option`` () =
        let src = "match Some 3 with\n    | Some x -> x + 1\n    | None -> 0"
        Helpers.eval src |> assertInt 4L

    [<Test>]
    member _.``Evaluates match on tuple`` () =
        let src = "match (1, true) with\n    | (x, true) -> x\n    | _ -> 0"
        Helpers.eval src |> assertInt 1L

    [<Test>]
    member _.``Evaluates match on record subset pattern`` () =
        let src = "type rec Node = { Value: int; Next: Node option }\nlet n = { Value = 1; Next = None }\nmatch n with\n    | { Value = v } -> v\n    | _ -> 0"
        Helpers.eval src |> assertInt 1L

    [<Test>]
    member _.``Evaluates match on empty map pattern`` () =
        let src = "match {} with\n    | {} -> 0\n    | _ -> 1"
        Helpers.eval src |> assertInt 0L

    [<Test>]
    member _.``Evaluates match on map cons pattern`` () =
        let src = "let m = { [\"b\"] = 2; [\"a\"] = 1 }\nmatch m with\n    | { [k] = v; ..tail } -> (k, v, tail)\n    | {} -> (\"\", 0, {})"
        match Helpers.eval src with
        | VTuple [ VString "a"; VInt 1L; VMap tail ] ->
            tail.Count |> should equal 1
            tail.ContainsKey (MKString "b") |> should equal true
        | _ -> Assert.Fail("Expected map cons pattern to expose head and tail")

    [<Test>]
    member _.``Evaluates match on map literal key with tail`` () =
        let src = "let values = { [\"toto\"] = 42; [\"titi\"] = 666; [\"tata\"] = 123 }\nmatch values with\n| { [\"toto\"] = v1; ..tail } -> v1\n| _ -> 0"
        Helpers.eval src |> assertInt 42L

    [<Test>]
    member _.``Evaluates match on map two literal keys with tail`` () =
        let src = "let values = { [\"toto\"] = 42; [\"titi\"] = 666; [\"tata\"] = 123 }\nmatch values with\n| { [\"toto\"] = v1; [\"titi\"] = v2; ..tail } -> v1 + v2\n| _ -> 0"
        Helpers.eval src |> assertInt 708L

    [<Test>]
    member _.``Evaluates match on map two literal keys without tail`` () =
        let src = "let values = { [\"toto\"] = 42; [\"titi\"] = 666; [\"tata\"] = 123 }\nmatch values with\n| { [\"toto\"] = v1; [\"titi\"] = v2 } -> v1 + v2\n| _ -> 0"
        Helpers.eval src |> assertInt 708L

    [<Test>]
    member _.``Evaluates match with map guard for removal`` () =
        let src =
            "let remove k m =\n" +
            "    match m with\n" +
            "    | { [key] = _; ..rest } when key = k -> rest\n" +
            "    | _ -> m\n" +
            "let m = { [\"a\"] = 1; [\"b\"] = 2 }\n" +
            "remove \"z\" m |> Map.count"
        Helpers.eval src |> assertInt 2L

    [<Test>]
    member _.``Skips guarded case when guard is false`` () =
        let src = "match [1] with\n    | x::xs when x < 0 -> x\n    | _ -> 42"
        Helpers.eval src |> assertInt 42L

    [<Test>]
    member _.``Evaluates match on discriminated union`` () =
        let src = "type Shape = | Point | Circle of int\nlet radius shape =\n    match shape with\n    | Point -> 0\n    | Circle r -> r\nradius (Circle 3)"
        Helpers.eval src |> assertInt 3L

    [<Test>]
    member _.``Evaluates qualified match on discriminated union`` () =
        let src = "type Shape = | Point | Circle of int\nlet radius shape =\n    match shape with\n    | Shape.Point -> 0\n    | Shape.Circle r -> r\nradius (Shape.Circle 3)"
        Helpers.eval src |> assertInt 3L

    [<Test>]
    member _.``Evaluates if expressions`` () =
        Helpers.eval "if true then 1 else 2" |> assertInt 1L
        Helpers.eval "if false then 1 else 2" |> assertInt 2L

    [<Test>]
    member _.``Evaluates if with elif`` () =
        Helpers.eval "if false then 1 elif true then 2 else 3" |> assertInt 2L

    [<Test>]
    member _.``Evaluates raise by aborting execution`` () =
        let act () = Helpers.eval "raise \"boom\"" |> ignore
        act |> should throw typeof<EvalException>

    [<Test>]
    member _.``Evaluates for loop as unit`` () =
        let result = Helpers.eval "for x in [1;2;3] do x |> ignore"
        match result with
        | VUnit -> ()
        | _ -> Assert.Fail("Expected unit value")

    [<Test>]
    member _.``Evaluates unit literal`` () =
        match Helpers.eval "()" with
        | VUnit -> ()
        | _ -> Assert.Fail("Expected unit value")

    [<Test>]
    member _.``Evaluates comparison and logical operators`` () =
        Helpers.eval "1 < 2" |> assertBool true
        Helpers.eval "true && false" |> assertBool false

    [<Test>]
    member _.``Logical operators short circuit their right operand`` () =
        Helpers.eval "false && raise \"and-right\"" |> assertBool false
        Helpers.eval "true || raise \"or-right\"" |> assertBool true

    [<Test>]
    member _.``Evaluates pipeline operator`` () =
        Helpers.eval "let inc x = x + 1\n1 |> inc" |> assertInt 2L
        Helpers.eval "1 |> (fun x -> x + 2)" |> assertInt 3L

    [<Test>]
    member _.``Evaluates lexical closures`` () =
        Helpers.eval "let x = 2\nlet addx y = x + y\naddx 3" |> assertInt 5L

    [<Test>]
    member _.``Evaluates recursive function binding`` () =
        let src = "let rec sum n =\n    if n = 0 then 0 else n + sum (n - 1)\nsum 5"
        Helpers.eval src |> assertInt 15L

    [<Test>]
    member _.``Evaluates mutually recursive function bindings`` () =
        let src = "let rec even n = if n = 0 then true else odd (n - 1)\nand odd n = if n = 0 then false else even (n - 1)\neven 5"
        match Helpers.eval src with
        | VBool false -> ()
        | _ -> Assert.Fail("Expected bool result from mutual recursion")

    [<Test>]
    member _.``Evaluates function application`` () =
        Helpers.eval "(fun x -> fun y -> x + y) 2 3" |> assertInt 5L

    [<Test>]
    member _.``Evaluates multi-parameter lambda expression`` () =
        Helpers.eval "(fun x y -> x + y) 2 3" |> assertInt 5L

    [<Test>]
    member _.``Evaluates unit-parameter lambda and let bindings`` () =
        Helpers.eval "(fun () -> 41) ()" |> assertInt 41L
        Helpers.eval "let ping () = 42\nping ()" |> assertInt 42L

    [<Test>]
    member _.``Evaluates function application with indented next-line arguments`` () =
        Helpers.eval "let add x y = x + y\nadd\n    1\n    2" |> assertInt 3L

    [<Test>]
    member _.``Evaluates annotated function parameters`` () =
        match Helpers.eval "type rec Node = { Value: int; Next: Node option }\nlet display_node (node: Node) = $\"{node.Value}\"\ndisplay_node { Value = 42; Next = None }" with
        | VString "42" -> ()
        | _ -> Assert.Fail("Expected annotated parameter evaluation")

    [<Test>]
    member _.``Evaluates recursive record argument with Node annotation`` () =
        match Helpers.eval "type rec Node = { Value: int; Left: Node option; Right: Node option }\nlet leaf = { Value = 1; Left = None; Right = None }\nlet root = { Value = 0; Left = Some leaf; Right = None }\nlet display_node (node: Node) = $\"{node.Value}\"\ndisplay_node root" with
        | VString "0" -> ()
        | _ -> Assert.Fail("Expected recursive Node annotation evaluation")

    [<Test>]
    member _.``Evaluates structural inline record annotation`` () =
        match Helpers.eval "let format_address (address: {| City: string; Zip: int |}) = $\"{address.City} ({address.Zip})\"\nformat_address {| City = \"Paris\"; Zip = 75000; Country = \"FR\" |}" with
        | VString "Paris (75000)" -> ()
        | _ -> Assert.Fail("Expected inline structural record annotation evaluation")

    [<Test>]
    member _.``Evaluates structural record literal at call site`` () =
        match Helpers.eval "type OfficeAddress = { City: string; Zip: int }\nlet make_office_address (address: OfficeAddress) = address\nlet officeAddress = make_office_address {| City = \"London\"; Zip = 12345 |}\nofficeAddress.City" with
        | VString "London" -> ()
        | _ -> Assert.Fail("Expected structural record literal call-site evaluation")

    [<Test>]
    member _.``Evaluates nominal record type annotation resolved by shape`` () =
        match Helpers.eval "type Person = { Name: string }\nlet say_hello (person: { Name: string }) = $\"Hello {person.Name}\"\nsay_hello { Name = \"Ada\" }" with
        | VString "Hello Ada" -> ()
        | _ -> Assert.Fail("Expected nominal record annotation evaluation")

    [<Test>]
    member _.``Evaluates top-level function value as unit result`` () =
        let v = Helpers.eval "let f x = x"
        match v with
        | VUnit -> ()
        | _ -> Assert.Fail("Expected unit")

    [<Test>]
    member _.``Reports type error for applying non-function`` () =
        let act () = Helpers.eval "1 2" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Reports type error for for loop with non-unit body`` () =
        let act () = Helpers.eval "for x in [1;2] do x" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Reports a type error for a missing list case before evaluation`` () =
        let act () = Helpers.eval "match [1] with\n    | [] -> 0" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Reports type error for unknown field in record update`` () =
        let act () = Helpers.eval "type Person = { Name: string; Age: int }\nlet p = { Name = \"a\"; Age = 1 }\n{ p with Missing = 2 }" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Reports type error for undeclared plain record literal`` () =
        let act () = Helpers.eval "let home = { City = \"Paris\"; Zip = 75000; Name = \"toto\" }\nhome" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Reports type error when non-unit value is discarded`` () =
        let act () = Helpers.eval "let a =\n  42\n  666" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Evaluates block with explicit ignore`` () =
        Helpers.eval "let a =\n  42 |> ignore\n  666\na" |> assertInt 666L

    [<Test>]
    member _.``Evaluates interpolated string`` () =
        match Helpers.eval "let name = \"world\"\n$\"hello {name}\"" with
        | VString "hello world" -> ()
        | _ -> Assert.Fail("Expected interpolated string result")

    [<Test>]
    member _.``Evaluates interpolation with int placeholder`` () =
        match Helpers.eval "$\"value={1}\"" with
        | VString "value=1" -> ()
        | _ -> Assert.Fail("Expected interpolated string with int placeholder")

    [<Test>]
    member _.``Evaluates interpolation placeholder containing string literal`` () =
        match Helpers.eval "$\"{if true then \"missing\" else \"none\"}\"" with
        | VString "missing" -> ()
        | _ -> Assert.Fail("Expected interpolation with string-literal placeholder expression")

    [<Test>]
    member _.``Evaluates interpolation containing escaped quotes around placeholder`` () =
        match Helpers.eval "let value = \"'\"\n$\"Path=\\\"{value}\\\"\"" with
        | VString "Path=\"'\"" -> ()
        | _ -> Assert.Fail("Expected interpolation value with quoted placeholder content")

    [<Test>]
    member _.``Evaluates typeof for explicit recursive type`` () =
        match Helpers.eval "type rec Node = { Value: int; Next: Node option }\ntypeof Node" with
        | VTypeToken _ -> ()
        | _ -> Assert.Fail("Expected type token")

    [<Test>]
    member _.``Evaluates nameof for bound identifiers`` () =
        match Helpers.eval "let x = 1\nnameof x" with
        | VString "x" -> ()
        | _ -> Assert.Fail("Expected identifier name")

        match Helpers.eval "let display x = x\nnameof display" with
        | VString "display" -> ()
        | _ -> Assert.Fail("Expected function name")

    [<Test>]
    member _.``Evaluates task await result`` () =
        let host = { Permissions = FScript.Language.HostPermissions.All; RootDirectory = System.IO.Directory.GetCurrentDirectory(); DeniedPathGlobs = [] }
        let externs = Registry.all host
        match Helpers.evalWithExterns externs "Task.await (Task.spawn (fun _ -> 41 + 1))" with
        | VInt 42L -> ()
        | _ -> Assert.Fail("Expected awaited task result")

    [<Test>]
    member _.``Evaluates multiple tasks with captured values`` () =
        let host = { Permissions = FScript.Language.HostPermissions.All; RootDirectory = System.IO.Directory.GetCurrentDirectory(); DeniedPathGlobs = [] }
        let externs = Registry.all host
        match Helpers.evalWithExterns externs "let base = 10\nlet a = Task.spawn (fun _ -> base + 1)\nlet b = Task.spawn (fun _ -> base + 2)\n(Task.await a, Task.await b)" with
        | VTuple [ VInt 11L; VInt 12L ] -> ()
        | _ -> Assert.Fail("Expected awaited tuple results")

    [<Test>]
    member _.``Reports runtime error for failed task`` () =
        let host = { Permissions = FScript.Language.HostPermissions.All; RootDirectory = System.IO.Directory.GetCurrentDirectory(); DeniedPathGlobs = [] }
        let externs = Registry.all host
        let act () = Helpers.evalWithExterns externs "Task.await (Task.spawn (fun _ -> raise \"boom\"))" |> ignore
        act |> should throw typeof<EvalException>

    [<Test>]
    member _.``Runtime joins unawaited task`` () =
        let host = { Permissions = FScript.Language.HostPermissions.All; RootDirectory = System.IO.Directory.GetCurrentDirectory(); DeniedPathGlobs = [] }
        let externs = Registry.all host
        match Helpers.evalWithExterns externs "Task.spawn (fun _ -> 1)" with
        | VTask handle -> Assert.That(handle.Worker.IsCompleted, Is.True)
        | _ -> Assert.Fail("Expected completed task")

    [<TestCase("{ [\"a\"] = 1 } = { [\"a\"] = 1 }", true)>]
    [<TestCase("{ [\"a\"] = 1 } = { [\"b\"] = 1 }", false)>]
    [<TestCase("{ [\"a\"] = 1 } = { [\"a\"] = 2 }", false)>]
    [<TestCase("List.length (List.distinct [{ [\"a\"] = 1 }; { [\"b\"] = 1 }]) = 2", true)>]
    [<TestCase("List.length (List.distinct [{ [\"a\"] = 1 }; { [\"a\"] = 1 }]) = 1", true)>]
    member _.``Map equality retains key and value semantics`` (source: string, expected: bool) =
        Helpers.eval source |> assertBool expected

    [<Test>]
    member _.``Choose preserves callback order selection and failures`` () =
        let calls = ResizeArray<int64>()
        let mark : ExternalFunction =
            { RequiredPermissions = FScript.Language.HostPermissions.None; Name = "Host.mark"; Scheme = Forall([], TFun(TInt, TInt)); Arity = 1
              Impl = fun _ args ->
                match args with
                | [VInt value] -> calls.Add value; VInt value
                | _ -> failwith "Expected int" }
        let result = Helpers.evalWithExterns [mark] "List.choose (fun x -> let value = Host.mark x\n    if value % 2 = 0 then Some value else None) [1; 2; 3; 4]"
        result |> assertListInt [2L; 4L]
        Assert.That((List.ofSeq calls = [1L; 2L; 3L; 4L]), Is.True)
        calls.Clear()
        let failing () = Helpers.evalWithExterns [mark] "List.choose (fun x -> if Host.mark x = 3 then raise \"stop\" else Some x) [1; 2; 3; 4]" |> ignore
        Assert.Throws<EvalException>(System.Action failing) |> ignore
        Assert.That((List.ofSeq calls = [1L; 2L; 3L]), Is.True)

    [<Test>]
    member _.``Escaping closures retain distinct shadowed parameters`` () =
        Helpers.eval "let x = 99\nlet make x =\n    let y = x + 1\n    fun x -> x + y\nlet a = make 1\nlet b = make 4\n[a 10; b 10; x]" |> assertListInt [12L; 15L; 99L]

    [<Test>]
    member _.``Direct and partial calls preserve escaped arguments and evaluation order`` () =
        Helpers.eval "let add x y = x + y\nlet inc = add 1\n[add 3 4; inc 8; List.fold add 0 [1; 2]]" |> assertListInt [7L; 9L; 3L]
        let run () = Helpers.eval "let fail x = if x = 1 then raise \"first\" else fun y -> y\nfail 1 (raise \"second\")" |> ignore
        try
            run ()
            Assert.Fail("Expected an evaluation failure")
        with EvalException error -> Assert.That(error.Message, Is.EqualTo("first"))

    [<Test>]
    member _.``Integer literal operations agree with variable operands`` () =
        for op in ["+"; "-"; "*"; "/"; "%"; "="; "<"; ">"; "<="; ">="] do
            Helpers.eval $"let x = 7\nlet y = 2\n(x {op} 2) = (x {op} y)" |> assertBool true

    [<Test>]
    member _.``Single-case parameters unwrap named and anonymous functions`` () =
        let source = """
type Distance = Distance of float
let double (Distance x) = Distance (x * 2.0)
let unwrap = fun (Distance x) -> x
unwrap (double (Distance 3.0))
"""
        Helpers.eval source |> assertFloat 6.0

    [<TestCase("let add (Wrap x) (Wrap y) : int = x + y\nlet inc = add (Wrap 1)\ninc (Wrap 41)")>]
    [<TestCase("let f (Wrap x) x = x\nf (Wrap 0) 42")>]
    [<TestCase("let f (Wrap x) (Wrap x) = x\nf (Wrap 0) (Wrap 42)")>]
    [<TestCase("let f n =\n    let read (Wrap x) = x + n\n    read (Wrap 40)\nf 2")>]
    [<TestCase("let rec f (Wrap x) = if x = 42 then x else g (Wrap (x+1))\nand g (Wrap y) = f (Wrap y)\nf (Wrap 41)")>]
    member _.``Single-case parameters preserve scope and currying`` source =
        Helpers.eval ("type Box = Wrap of int\n" + source) |> assertInt 42L

    [<Test>]
    member _.``Single-case parameters bind a tuple payload whole`` () =
        Helpers.evalToString "type Pair = Pair of (int * int)\nlet read (Pair p) = p\nread (Pair (1, 2))"
        |> should equal "(1, 2)"

    [<Test>]
    member _.``List checkpoints survive compaction and preserve shared tail offsets`` () =
        Helpers.eval """let xs = [0..150000]
let item i = List.tryItem i xs |> Option.defaultValue (-1)
let ys = List.tail xs
[item 32; item 64; item 150000; item 131071; xs[131072] |> Option.defaultValue (-1); item 150001; item 4294967296; item (-1); List.length xs; List.length ys; ys[64] |> Option.defaultValue (-1)]"""
        |> assertListInt [32L;64L;150000L;131071L;131072L;-1L;-1L;-1L;150001L;150000L;65L]

    [<Test>]
    member _.``Repeated builtin length calls avoid allocating per element per call`` () =
        let program = Helpers.infer """let xs = [1..4096]
[1..100] |> List.fold (fun total i -> total + List.length xs) 0"""
        Eval.evalProgram program |> ignore
        let before = System.GC.GetAllocatedBytesForCurrentThread()
        let result = Eval.evalProgram program
        let allocated = System.GC.GetAllocatedBytesForCurrentThread() - before
        result |> assertInt 409600L
        Assert.That(allocated, Is.LessThan(2000000L))

    [<Test>]
    member _.``Concurrent reads of a shared list produce consistent values`` () =
        let builtin name = BuiltinFunctions.builtinExterns |> List.find (fun f -> f.Name = name)
        let item = (builtin "List.tryItem").Impl Unchecked.defaultof<_>
        let length = (builtin "List.length").Impl Unchecked.defaultof<_>
        let xs = VList [for i in 0L..9999L -> VInt i]
        System.Threading.Tasks.Parallel.For(0, 2048, fun i ->
            let index = int64 ((i * 313) % 10000)
            match item [VInt index; xs], length [xs] with
            | VOption(Some(VInt value)), VInt 10000L when value = index -> ()
            | _ -> failwith "Inconsistent list read")
        |> ignore

    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
    static member private IndexedHead() =
        let item = BuiltinFunctions.builtinExterns |> List.find (fun f -> f.Name = "List.tryItem")
        let xs = [for i in 0L..100L -> VInt i]
        for _ in 1..3 do
            item.Impl Unchecked.defaultof<_> [VInt 80L; VList xs] |> ignore
        System.WeakReference(xs)

    [<Test>]
    member _.``List checkpoints do not keep an unreachable head alive`` () =
        let head = EvalTests.IndexedHead()
        System.GC.Collect()
        Assert.That(head.IsAlive, Is.False)

    [<Test>]
    member _.``Bitwise precedence and signed 64 bit complements`` () =
        Helpers.eval "1 ||| 6 ^^^ 2 &&& 3 = 5 && true" |> assertBool true
        Helpers.eval "1 &&& 2 + 1" |> assertInt 1L
        Helpers.eval "~0 * 3" |> assertInt -3L
        Helpers.eval "~~4294967296" |> assertInt 4294967296L
        Helpers.eval "let flip x = ~x\nflip 9223372036854775807" |> assertInt System.Int64.MinValue

    [<Test>]
    member _.``Bitwise operations always evaluate the right operand`` () =
        for expression in ["0 &&& (raise \"right\")"; "-1 ||| (raise \"right\")"] do
            (fun () -> Helpers.eval expression |> ignore) |> should throw typeof<EvalException>

    [<Test>]
    member _.``Required arguments curry and omitted optional arguments complete immediately`` () =
        Helpers.evalToString """let scale x y (factor: int = 2) = x * y * factor
let times = scale 3
let answer (value: int = 42) = value
(times 4, scale 3 4 (factor: 5), answer(), answer (value: 7), List.map times [2;3])"""
        |> should equal "(24, 60, 42, 7, [12;18])"

    [<Test>]
    member _.``Named arguments support multiline calls, local declarations and tuples`` () =
        Helpers.evalToString """let pair x y = (x,y)
let make a =
    let local v (suffix: string = "!") = $"{v}{suffix}"
    pair
        (y: local a)
        (x: local (suffix: "?") (v: a))
make "hi" """ |> should equal "(\"hi?\", \"hi!\")"

    [<Test>]
    member _.``Named arguments can override multiple defaults after a positional tuple`` () =
        Helpers.evalToString """let f pair (factor: int = 2) (offset: int = 0) =
    let (a,b) = pair
    a * b * factor + offset
(f (3,4), f (3,4) (offset: 10) (factor: 5), f (pair: (3,4)) (offset: 1))"""
        |> should equal "(24, 70, 25)"

    [<Test>]
    member _.``Parentheses allow positional application of a returned function`` () =
        Helpers.eval "let make x = fun y -> x + y\n(make (x: 2)) 3" |> assertInt 5L

    [<Test>]
    member _.``Named calls evaluate expressions in source order`` () =
        try
            Helpers.eval """let f (x: int) (y: int) = x+y
f (y: raise "first") (x: raise "second")""" |> ignore
            Assert.Fail("Expected evaluation failure")
        with EvalException e -> Assert.That(e.Message,Does.Contain("first"))

    [<Test>]
    member _.``Default values preserve recursive calls and option types`` () =
        Helpers.evalToString """let rec sum n (acc: int = 0) =
    if n = 0 then acc else sum (n - 1) (acc: acc + n)
let choose (v: int option = None) = Option.defaultValue 7 v
(sum 4, choose(), choose (v: Some 9))""" |> should equal "(10, 7, 9)"

    [<TestCase("let f (x: int = true) = x\n1")>]
    [<TestCase("let f (x: int = 1 + 1) = x\nf()")>]
    [<TestCase("let f x (y: int = 2) = x+y\nf 1 3")>]
    [<TestCase("let f x y = x+y\nf (x: 1) (x: 3)")>]
    [<TestCase("let f x y = x+y\nf 1 (x: 3)")>]
    [<TestCase("let f x y = x+y\nf (y: 1)")>]
    [<TestCase("let f x = x\nf (missing: 1)")>]
    [<TestCase("let f x = x\nlet g f = f (x: 1)\ng f")>]
    member _.``Invalid names defaults and optional currying are rejected`` (src: string) =
        (fun () -> Helpers.infer src |> ignore) |> should throw typeof<TypeException>

    [<TestCase("let f (x: int = 1) y = x+y")>]
    [<TestCase("f(x = 42)")>]
    [<TestCase("f (x: 1, y: 2)")>]
    [<TestCase("(f (x: 1)) (y: 2)")>]
    [<TestCase("f (x: 1\n   y: 2)")>]
    [<TestCase("f (x: 1) 2")>]
    [<TestCase("f (x: 1, 2)")>]
    [<TestCase("f (1, y: 2)")>]
    [<TestCase("f (x: 1,)")>]
    [<TestCase("f (\n    x: 1)")>]
    [<TestCase("f (x: 1\n)")>]
    [<TestCase("f\n    (x: 1)\n    2")>]
    [<TestCase("f (x: 1)\n    2")>]
    [<TestCase("let x = (y: 1)")>]
    member _.``Each named argument requires separate parentheses after positional arguments`` (src: string) =
        (fun () -> Helpers.parse src |> ignore) |> should throw typeof<ParseException>

    [<Test>]
    member _.``Named values can be identifiers or expressions without a space after the colon`` () =
        let source = """let scale x y (factor: int = 2) (offset: int = 0) = x * y * factor + offset
let factor = 5
scale 3 4 (factor:factor) (offset: 2 * 5)"""
        Helpers.eval source |> assertInt 70L

    [<Test>]
    member _.``Pipelines fill the next positional input before named arguments`` () =
        Helpers.evalToString """let scale x y (factor: int = 2) (offset: int = 0) = x * y * factor + offset
let greet name (prefix: string = "Hello") = $"{prefix} {name}"
let greeting = "Ada" |> greet (prefix: "Bonjour")
let result = 4 |> scale 3 (factor: 5) (offset: 10)
(greeting, result, scale (y: 4) (x: 3))""" |> should equal "(\"Bonjour Ada\", 70, 24)"

    [<Test>]
    member _.``Pipelines evaluate their input before positional and named arguments`` () =
        try
            Helpers.eval """let f (x: int) (y: int) (z: int) = x+y+z
(raise "first") |> f (raise "second") (z: raise "third")""" |> ignore
            Assert.Fail("Expected evaluation failure")
        with EvalException e -> Assert.That(e.Message,Does.Contain("first"))

    [<Test>]
    member _.``Spaced comparisons remain Boolean arguments`` () =
        Helpers.eval "let f b = b\nlet x = 42\nf (x = 42)" |> assertBool true

    [<Test>]
    member _.``Nested record copies preserve originals and interleaved sibling changes``() =
        let source = """type Address = { City: string; Zip: int }
type Person = { Name: string; Home: Address }
type State = { Person: Person }
let home: Address = { City = "Lyon"; Zip = 69000 }
let p: Person = { Name = "Ada"; Home = home }
let state: State = { Person = p }
let next = { state with
               Person.Home.City = "Paris"
               Person.Name = "Marie"
               Person.Home.Zip = 75000 }
(state.Person.Home.City, next.Person.Home.City, next.Person.Name, next.Person.Home.Zip)"""
        Helpers.eval source |> Pretty.valueToString |> should equal """("Lyon", "Paris", "Marie", 75000)"""

    [<Test>]
    member _.``Structural updates can follow an existing nested field``() =
        Helpers.eval "let outer = {| Inner = {| Count = 2 |} |}\nlet changed = {| outer with Inner.Count = 9; Extra = 1 |}\nchanged.Inner.Count + changed.Extra" |> assertInt 10L

    [<TestCase("Inner = p.Inner; Inner.Count = 2")>]
    [<TestCase("Inner.Count = 2; Inner = p.Inner")>]
    [<TestCase("Inner.Count = 2; Inner.Count = 1")>]
    member _.``Nested updates reject overlapping paths`` fields =
        Assert.Throws<ParseException>(System.Action(fun () -> FScript.parse ("{ p with " + fields + " }") |> ignore)) |> ignore

    [<TestCase("Inner.Missing = 2")>]
    [<TestCase("Inner.Count = true")>]
    [<TestCase("Inner.Count.Value = 2")>]
    member _.``Nested updates check the complete field path and the replacement type`` fields =
        Assert.Throws<TypeException>(System.Action(fun () -> Helpers.eval ("let p = {| Inner = {| Count = 1 |} |}\n{ p with " + fields + " }") |> ignore)) |> ignore

    [<Test>]
    member _.``Dotted annotations and patterns allow extra fields and nested payload patterns``() =
        let source = """let field (r: {| Data.Info.Count: int; Data.Label: string |}) = r.Data.Info.Count
let row = {| Data = {| Info = {| Count = 2; Value = Some 7 |}; Label = "ok" |}; Other = true |}
match row with
| { Data.Info.Value = None } -> 0
| { Data.Info.Value = Some n; Data.Label = "ok" } -> n + field row
| _ -> -1"""
        Helpers.eval source |> assertInt 9L

    [<TestCase("{| A = {| B = true |} |}")>]
    [<TestCase("{| A = {| C = 3 |} |}")>]
    [<TestCase("{| A = 3 |}")>]
    member _.``Dotted annotations check field presence and type`` value =
        let source = "let get (r: {| A.B: int |}) = r.A.B\nget " + value
        Assert.Throws<TypeException>(System.Action(fun () -> Helpers.eval source |> ignore)) |> ignore

    [<TestCase("{ Address.City: string; Name: string; Address.Zip: int }")>]
    [<TestCase("{ Name: string; Address: { City: string; Zip: int } }")>]
    [<TestCase("{ Name: string; Address: Address }")>]
    member _.``Nested declared annotations and type patterns resolve the same shape`` (shape: string) =
        let source = """type Address = { City: string; Zip: int }
type Person = { Name: string; Address: Address }
let person: Person = { Name = "Ada"; Address = { City = "Paris"; Zip = 75000 } }
let city (p: SHAPE) = p.Address.City
match person with
| SHAPE -> city person
| _ -> "missing" """
        Helpers.eval (source.Replace("SHAPE", shape)) |> Pretty.valueToString |> should equal "\"Paris\""

    [<TestCase("type Address = { City: string; Zip: int }", "No declared")>]
    [<TestCase("type Address = { City: string }\ntype Other = { City: string }", "Ambiguous")>]
    [<TestCase("type Address = { City: string }", "No declared")>]
    member _.``Declared paths require a unique complete shape at every level`` (types: string, issue: string) =
        for expr in ["let read (p: { Address.City: string }) = p"; "let read p = match p with | { Address.City: string } -> true | _ -> false"] do
            let source = types + "\ntype Person = { Address: Address; Name: string }\n" + expr
            let err = Assert.Throws<TypeException>(System.Action(fun () -> Helpers.eval source |> ignore)) |> nonNull
            Assert.That(err.Message, Does.Contain(issue))

    [<Test>]
    member _.``Nested declared patterns preserve union field identity``() =
        let source = """type Role = | User | Admin
type Info = { Role: Role }
type Person = { Info: Info }
let p: Person = { Info = { Role = Admin } }
match p with
| { Info.Role: Role } -> true
| _ -> false"""
        Helpers.eval source |> assertBool true

    [<Test>]
    member _.``Constant patterns in nested records and options participate in coverage``() =
        let source = """let record = {| Data = {| Code = Some 42 |} |}
let matches =
    match record with
    | { Data.Code = Some (21 + 21) } -> true
    | _ -> false
match matches with
| 1 + 1 = 2 && 2 < 3 -> 1
| false -> 0"""
        Helpers.eval source |> assertInt 1L
