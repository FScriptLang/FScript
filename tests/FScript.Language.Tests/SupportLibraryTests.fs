namespace FScript.Language.Tests

open NUnit.Framework
open FScript.Language
open FScript.Tests

[<TestFixture>]
type SupportLibraryTests() =
    static member Cases =
        SupportLibraryCases.core @ SupportLibraryCases.runtime
        |> List.map (fun (name,source,expected) -> TestCaseData(source,expected).SetName("SupportLibrary: " + name))

    [<TestCaseSource(nameof SupportLibraryTests.Cases)>]
    member _.``Pure library examples`` (source: string,expected: string) =
        let registration=HostInterop.ofExternsWithPermissions FScript.Language.HostPermissions.All FScript.Runtime.PureExterns.functions
        let actual=Parser.parseProgram source |> TypeInfer.inferProgramWithRegistration registration |> Eval.evalProgramWithRegistration registration |> Pretty.valueToString
        Assert.That(actual,Is.EqualTo(expected))

    [<TestCase("$")>]
    [<TestCase("$G")>]
    [<TestCase("$1g")>]
    [<TestCase("$_FFFF")>]
    [<TestCase("$F__0")>]
    [<TestCase("$ff_")>]
    [<TestCase("1__000")>]
    [<TestCase("1000_")>]
    [<TestCase("1_0.0")>]
    [<TestCase("1.0_0")>]
    [<TestCase("$8000000000000000")>]
    [<TestCase("$FFFFFFFFFFFFFFFF")>]
    [<TestCase("-$8000000000000001")>]
    [<TestCase("9_223_372_036_854_775_808")>]
    [<TestCase("-9223372036854775809")>]
    member _.``Invalid numeric literals fail during parsing`` (source: string) =
        Assert.Throws<ParseException>(System.Action(fun () -> Parser.parseProgram source |> ignore)) |> ignore

    [<TestCase("Int.mod 1 0")>]
    [<TestCase("Int.mod (-$8000000000000000) (-1)")>]
    [<TestCase("Int.abs (0 - 9223372036854775807 - 1)")>]
    [<TestCase("Int.clamp 5 1 3")>]
    [<TestCase("Float.sign (Float.sqrt (0.0 - 1.0))")>]
    [<TestCase("List.take (0 - 1) [1]")>]
    [<TestCase("List.take 2 [1]")>]
    [<TestCase("List.skip 2 [1]")>]
    [<TestCase("List.sortBy (fun x -> (x,x)) [1]")>]
    [<TestCase("List.zip [1] []")>]
    [<TestCase("List.chunkBySize 0 [1]")>]
    [<TestCase("String.repeat (0 - 1) \"a\"")>]
    [<TestCase("Glob.filter \"a**\" []")>]
    [<TestCase("Glob.isMatch \"a**\" \"abc\"")>]
    member _.``Invalid library arguments raise a script error`` (source: string) =
        Assert.Throws<EvalException>(System.Action(fun () -> Helpers.eval source |> ignore)) |> ignore

    [<Test>]
    member _.``Every added function has an example`` () =
        let examples=SupportLibraryCases.core @ SupportLibraryCases.runtime |> List.map (fun (name,_,_) -> name) |> Set.ofList
        for name,_,_ in SupportLibrary.signatures @ SupportLibrary.runtimeSignatures do
            Assert.That(Set.contains name examples,Is.True,name)

    [<TestCase("$1_G")>]
    [<TestCase("1__000")>]
    [<TestCase("$FFFF_FFFF_FFFF_FFFF")>]
    member _.``Numeric diagnostics cover the original spelling`` (literal: string) =
        try
            Parser.parseProgram ("let n = " + literal) |> ignore
            Assert.Fail("Expected a numeric diagnostic")
        with ParseException error ->
            Assert.That(error.Span.Start.Column, Is.EqualTo(9))
            Assert.That(error.Span.End.Column, Is.EqualTo(9 + literal.Length))
