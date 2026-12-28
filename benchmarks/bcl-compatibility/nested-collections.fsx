// Run from the repository root after a Release build.
// DOTNET_TieredCompilation=0 dotnet fsi --lib:src/FScript/bin/Release/net11.0 benchmarks/bcl-compatibility/nested-collections.fsx
open System
open System.Diagnostics

let measure name (invoke: unit -> unit) =
    let batch () =
        let before = GC.GetAllocatedBytesForCurrentThread()
        let start = Stopwatch.GetTimestamp()
        for _ in 1..100 do invoke()
        let elapsed = Stopwatch.GetElapsedTime(start)
        elapsed.TotalMicroseconds / 100., (GC.GetAllocatedBytesForCurrentThread() - before) / 100L
    batch () |> ignore
    let times,bytes = Array.init 11 (fun _ -> batch ()) |> Array.unzip
    Array.sortInPlace times
    Array.sortInPlace bytes
    printfn "%-16s %8.1f us %9d B/call" name times.[5] bytes.[5]

// Each case passes the same 1,024 integers across the boundary twice.
#if COMPILED
#r "rows.dll"
open FScript.Generated
let values = Array.init 1024 int64
let flat = Program.v_flat
let reverseRows = Program.v_rows
let reverseMaps = Program.v_maps
measure "flat" (fun () -> flat.Invoke values |> ignore)
for width in [64;16;4] do
    let rows = Array.chunkBySize width values
    measure $"lists {rows.Length}x{width}" (fun () -> reverseRows.Invoke rows |> ignore)
let maps =
    values |> Array.chunkBySize 16
    |> Array.map Program.v_makeMap.Invoke
measure "maps 64x16" (fun () -> reverseMaps.Invoke maps |> ignore)
#else
#r "FScript.Language.dll"
#r "FScript.Runtime.dll"
open FScript.Language
open FScript.Runtime

let registration = HostInterop.withPermissions HostPermissions.Native HostInterop.empty
let context: ExternalCallContext =
    { Session = obj()
      IsActive = fun () -> true
      Apply = fun _ _ -> failwith "No callbacks expected"
      SpawnTask = id
      AwaitTask = id
      CheckRuntime = ignore
      SetExitCode = ignore
      CheckPermissions = fun required -> if required <> HostPermissions.Native then failwith "Unexpected grant" }

let interpreted name example input =
    let source = "import dotnet::System.Linq as Linq\nLinq.Enumerable.Reverse " + example
    let binding = (DotNetImports.prepareSource registration [] source).Bindings |> List.exactlyOne
    let invoke = binding.Function.Impl context
    let args = [input]
    measure name (fun () -> invoke args |> ignore)

let values = List.init 1024 (int64 >> VInt)
interpreted "flat" "[1]" (VList values)
for width in [64;16;4] do
    let rows = List.chunkBySize width values |> List.map VList
    interpreted $"lists {rows.Length}x{width}" "[[1]]" (VList rows)
let maps =
    values |> List.chunkBySize 16
    |> List.map (List.map (function VInt i as n -> MKInt i,n | _ -> failwith "Expected integer") >> Map.ofList >> VMap)
interpreted "maps 64x16" "[{ [1] = 1 }]" (VList maps)
#endif
