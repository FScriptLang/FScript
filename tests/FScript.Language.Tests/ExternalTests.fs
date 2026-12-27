namespace FScript.Language.Tests

open NUnit.Framework
open FsUnit
open FScript.Language

[<TestFixture>]
type ExternalTests () =
    let externs : ExternalFunction list =
        [ { RequiredPermissions = FScript.Language.HostPermissions.None; Name = "toUpper"
            Scheme = Forall([], TFun(TString, TString))
            Arity = 1
            Impl = fun _ -> function
                | [ VString s ] -> VString (s.ToUpperInvariant())
                | _ -> failwith "bad args" }
          { RequiredPermissions = FScript.Language.HostPermissions.None; Name = "add"
            Scheme = Forall([], TFun(TInt, TFun(TInt, TInt)))
            Arity = 2
            Impl = fun _ -> function
                | [ VInt a; VInt b ] -> VInt (a + b)
                | _ -> failwith "bad args" } ]

    [<Test>]
    member _.``Type inference sees external functions`` () =
        let typed = Helpers.inferWithExterns externs "toUpper \"a\""
        match typed |> List.last with
        | TypeInfer.TSExpr te -> te.Type |> should equal TString
        | _ -> Assert.Fail("Expected expression")

    [<Test>]
    member _.``Evaluation calls external functions`` () =
        let v = Helpers.evalWithExterns externs "toUpper \"a\""
        match v with
        | VString s -> s |> should equal "A"
        | _ -> Assert.Fail("Expected string")

    [<Test>]
    member _.``External functions support currying`` () =
        let v = Helpers.evalWithExterns externs "(let inc = add 1\n    inc 2\n)"
        match v with
        | VInt i -> i |> should equal 3L
        | _ -> Assert.Fail("Expected int")

    [<Test>]
    member _.``Type error when external used with wrong type`` () =
        let act () = Helpers.inferWithExterns externs "toUpper 1" |> ignore
        act |> should throw typeof<TypeException>

    [<Test>]
    member _.``Host runtime checks observe scope shutdown from another thread`` () =
        let mutable check = fun () -> failwith "missing host invocation"
        let probe =
            { externs.Head with
                Impl = fun context args ->
                    context.CheckRuntime()
                    check <- context.CheckRuntime
                    args.Head }
        Helpers.evalWithExterns [probe] "toUpper \"a\"" |> ignore
        let verify () = Assert.Throws<EvalException>(System.Action check) |> ignore
        System.Threading.Tasks.Task.Run(System.Action verify).GetAwaiter().GetResult()

    [<Test>]
    member _.``Host application of a builtin still checks heterogeneous list arguments`` () =
        let length = BuiltinFunctions.builtinExterns |> List.find (fun f -> f.Name = "List.length")
        let probe =
            { length with Name = "probe"
                          Scheme = Forall([], TFun(TInt, TInt))
                          Impl = fun context _ ->
                              context.Apply (VExternal(length, [])) (VList [VInt 1L; VBool false]) }
        try
            Helpers.evalWithExterns [probe] "probe 0" |> ignore
            Assert.Fail("Invalid host argument accepted")
        with EvalException error -> Assert.That(error.Message, Does.Contain("Invalid argument for 'List.length'"))

    [<Test>]
    member _.``A copy of a builtin returned by a host still validates its result`` () =
        let length = BuiltinFunctions.builtinExterns |> List.find (fun f -> f.Name = "List.length")
        let impostor = { length with Impl = fun _ _ -> VBool false }
        let factory =
            { length with Name = "factory"
                          Scheme = Forall([], TFun(TInt, TFun(TList TInt, TInt)))
                          Impl = fun _ _ -> VExternal(impostor, []) }
        try
            Helpers.evalWithExterns [factory] "factory 0 [1;2]" |> ignore
            Assert.Fail("Invalid host result accepted")
        with EvalException error -> Assert.That(error.Message, Does.Contain("Invalid result for 'List.length'"))
