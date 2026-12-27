namespace FScript.Language

/// Interpreter-only shortcuts for immutable list heads. Never key by structural equality.
module internal ListAccess =
    let private initialStride = 32
    let private maxSlots = 4096

    type private Entry() =
        let mutable length = -1
        let mutable probes = 0
        let mutable stride = initialStride
        let mutable slots = None

        member _.Length(values: Value list) =
            if length < 0 then length <- values.Length
            length

        member _.TryItem(index, values: Value list) =
            if length >= 0 && index >= length then None
            elif probes < 2 then
                probes <- probes + 1
                List.tryItem index values
            else
                let tails =
                    match slots with
                    | Some existing -> existing
                    | None ->
                        let created = ResizeArray<Value list>()
                        created.Add values
                        slots <- Some created
                        created
                // Extend only as far as requested. Halve the index density when full.
                let slot = min (index / stride) (tails.Count - 1)
                let mutable position = slot * stride
                let mutable tail = tails[slot]
                while position < index && not tail.IsEmpty do
                    tail <- tail.Tail
                    position <- position + 1
                    if position % stride = 0 && not tail.IsEmpty then
                        tails.Add tail
                        if tails.Count = maxSlots then
                            for i = 1 to maxSlots / 2 - 1 do
                                tails[i] <- tails[2 * i]
                            tails.RemoveRange(maxSlots / 2, maxSlots / 2)
                            stride <- stride * 2
                if tail.IsEmpty then
                    length <- position
                    None
                else Some tail.Head

#if FABLE_COMPILER
    let private cache: obj = Fable.Core.JsInterop.emitJsExpr () "new WeakMap()"
    let private access (values: Value list) action =
        let found: obj = Fable.Core.JsInterop.emitJsExpr (cache, values) "$0.get($1)"
        if isNull found then
            let entry = Entry()
            Fable.Core.JsInterop.emitJsExpr (cache, values, entry) "$0.set($1,$2)" |> ignore
            action entry
        else action (unbox<Entry> found)
#else
    let private cache = System.Runtime.CompilerServices.ConditionalWeakTable<Value list, Entry>()
    let private access values action =
        let entry = cache.GetOrCreateValue values
        lock entry (fun () -> action entry)
#endif

    let length values =
        match values with
        | [] -> 0
        | [_] -> 1
        | _ -> access values (fun entry -> entry.Length values)

    let tryItem index values =
        if index < 0L || index > int64 System.Int32.MaxValue then None
        elif index < int64 initialStride || List.isEmpty values then List.tryItem (int index) values
        else access values (fun entry -> entry.TryItem(int index, values))
