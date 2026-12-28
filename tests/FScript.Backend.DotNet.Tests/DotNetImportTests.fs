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
let first = IO.File.ReadAllLines path
IO.File.WriteAllLines path ["green"]
let second = IO.File.ReadAllLines path
Bcl.String.Join "-" (first @ second)"""
            Assert.That(Harness.execute program, Is.EqualTo("\"red-blue-green\""))
            let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
            let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
            Assert.That(value, Is.EqualTo("red-blue-green"))
        finally File.Delete path

    [<Test>]
    member _.``Compiled nulls cannot enter FScript strings`` () =
        let name = "FSCRIPT_TEST_" + Guid.NewGuid().ToString("N")
        let _, program = prepare $"import dotnet::System as Bcl\nBcl.Environment.GetEnvironmentVariable \"{name}\""
        let error = Assert.Throws<Reflection.TargetInvocationException>(fun () -> Harness.execute program |> ignore) |> nonNull
        Assert.That(error.GetBaseException().Message, Does.Contain("System.Environment.GetEnvironmentVariable"))
