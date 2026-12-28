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
        let program = ClrBindings.bindDotNetImports prepared.NativeTypes methods compiled.Lir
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

    [<Test>]
    member _.``Objects preserve aliasing copy order and captured receivers across all targets`` () =
        let prepared,program = prepare """import dotnet::System as Bcl
import dotnet::System.Drawing as Drawing
import dotnet::System.Diagnostics as Diagnostics
let builder = Bcl.UriBuilder "https://example.com"
let before = builder.Port
let get () = { builder with Port = builder.Port + 1 }
let changed = { get() with Path = "/docs"; Query = builder.Path }
let after = builder.Port
let point = { Drawing.Point() with X = 1; Y = 2 }
let moved = { point with X = 10; Y = point.X }
let make () =
    let ignored = { builder with Port = builder.Port + 1 }
    Bcl.DateTime 2026 12 25
let add = (make()).AddDays
let captured = builder.Port
let dates = [1.0; 2.0] |> List.map add
let days = dates |> List.map (fun d -> d.Day)
let options = { Diagnostics.ProcessStartInfo() with FileName = "git"; Arguments = "status" }
let name (uri: Bcl.Uri) = uri.Host
let home = Bcl.Uri "https://example.com/"
let page = Bcl.Uri "https://example.com/manual"
let path = (home.MakeRelativeUri page).ToString()
(before, after, changed.Query, point.X, moved.X, moved.Y, captured, builder.Port, days, options.FileName, name page, path, Bcl.DateTime.UtcNow.Year > 2000)"""
        let context = { ScriptName = None; Arguments = [] }
        let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
        match (LirInterpreter.executeWithDotNetImports context HostPermissions.Native bindings program |> unwrap).Value with
        | VTuple [ VInt 443L; VInt 444L; VString "?/docs"; VInt 1L; VInt 10L; VInt 1L
                   VInt 445L; VInt 445L; VList [VInt 26L; VInt 27L]; VString "git"; VString "example.com"; VString "manual"; VBool true ] -> ()
        | value -> Assert.Fail(sprintf "Unexpected result %A" value)
        let expected = """(443, 444, "?/docs", 1, 10, 1, 445, 445, [26;27], "git", "example.com", "manual", true)"""
        Assert.That(Harness.execute program, Is.EqualTo(expected))
        let target = (Harness.csharpAssembly [] program).GetType("Generated.Program") |> nonNull
        let value = (target.GetMethod("Run") |> nonNull).Invoke(null,[||])
        let formatted = (target.GetMethod("FormatResult") |> nonNull).Invoke(null,[|value|])
        Assert.That(formatted, Is.EqualTo(expected))
