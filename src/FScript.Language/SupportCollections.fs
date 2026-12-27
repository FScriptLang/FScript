namespace FScript.Language

open Execution

/// Callback-based helpers use the evaluator trampoline, including sorting and grouping.
module internal SupportCollections =
    let private keyValue = function
        | MKString x -> VString x | MKInt x -> VInt x | MKBounded(r,x) -> VBounded(r,x) | MKBool x -> VBool x
        | MKUnionCase(t,c) -> VUnionCase(t,c,None)
    let private mapKey = function
        | VString x -> MKString x | VInt x -> MKInt x | VBounded(r,x) -> MKBounded(r,x) | VBool x -> MKBool x
        | VUnionCase(t,c,None) -> MKUnionCase(t,c)
        | _ -> invalidArg "key" "Unsupported map key."
    // The index is local to one traversal. Never hash a mutable key, or a
    // float whose NaN equality differs from the platform comparer.
    let private keyIndex equal =
        let positions = System.Collections.Generic.Dictionary<MapKey,int>()
        let other = ResizeArray<Value * int>()
        fun key next ->
            match key with
            | VString _ | VInt _ | VBounded _ | VBool _ ->
                let scalar = mapKey key
                match positions.TryGetValue scalar with
                | true,index -> index
                | _ -> positions.Add(scalar,next); next
            | _ ->
                match other |> Seq.tryFind (fun (previous,_) -> equal key previous) with
                | Some(_,index) -> index
                | None -> other.Add(key,next); next

    let firstOccurrence equal =
        let lookup = keyIndex equal
        let mutable count = 0
        fun key ->
            if lookup key count <> count then false
            else count <- count + 1; true

    let private boolValue = function VBool x -> x | _ -> invalidArg "predicate" "Expected bool."
    let private count value =
        if value < 0L || value > int64 System.Int32.MaxValue then invalidArg "count" "Count must be between 0 and 2147483647."
        int value
    let private compareKey left right =
        match left,right with
        | VInt a,VInt b | VBounded(_,a),VBounded(_,b) -> compare a b
        | VFloat a,VFloat b -> compare a b
        | VString a,VString b -> System.Math.Sign(System.String.CompareOrdinal(a,b))
        | VBool a,VBool b -> compare a b
        | VUnit,VUnit -> 0
        | _ -> invalidArg "projection" "List.sortBy requires scalar keys; use List.sortWith for composite keys."

    // A private snapshot and one scratch buffer preserve the same comparison
    // order even when a comparer suspends.
    let private sort comparer (items: 'a array) = execution {
        let n = items.Length
        if n < 2 then return items else
        let mutable input = items
        let mutable output = Array.zeroCreate n
        let mutable width = 1
        while width < n do
            let mutable start = 0
            while start < n do
                let middle = start + min width (n-start)
                let finish = middle + min width (n-middle)
                let mutable left = start
                let mutable right = middle
                let mutable dest = start
                while left < middle && right < finish do
                    let! order = comparer input[left] input[right]
                    if order <= 0 then
                        output[dest] <- input[left]
                        left <- left + 1
                    else
                        output[dest] <- input[right]
                        right <- right + 1
                    dest <- dest + 1
                if left < middle then Array.blit input left output dest (middle-left)
                elif right < finish then Array.blit input right output dest (finish-right)
                start <- finish
            let previous = input
            input <- output
            output <- previous
            width <- width + min width (n-width)
        return input
    }

    let invoke equal apply apply2 name arguments = execution {
        let apply3 callback a b c = execution { let! next = apply2 callback a b in return! apply next c }
        let predicate callback value = execution { let! result = apply callback value in return boolValue result }
        let rec every callback wanted = function
            | [] -> Execution.result wanted
            | head::tail -> execution {
                let! result = predicate callback head
                if result <> wanted then return result else return! every callback wanted tail
              }
        let rec span callback acc = function
            | [] -> Execution.result (List.rev acc,[])
            | head::tail as remaining -> execution {
                let! keep = predicate callback head
                if keep then return! span callback (head::acc) tail else return List.rev acc,remaining
              }
        match name,arguments with
        | "List.isEmpty",[VList values] -> return VBool values.IsEmpty
        | "List.forall",[callback;VList values] -> let! result = every callback true values in return VBool result
        | "List.mapi",[callback;VList values] ->
            let! result = values |> List.mapi (fun i value -> i,value) |> Execution.map (fun (i,value) -> apply2 callback (VInt(int64 i)) value)
            return VList result
        | "List.indexed",[VList values] -> return VList(List.mapi (fun i value -> VTuple[VInt(int64 i);value]) values)
        | "List.init",[VInt n;callback] ->
            let! result = [0 .. count n - 1] |> Execution.map (fun i -> apply callback (VInt(int64 i)))
            return VList result
        | "List.take",[VInt n;VList values] -> 
            let n=count n
            if n>values.Length then invalidArg "count" "Count exceeds list length."
            return VList(List.take n values)
        | "List.skip",[VInt n;VList values] -> 
            let n=count n
            if n>values.Length then invalidArg "count" "Count exceeds list length."
            return VList(List.skip n values)
        | "List.takeWhile",[callback;VList values] -> let! (left,_) = span callback [] values in return VList left
        | "List.skipWhile",[callback;VList values] -> let! (_,right) = span callback [] values in return VList right
        | "List.partition",[callback;VList values] ->
            let! (yes,no) =
                values |> Execution.fold (fun (yes,no) value -> execution {
                    let! keep = predicate callback value
                    return if keep then value::yes,no else yes,value::no
                }) ([],[])
            return VTuple[VList(List.rev yes);VList(List.rev no)]
        | "List.zip",[VList left;VList right] -> return VList(List.zip left right |> List.map (fun (a,b) -> VTuple[a;b]))
        | "List.unzip",[VList values] ->
            let left,right = values |> List.map (function VTuple[a;b] -> a,b | _ -> invalidArg "pairs" "Expected pairs.") |> List.unzip
            return VTuple[VList left;VList right]
        | "List.chunkBySize",[VInt n;VList values] -> return VList(List.chunkBySize (count n) values |> List.map VList)
        | "List.scan",[callback;initial;VList values] ->
            let! (_,states) =
                values |> Execution.fold (fun (state,states) value -> execution {
                    let! next = apply2 callback state value
                    return next,next::states
                }) (initial,[initial])
            return VList(List.rev states)
        | "List.sortWith",[callback;VList values] ->
            let comparer a b = execution {
                let! result = apply2 callback a b
                return match result with VInt n -> compare n 0L | _ -> invalidArg "comparer" "Expected int."
            }
            let! result = sort comparer (List.toArray values)
            return VList(Array.toList result)
        | "List.sortBy",[callback;VList values] ->
            let decorated = Array.zeroCreate values.Length
            let mutable i = 0
            for value in values do
                let! key = apply callback value
                compareKey key key |> ignore
                decorated[i] <- key,value
                i <- i + 1
            let! result = sort (fun (x,_) (y,_) -> Execution.result(compareKey x y)) decorated
            return VList(List.init result.Length (fun i -> snd result[i]))
        | ("List.distinctBy" | "List.groupBy" | "List.countBy"),[callback;VList values] ->
            let lookup = keyIndex equal
            let groups = ResizeArray<Value * Value list>()
            for value in values do
                let! key = apply callback value
                let index = lookup key groups.Count
                if index = groups.Count then groups.Add(key,[value])
                elif name <> "List.distinctBy" then
                    let original,items = groups.[index]
                    groups.[index] <- original,value::items
            return VList(groups |> Seq.map (fun (key,items) ->
                if name="List.countBy" then VTuple[key;VInt(int64 items.Length)]
                elif name="List.groupBy" then VTuple[key;VList(List.rev items)]
                else List.head items) |> Seq.toList)
        | "Map.keys",[VMap values] -> return VList(values |> Map.toList |> List.map (fst >> keyValue))
        | "Map.values",[VMap values] -> return VList(values |> Map.toList |> List.map snd)
        | "Map.toList",[VMap values] -> return VList(values |> Map.toList |> List.map (fun (key,value) -> VTuple[keyValue key;value]))
        | ("Map.exists" | "Map.forall"),[callback;VMap values] ->
            let wanted = name="Map.forall"
            let rec loop = function
                | [] -> Execution.result wanted
                | (key,value)::tail -> execution {
                    let! result = apply2 callback (keyValue key) value
                    if boolValue result <> wanted then return boolValue result else return! loop tail
                }
            let! result = loop (Map.toList values)
            return VBool result
        | "Map.update",[key;callback;VMap values] ->
            let key = mapKey key
            let! next = apply callback (VOption(Map.tryFind key values))
            return match next with
                   | VOption None -> VMap(Map.remove key values)
                   | VOption(Some value) -> VMap(Map.add key value values)
                   | _ -> invalidArg "updater" "Expected option."
        | "Map.mergeWith",[callback;VMap left;VMap right] ->
            let! result =
                Map.toList right |> Execution.fold (fun state (key,value) -> execution {
                    match Map.tryFind key state with
                    | None -> return Map.add key value state
                    | Some previous -> let! merged = apply3 callback (keyValue key) previous value in return Map.add key merged state
                }) left
            return VMap result
        | "Option.bind",[callback;VOption(Some value)] -> return! apply callback value
        | "Option.bind",[_;VOption None] -> return VOption None
        | "Option.flatten",[VOption(Some value)] -> return value
        | "Option.flatten",[VOption None] -> return VOption None
        | "Option.filter",[callback;VOption(Some value)] -> let! keep = predicate callback value in return VOption(if keep then Some value else None)
        | "Option.filter",[_;VOption None] -> return VOption None
        | "Option.orElse",[fallback;VOption None] -> return fallback
        | "Option.orElseWith",[callback;VOption None] -> return! apply callback VUnit
        | ("Option.orElse" | "Option.orElseWith"),[_;value] -> return value
        | "Option.map2",[callback;VOption(Some left);VOption(Some right)] -> let! result = apply2 callback left right in return VOption(Some result)
        | "Option.map2",[_;_;_] -> return VOption None
        | "Option.toList",[VOption value] -> return VList(Option.toList value)
        | _ -> return SupportLibrary.invokeScalar name arguments
    }
