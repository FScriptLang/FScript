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
    let prepare source =
        let registration = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
        let prepared = DotNetImports.prepareSource registration [] source
        let compiled = Compiler.compileWithRegistration prepared.Registration { Program = prepared.Program; Externs = [] } |> unwrap
        let methods = prepared.Bindings |> List.map (fun b -> b.Function.Name, b.Method)
        let program = ClrBindings.bindDotNetImports methods compiled.Lir
        prepared, IrArtifact.deserialize (IrArtifact.serialize program) |> unwrap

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
    member _.``Compiled conversions check both sides of the call`` (body: string) =
        let _, program = prepare ("import dotnet::System as Bcl\n" + body)
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException(), Is.TypeOf<OverflowException>())
