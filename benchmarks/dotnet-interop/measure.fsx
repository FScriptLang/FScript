// Build src/FScript in Release first. Run with dotnet fsi --optimize+ measure.fsx.
#I "../../src/FScript/bin/Release/net11.0"
#r "FScript.Extensibility.dll"
#r "FScript.Language.dll"
#r "FScript.Runtime.dll"

open System
open System.Diagnostics
open FScript.Language
open FScript.Runtime

let context : ExternalCallContext =
    { Session = obj(); IsActive = fun () -> true
      CheckPermissions = ignore; CheckRuntime = ignore
      SetExitCode = ignore; SpawnTask = id; AwaitTask = id
      Apply = fun _ value -> value }
let trusted = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
let prepare source = DotNetImports.prepareSource trusted [] source
let current = Process.GetCurrentProcess()
let measure label n (run:unit -> unit) =
    for _ in 1..min 10000 n do run()
    let samples =
        Array.init 5 (fun _ ->
            let cpu = current.TotalProcessorTime
            let start = Stopwatch.GetTimestamp()
            let bytes = GC.GetAllocatedBytesForCurrentThread()
            for _ in 1..n do run()
            let used = GC.GetAllocatedBytesForCurrentThread() - bytes
            let elapsed = Stopwatch.GetElapsedTime(start)
            let consumed = current.TotalProcessorTime - cpu
            elapsed.TotalNanoseconds / float n, consumed.TotalNanoseconds / float n, used / int64 n)
    let median f = (samples |> Array.map f |> Array.sort)[2]
    printfn "%-22s %10.1f ns %10.1f CPU ns %9d B" label
        (median (fun (t,_,_) -> t)) (median (fun (_,cpu,_) -> cpu)) (median (fun (_,_,b) -> b))

let imports = "import dotnet::System as S\nimport dotnet::System.Linq as L\nimport dotnet::System.Text.Json as J\n"
let script = imports + "let x = S.Lazy<int> 42\nlet root = J.JsonElement.Parse \"[42]\"\n(x.Value, root[0].GetInt32(), S.Math.Abs 1)"
measure "prepare" 1000 (fun () -> prepare script |> ignore)
let bind source name =
    let b = (prepare (imports+source)).Bindings |> List.find (fun b -> b.Method.Name = name)
    b.Function.Impl context
let bench label fn args =
    let run () = fn args |> ignore
    measure label 500000 run
bench "Abs" (bind "S.Math.Abs 1" "Abs") [VInt -42L]
bench "Max" (bind "S.Math.Max 1 2" "Max") [VInt 42L;VInt 10L]
let cell = (ScriptHost.loadSourceWithDotNetImports trusted (imports+"S.Lazy<int> 42")).LastValue
bench "Lazy.Value" (bind "let x = S.Lazy<int> 42\nx.Value" "get_Value") [cell]
let root = (ScriptHost.loadSourceWithDotNetImports trusted (imports+"J.JsonElement.Parse \"[42]\"")).LastValue
bench "JsonElement[0]" (bind "let x = J.JsonElement.Parse \"[42]\"\nx[0]" "get_Item") [root;VInt 0L]
let values = [VList [for i in 1L..1024L -> VInt i]]
let sum = bind "L.Enumerable.Sum [1;2]" "Sum"
let reverse = bind "L.Enumerable.Reverse [1;2]" "Reverse"
match sum values, reverse values with
| VInt 524800L, VList(VInt 1024L :: rest) when rest.Length = 1023 -> ()
| _ -> failwith "Incorrect interpreted result"
measure "Sum 1024" 5000 (fun () -> sum values |> ignore)
measure "Reverse 1024" 2000 (fun () -> reverse values |> ignore)

if fsi.CommandLineArgs.Length > 1 then
    let asm = Reflection.Assembly.LoadFrom(fsi.CommandLineArgs[1])
    let entry = asm.GetType("FScript.Generated.Program").GetMethod("Run").Invoke(null,[||]) :?> Func<int64,int64>
    if entry.Invoke(0L) <> 524800L then failwith "Incorrect compiled result"
    measure "compiled Reverse+Sum" 10000 (fun () -> entry.Invoke(0L) |> ignore)
