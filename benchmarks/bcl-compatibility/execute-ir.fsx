// Bind only the methods selected for the same trusted source as the CLI artifact.
#r "FScript.Language.dll"
#r "FScript.Runtime.dll"
#r "FScript.Compiler.dll"
#r "FScript.Interpreter.Lir.dll"

open System.IO
open FScript.Language
open FScript.Runtime
open FScript.Compiler

let unwrap = function Ok result -> result | Error diagnostics -> failwithf "%A" diagnostics
let permissions = HostPermissions.Native ||| HostPermissions.Threading
let registration = HostInterop.ofExternsWithPermissions permissions TaskFunctions.all
let source = File.ReadAllText "matrix.fss"
let prepared = DotNetImports.prepareSource registration [] source
let bindings = prepared.Bindings |> List.map (fun b -> b.Function, b.Method)
let program = IrArtifact.deserialize (File.ReadAllBytes "ir/matrix.fsir") |> unwrap
let context = { ScriptName = Some "matrix.fss"; Arguments = [] }
let result = LirInterpreter.executeWithDotNetImports context permissions bindings program |> unwrap
match result.Value with
| VList items ->
    let show = function VBool true -> "true" | _ -> "false"
    printfn "[%s]" (items |> List.map show |> String.concat ";")
| _ -> failwith "Expected a list of checks"
