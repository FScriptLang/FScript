namespace FScript.Cli.Tests.Fixtures.Valid

open FScript.Extensibility

type ValidExternProvider =
    static member AnswerNative() = 42L
    static member FScriptCompiledFunctions() : System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string,System.Reflection.MethodInfo>> =
        [|System.Collections.Generic.KeyValuePair("Ext.answer",typeof<ValidExternProvider>.GetMethod("AnswerNative") |> nonNull)|]
    [<FScriptExternProvider>]
    static member Provide() : ExternalFunction list =
        [ { Name = "Ext.answer"
            Scheme = Forall([], TInt)
            Arity = 0
            Impl = (fun _ _ -> VInt 42L) } ]

type ValidHostContextProvider =
    [<FScriptExternProvider>]
    static member Provide(ctx: HostContext) : ExternalFunction list =
        let marker = System.IO.Path.Combine(ctx.RootDirectory, "provider-registration.requested")
        if System.IO.File.Exists(marker) then
            System.IO.File.WriteAllText(System.IO.Path.Combine(ctx.RootDirectory, "provider-registration.executed"), "registered")
            System.Console.WriteLine("fixture provider registration")
        [ { Name = "Ext.rootDirectory"
            Scheme = Forall([], TString)
            Arity = 0
            Impl = (fun _ _ -> VString ctx.RootDirectory) } ]


[<FScriptHostType("Node")>]
type ProviderNode =
    { [<FScriptVisible>] Value: int64
      Context: HostContext }

[<FScriptHostType("Point", ScriptConstructible = true)>]
type ProviderPoint = { [<FScriptVisible>] X: int64 }

[<FScriptHostType("Protocol.Mode", ScriptConstructible = true)>]
type ProviderMode = Disabled | Enabled of int64

type HostManagedProvider =
    [<FScriptExternProvider>]
    static member Provide(ctx: HostContext) : ExtensionRegistration =
        let descriptor = HostTypes.describe<ProviderNode>()
        let registration = { HostInterop.empty with Types = [descriptor; HostTypes.describe<ProviderPoint>()]; Unions = [HostTypes.describeUnion<ProviderMode>()] }
        { registration with
            Functions =
                [ HostFunctions.create registration "Ext.mode" (fun (mode: ProviderMode) -> mode)
                  HostFunctions.create registration "Ext.node" (fun (n: int64) -> { Value = n; Context = ctx })
                  HostFunctions.create registration "Ext.acceptNode" (fun (node: ProviderNode) ->
                      if node.Context = ctx then node.Value
                      else failwith "Host state was lost")
                  HostFunctions.create registration "Ext.acceptPoint" (fun (point: ProviderPoint) -> point.X) ] }

[<FScriptHostType("NativeCounter")>]
type NativeCounter(value: int64) =
    [<FScriptVisible>]
    member _.Value=value

type CompiledProvider =
    static member Create(value: int64) = NativeCounter(value)
    static member Read(value: NativeCounter) = value.Value
    static member FScriptPureFunctions() : System.Collections.Generic.IEnumerable<string> =
        [| "Ext.createCounter"; "Ext.readCounter" |]
    static member FScriptPureTypes() : System.Collections.Generic.IEnumerable<string> =
        [| "NativeCounter" |]
    // This method must never become an AOT root merely because its provider is loaded.
    static member Unused() = System.Reflection.Assembly.Load("Not.A.Runtime.Dependency") |> ignore; 0L
    [<FScriptExternProvider>]
    static member Provide() : ExtensionRegistration =
        let registration={HostInterop.empty with Types=[HostTypes.describe<NativeCounter>()]}
        {registration with Functions=[HostFunctions.create registration "Ext.createCounter" CompiledProvider.Create
                                      HostFunctions.create registration "Ext.readCounter" CompiledProvider.Read
                                      HostFunctions.create registration "Ext.unusedNative" (fun () -> CompiledProvider.Unused())]}
    static member FScriptCompiledTypes() : System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string,System.Type>> =
        [|System.Collections.Generic.KeyValuePair("NativeCounter",typeof<NativeCounter>)|]
    static member FScriptCompiledFunctions() : System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<string,System.Reflection.MethodInfo>> =
        [| for name,methodName in ["Ext.createCounter","Create";"Ext.readCounter","Read";"Ext.unusedNative","Unused"] do
               yield System.Collections.Generic.KeyValuePair(name,typeof<CompiledProvider>.GetMethod(methodName) |> nonNull) |]

/// Ordinary CLR surface, independent of the provider registration above.
type LibraryItem(value: int64) =
    member _.Value = value
    member _.ReadAsync() = System.Threading.Tasks.Task.FromResult(value)

type RecursiveRows() =
    inherit System.Collections.Generic.List<RecursiveRows>()

/// Ordinary package APIs that mutate their copies and return nested containers.
type NestedCollections =
    // Mimic LINQ names and parameter shapes, but overwrite the supplied storage.
    static member Reverse(values: int64 array) =
        values[0] <- 42L
        values :> seq<int64>

    static member Sum(values: seq<int64>) =
        match values with
        | :? System.Collections.Generic.IList<int64> as items ->
            items[0] <- 42L
            items[0]
        | _ -> raise (System.InvalidOperationException("Expected a writable list copy."))

    static member Rows(rows: int array array) =
        rows[0][0] <- 42
        rows

    static member Groups(rows: System.Collections.Generic.List<System.Collections.Generic.List<int64>>) =
        rows[0].Add(42L)
        rows

    static member Tables(table: System.Collections.Generic.Dictionary<string,byte array>) =
        table["a"][0] <- 42uy
        [|table|] :> seq<_>

    static member NullableRows(rows: (string array | null) array) = rows
    static member Queues() =
        let queue = System.Collections.Generic.Queue<int>()
        queue.Enqueue 42
        System.Collections.Generic.Queue<_>([|queue|])

    static member Invalid(rows: int[,]) = rows
    static member Recursive() = RecursiveRows()

type IReadSlot<'T> =
    abstract Item: int -> 'T with get
    abstract Value: 'T

type Slot<'T>(value: 'T) =
    member val Value = value with get,set
    member this.Item
        with get (index: int) = if index = 0 then this.Value else raise (System.IndexOutOfRangeException())
    member this.Item
        with get (name: string) = if name = "first" then this.Value else raise (System.ArgumentException())
    member _.Echo<'U>(other: 'U) = other
    interface IReadSlot<'T> with
        member this.Value = this.Value
        member this.Item with get (index: int) = this[index]

type Slots =
    static member Make<'T>(value: 'T) = Slot<'T>(value)
    static member Read(slot: IReadSlot<int64>) = slot[0]
    static member View<'T>(slot: IReadSlot<'T>) = slot
    static member StringSlot(value: string) = Slot<string>(value)

type ReferenceOnly<'T when 'T : not struct>(value: 'T) =
    member _.Value = value

type IReading =
    abstract Value: int64 with get,set
    abstract Item: int64 -> int64 with get
    abstract Read: offset:int64 -> int64
    abstract Label: unit -> string
    abstract Shared: unit -> int64

type IAlternate =
    abstract Shared: unit -> int64

type ExplicitResource(initial: int64) =
    let mutable value = initial
    member _.Label() = "public"
    member _.Read(text: string) = text
    member _.Closed = value < 0L
    interface IReading with
        member _.Value with get() = value and set v = value <- v
        member _.Item with get i = value + i
        member _.Read(offset) = value + offset
        member _.Label() = "interface"
        member _.Shared() = value
    interface IAlternate with
        member _.Shared() = -value
    interface System.IDisposable with
        member _.Dispose() = value <- -1L

// Different results make the selected overload observable on every engine.
type SpanProbe() =
    static member Sum(values: int64[]) = -1L
    static member Sum(values: System.ReadOnlySpan<int64>) =
        let mutable total = 0L
        for i = 0 to values.Length - 1 do total <- total + values[i]
        total
    static member Text(text: string) = -1
    static member Text(text: System.ReadOnlySpan<char>) = text.Length
    static member First<'T>(values: 'T[]) = values[1]
    static member First<'T>(values: System.ReadOnlySpan<'T>) = values[0]
    member _.Combine(text: string, values: byte[]) = -1
    member _.Combine(text: System.ReadOnlySpan<char>, values: System.ReadOnlySpan<byte>) =
        text.Length + int values[0]
    static member Output(values: int64[], [<System.Runtime.InteropServices.Out>] size: byref<int>) =
        size <- -1
    static member Output(values: System.ReadOnlySpan<int64>, [<System.Runtime.InteropServices.Out>] size: byref<int>) =
        size <- values.Length
    static member Renamed(values: int64[]) = 1
    static member Renamed(items: System.ReadOnlySpan<int64>) = 2
    static member Nullable(text: string | null) = if isNull text then 3 else 4
    static member Nullable(text: System.ReadOnlySpan<char>) = 5
    static member Ambiguous(x: string, y: string) = 6
    static member Ambiguous(x: System.ReadOnlySpan<char>, y: string) = 7
    static member Ambiguous(x: string, y: System.ReadOnlySpan<char>) = 8
    static member Mutable(values: int64[]) = 9
    static member Mutable(values: System.Span<int64>) = 10
    static member SpanOnly(values: System.ReadOnlySpan<int64>) = values.Length
    static member Width(values: int64[]) = 11
    static member Width(values: System.ReadOnlySpan<int>) = 12
    static member Result(values: int64[]) = 13
    static member Result(values: System.ReadOnlySpan<int64>) = 14L
    static member Constrained<'T>(values: 'T[]) = 15
    static member Constrained<'T when 'T : struct>(values: System.ReadOnlySpan<'T>) = 16
    static member Default(values: int64[], [<System.Runtime.InteropServices.Optional; System.Runtime.InteropServices.DefaultParameterValue(1)>] extra: int) = 17 + extra
    static member Default(values: System.ReadOnlySpan<int64>, [<System.Runtime.InteropServices.Optional; System.Runtime.InteropServices.DefaultParameterValue(2)>] extra: int) = 19 + extra
