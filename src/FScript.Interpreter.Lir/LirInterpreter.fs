namespace FScript.Compiler

open System.Threading
open FScript.Language

type InterpreterContext =
    { ScriptName: string option
      Arguments: string list }

type LirValue =
    | VUnit
    | VInt of int64
    | VBounded of IntegerRange * int64
    | VConvert of Type
    | VFloat of float
    | VBool of bool
    | VString of string
    | VTuple of LirValue list
    | VList of LirValue list
    | VRecord of Map<string, LirValue>
    | VOption of LirValue option
    | VUnion of string * string * LirValue option
    | VMap of (LirValue * LirValue) list
    | VIntrinsic of string * LirValue list
    | VExternal of string * int * LirValue list
    | VTypeToken of Type
    | VRuntimeContext
    | VPending of TaskHandle
    | VNative of HostTypeDescriptor * obj
    | VTargetImport of string * string * int * LirValue list
    | VClosure of Lir.SymbolId * string * Lir.Expression * Map<Lir.SymbolId, LirValue> ref

type ExecutionResult =
    { Value: LirValue
      Stdout: string list
      ExitCode: int }

type HostExternal =
    { Name: string
      Invoke: LirValue list -> Result<LirValue, string> }

type LoadedProgram =
    internal
        { Program: Lir.Program
          Environment: Map<Lir.SymbolId, LirValue>
          Exports: Map<string, LirValue>
          HostExternals: Map<string, HostExternal> }

type LoadResult =
    { Program: LoadedProgram
      Value: LirValue
      Stdout: string list
      ExitCode: int }

module LirInterpreter =
    let private currentExitCode = AsyncLocal<int ref>()
    let private currentOutput = AsyncLocal<ResizeArray<string>>()
    let private currentFunctions = AsyncLocal<Map<Lir.FunctionId, Lir.Function>>()
    let private currentHostExternals = AsyncLocal<Map<string, HostExternal>>()
    let private currentTypeDefinitions = AsyncLocal<Map<string, Type>>()
    let private constantValue = function
        | Lir.Enum e ->
            VNative({ Name = e.TypeName; Fields = Map.empty; HostManaged = true; TypeParameters = [] },e)
        | Lir.Unit -> VUnit | Lir.Int value -> VInt value | Lir.Float value -> VFloat value
        | Lir.Bool value -> VBool value | Lir.String value -> VString value

    let rec private equal left right =
        match left, right with
        | VNative(_,(:? EnumValue as a)), VNative(_,(:? EnumValue as b)) -> a.TypeName = b.TypeName && a.Bits = b.Bits
        | VNative _, VNative _ -> invalidOp "CLR objects do not support structural equality."
        | VUnit, VUnit -> true
        | VBounded(r,a), VBounded(s,b) -> r = s && a = b
        | VInt a, VInt b -> a = b
        | VFloat a, VFloat b -> a = b
        | VBool a, VBool b -> a = b
        | VString a, VString b -> a = b
        | VTuple a, VTuple b | VList a, VList b -> a.Length = b.Length && List.forall2 equal a b
        | VRecord a, VRecord b -> a.Count = b.Count && (a |> Map.forall (fun key value -> b |> Map.tryFind key |> Option.exists (equal value)))
        | VOption None, VOption None -> true
        | VOption(Some a), VOption(Some b) -> equal a b
        | VUnion(aType, aCase, aValue), VUnion(bType, bCase, bValue) -> aType = bType && aCase = bCase && equal (VOption aValue) (VOption bValue)
        | VMap a, VMap b -> a.Length = b.Length && List.forall2 (fun (ak, av) (bk, bv) -> equal ak bk && equal av bv) a b
        | VTypeToken a, VTypeToken b -> a = b
        | _ -> false

    let rec private formatValue = function
        | VUnit -> "()" | VInt value | VBounded(_,value) -> string value | VFloat value -> value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
        | VBool value -> value.ToString().ToLowerInvariant() | VString value -> value
        | VTuple values -> "(" + (values |> List.map formatValue |> String.concat ", ") + ")"
        | VList values -> "[" + (values |> List.map formatValue |> String.concat ";") + "]"
        | VRecord fields ->
            let rendered = fields |> RecordField.visible |> Map.toList |> List.map (fun (name, value) -> name + " = " + formatValue value) |> String.concat "; "
            "{ " + rendered + " }"
        | VOption None -> "None" | VOption(Some value) -> $"Some {formatValue value}"
        | VUnion(_, caseName, None) -> caseName | VUnion(_, caseName, Some value) -> $"{caseName} {formatValue value}"
        | VMap entries ->
            entries
            |> List.map (fun (key, value) ->
                let renderedKey =
                    match key with
                    | VString text -> "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
                    | _ -> formatValue key
                $"{renderedKey} => {formatValue value}")
            |> String.concat "; "
            |> fun value -> "map { " + value + " }"
        | VClosure _ -> "<function>"
        | VConvert _ | VIntrinsic _ -> "<intrinsic>"
        | VExternal _ -> "<external>"
        | VTypeToken value -> $"<type {Types.typeToString value}>"
        | VRuntimeContext -> "<runtime-context>"
        | VPending _ -> "<task>"
        | VNative(_,(:? EnumValue as e)) -> string e
        | VNative(d,_) -> $"<{Types.displayName d.Name}>"
        | VTargetImport _ -> "<target-import>"

    let private fail code span message =
        Error { Code = code; Stage = Interpreter; Message = message; Span = Some span }

    let private intrinsicArity name =
        let scheme =
            FScript.Language.BuiltinSignatures.builtinSchemes
            |> Map.tryFind name
            |> Option.orElseWith (fun () -> RuntimeIntrinsics.schemes |> Map.tryFind name)
            |> Option.defaultWith (fun () -> invalidArg "name" $"Unknown intrinsic '{name}'.")
        let (Forall(_, valueType)) = scheme
        let rec count = function TFun(_, result) -> 1 + count result | _ -> 0
        count valueType

    let rec private arityFromType = function TFun(_, result) -> 1 + arityFromType result | _ -> 0

    exception private SupportCallbackFailure of CompilerDiagnostic

    let private toLanguageMap convert entries =
        Value.VMap(entries |> List.map (fun (key,value) ->
            let key =
                match key with
                | VString x -> MKString x | VInt x -> MKInt x | VBounded(r,x) -> MKBounded(r,x) | VBool x -> MKBool x
                | VUnion(t,c,None) -> MKUnionCase(t,c)
                | _ -> invalidOp "Unsupported map key."
            key,convert value) |> Map.ofList)

    let private fromLanguageMap convert entries =
        VMap(entries |> Map.toList |> List.map (fun (key,value) ->
            let key =
                match key with
                | MKString x -> VString x | MKInt x -> VInt x | MKBounded(r,x) -> VBounded(r,x) | MKBool x -> VBool x
                | MKUnionCase(t,c) -> VUnion(t,c,None)
            key,convert value))

    // Adapt only values at the boundary; library callback execution remains owned by LIR.
    let private invokeSupport apply span name arguments =
        let functions = System.Collections.Generic.Dictionary<ExternalFunction,LirValue>(HashIdentity.Reference)
        let rec toLanguage = function
            | VUnit -> Value.VUnit | VInt x -> Value.VInt x | VBounded(r,x) -> Value.VBounded(r,x) | VFloat x -> Value.VFloat x
            | VBool x -> Value.VBool x | VString x -> Value.VString x
            | VList xs -> Value.VList(List.map toLanguage xs)
            | VTuple xs -> Value.VTuple(List.map toLanguage xs)
            | VRecord fields -> Value.VRecord(Map.map (fun _ -> toLanguage) fields)
            | VOption value -> Value.VOption(Option.map toLanguage value)
            | VUnion(t,c,p) -> Value.VUnionCase(t,c,Option.map toLanguage p)
            | VTypeToken t -> Value.VTypeToken t
            | VPending handle -> Value.VTask handle
            | VMap entries -> toLanguageMap toLanguage entries
            | value ->
                let callback : ExternalFunction =
                    { RequiredPermissions = FScript.Language.HostPermissions.None; Name = "<lir callback>"; Arity = 1; Scheme = Forall([],TFun(TUnit,TUnit))
                      Impl = fun _ -> function
                          | [argument] -> match apply value (fromLanguage argument) with
                                          | Ok result -> toLanguage result
                                          | Error errors -> raise (SupportCallbackFailure errors)
                          | _ -> invalidOp "Expected one callback argument." }
                functions.Add(callback,value)
                Value.VExternal(callback,[])
        and fromLanguage = function
            | Value.VUnit -> VUnit | Value.VInt x -> VInt x | Value.VBounded(r,x) -> VBounded(r,x) | Value.VFloat x -> VFloat x
            | Value.VBool x -> VBool x | Value.VString x -> VString x
            | Value.VList xs -> VList(List.map fromLanguage xs)
            | Value.VTuple xs -> VTuple(List.map fromLanguage xs)
            | Value.VRecord fields -> VRecord(Map.map (fun _ -> fromLanguage) fields)
            | Value.VOption value -> VOption(Option.map fromLanguage value)
            | Value.VUnionCase(t,c,p) -> VUnion(t,c,Option.map fromLanguage p)
            | Value.VTypeToken t -> VTypeToken t
            | Value.VTask handle -> VPending handle
            | Value.VMap entries -> fromLanguageMap fromLanguage entries
            | Value.VExternal(callback,[]) when functions.ContainsKey callback -> functions[callback]
            | _ -> invalidOp "Unsupported library result."
        let rec context () : ExternalCallContext =
            { CheckPermissions = (fun _ -> ()); Session = obj()
              IsActive = (fun () -> true)
              CheckRuntime = ignore
              SetExitCode = ignore
              SpawnTask = fun _ -> invalidOp "No task capability."
              AwaitTask = fun _ -> invalidOp "No task capability."
              Apply = fun callback argument ->
                  match callback with
                  | Value.VExternal(fn,[]) -> fn.Impl (context()) [argument]
                  | _ -> invalidOp "Expected callback." }
        try
            let fn = BuiltinFunctions.builtinExterns |> List.find (fun fn -> fn.Name = name)
            fn.Impl (context()) (List.map toLanguage arguments) |> fromLanguage |> Ok
        with
        | SupportCallbackFailure errors -> Error errors
        | EvalException error -> fail "FSI3022" span error.Message
        | :? System.ArgumentException as error -> fail "FSI3022" span error.Message
        | :? System.OverflowException -> fail "FSI3022" span "Integer overflow."

    // Keys are restricted to scalar values and payload-free cases. Preserve
    // the interpreter's rendered-key traversal order, sorting only once.
    let private finishMap (entries: System.Collections.Generic.Dictionary<LirValue, LirValue>) =
        entries
        |> Seq.map (fun entry -> entry.Key, entry.Value)
        |> Seq.sortBy (fst >> formatValue)
        |> Seq.toList
        |> VMap

    let private tryItem index values =
        if index < 0L || index > int64 System.Int32.MaxValue then None
        else List.tryItem (int index) values

    let private invokeIntrinsic apply preparePair span name arguments =
        let unsupported () = fail "FSI3020" span $"Intrinsic '{name}' is not yet executable in LIR."
        let expectBool = function Ok(VBool value) -> Ok value | Ok _ -> fail "FSI3022" span $"Intrinsic '{name}' callback must return bool." | Error errors -> Error errors
        let rec mapCallback callback acc = function
            | [] -> Ok(List.rev acc)
            | value :: rest -> apply callback value |> Result.bind (fun mapped -> mapCallback callback (mapped :: acc) rest)
        let rec filterCallback callback acc = function
            | [] -> Ok(List.rev acc)
            | value :: rest -> apply callback value |> expectBool |> Result.bind (fun keep -> filterCallback callback (if keep then value :: acc else acc) rest)
        let mapSet key value entries =
            let rec loop acc = function
                | [] -> List.rev ((key, value) :: acc)
                | (existing, _) :: rest when equal existing key -> List.rev acc @ ((key, value) :: rest)
                | entry :: rest -> loop (entry :: acc) rest
            loop [] entries |> List.sortBy (fst >> formatValue)
        match name, arguments with
        | "Env.setExitCode", [VInt code] when code >= 0L && code <= 255L -> currentExitCode.Value.Value <- int code; Ok VUnit
        | "Env.setExitCode", [VInt _] -> fail "FSI3027" span "Env.setExitCode expects a code between 0 and 255."
        | "Console.readLine", [ VUnit ] ->
            match System.Console.ReadLine() with
            | null -> Ok(VOption None)
            | value -> Ok(VOption(Some(VString value)))
        | "Console.writeLine", [ VString value ] ->
            let output = currentOutput.Value
            lock output (fun () -> output.Add(value))
            Ok VUnit
        | "Fs.readText", [ VString path ] ->
            try Ok(VOption(Some(VString(System.IO.File.ReadAllText(path)))))
            with _ -> Ok(VOption None)
        | name, arguments when Set.contains name SupportLibrary.names -> invokeSupport apply span name arguments
        | "ignore", [ _ ] -> Ok VUnit
        | "Int.tryParse", [ VString value ] -> match System.Int64.TryParse value with true, parsed -> Ok(VOption(Some(VInt parsed))) | _ -> Ok(VOption None)
        | "Float.tryParse", [ VString value ] -> match System.Double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with true, parsed -> Ok(VOption(Some(VFloat parsed))) | _ -> Ok(VOption None)
        | "Bool.tryParse", [ VString value ] -> match System.Boolean.TryParse value with true, parsed -> Ok(VOption(Some(VBool parsed))) | _ -> Ok(VOption None)
        | "Int.toString", [ VInt value ] -> Ok(VString(string value))
        | "Float.toString", [ VFloat value ] -> Ok(VString(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))
        | "Bool.toString", [ VBool value ] -> Ok(VString(value.ToString().ToLowerInvariant()))
        | "String.replace", [ VString oldValue; VString newValue; VString value ] -> Ok(VString(if oldValue = "" then value else value.Replace(oldValue, newValue)))
        | "String.indexOf", [ VString needle; VString value ] -> let index = value.IndexOf(needle, System.StringComparison.Ordinal) in Ok(VOption(if index < 0 then None else Some(VInt(int64 index))))
        | "String.toLower", [ VString value ] -> Ok(VString(value.ToLowerInvariant()))
        | "String.toUpper", [ VString value ] -> Ok(VString(value.ToUpperInvariant()))
        | "String.substring", [ VInt start; VInt length; VString value ] when start >= 0L && length >= 0L && start + length <= int64 value.Length -> Ok(VOption(Some(VString(value.Substring(int start, int length)))))
        | "String.substring", [ VInt _; VInt _; VString _ ] -> Ok(VOption None)
        | "String.concat", [ VString separator; VList values ] -> values |> List.choose (function VString value -> Some value | _ -> None) |> String.concat separator |> VString |> Ok
        | "String.split", [ VString separator; VString value ] -> value.Split([| separator |], System.StringSplitOptions.None) |> Array.toList |> List.map VString |> VList |> Ok
        | "String.endsWith", [ VString suffix; VString value ] -> Ok(VBool(value.EndsWith(suffix, System.StringComparison.Ordinal)))
        | "List.length", [ VList values ] -> Ok(VInt(int64 values.Length))
        | "List.empty", [] -> Ok(VList [])
        | "List.map", [ callback; VList values ] -> mapCallback callback [] values |> Result.map VList
        | "List.iter", [ callback; VList values ] ->
            let rec loop = function
                | [] -> Ok VUnit
                | value :: rest -> apply callback value |> Result.bind (fun _ -> loop rest)
            loop values
        | "List.choose", [ callback; VList values ] ->
            mapCallback callback [] values |> Result.bind (fun mapped ->
                mapped |> List.fold (fun state value ->
                    match state, value with
                    | Ok acc, VOption(Some item) -> Ok(item :: acc)
                    | Ok acc, VOption None -> Ok acc
                    | Ok _, _ -> fail "FSI3022" span "List.choose callback must return option."
                    | Error errors, _ -> Error errors) (Ok []) |> Result.map (List.rev >> VList))
        | "List.collect", [ callback; VList values ] ->
            mapCallback callback [] values |> Result.bind (fun mapped ->
                mapped |> List.fold (fun state value ->
                    match state, value with Ok acc, VList items -> Ok(items :: acc) | Ok _, _ -> fail "FSI3022" span "List.collect callback must return list." | Error errors, _ -> Error errors) (Ok []) |> Result.map (List.rev >> List.concat >> VList))
        | "List.exists", [ callback; VList values ] ->
            let rec loop = function [] -> Ok(VBool false) | value :: rest -> apply callback value |> expectBool |> Result.bind (fun found -> if found then Ok(VBool true) else loop rest)
            loop values
        | "List.rev", [ VList values ] -> Ok(VList(List.rev values))
        | "List.distinct", [ VList values ] -> values |> List.fold (fun acc value -> if List.exists (equal value) acc then acc else acc @ [ value ]) [] |> VList |> Ok
        | "List.fold", [ callback; state; VList values ] ->
            let step = preparePair callback
            let rec loop acc = function
                | [] -> Ok acc
                | value :: rest ->
                    match step acc value with
                    | Ok next -> loop next rest
                    | Error error -> Error error
            loop state values
        | "List.filter", [ callback; VList values ] -> filterCallback callback [] values |> Result.map VList
        | "List.tryFind", [ callback; VList values ] ->
            let rec loop = function [] -> Ok(VOption None) | value :: rest -> apply callback value |> expectBool |> Result.bind (fun found -> if found then Ok(VOption(Some value)) else loop rest)
            loop values
        | "List.tryGet", [ callback; VList values ] ->
            let rec loop index = function [] -> Ok(VOption None) | value :: rest -> apply callback value |> expectBool |> Result.bind (fun found -> if found then Ok(VOption(Some(VInt index))) else loop (index + 1L) rest)
            loop 0L values
        | "List.tryItem", [ VInt index; VList values ] -> Ok(VOption(tryItem index values))
        | "List.tryHead", [ VList values ] -> Ok(VOption(List.tryHead values))
        | "List.tail", [ VList(_ :: tail) ] -> Ok(VList tail)
        | "List.tail", [ VList [] ] -> fail "FSI3022" span "List.tail expects a non-empty list."
        | "List.append", [ VList left; VList right ] -> Ok(VList(left @ right))
        | "List.contains", [ value; VList values ] -> Ok(VBool(List.exists (equal value) values))
        | "Option.isNone", [ VOption value ] -> Ok(VBool value.IsNone)
        | "Option.isSome", [ VOption value ] -> Ok(VBool value.IsSome)
        | "Option.defaultValue", [ fallback; VOption value ] -> Ok(Option.defaultValue fallback value)
        | "Option.defaultWith", [ fallback; VOption(Some value) ] -> Ok value
        | "Option.defaultWith", [ fallback; VOption None ] -> apply fallback VUnit
        | "Option.map", [ callback; VOption(Some value) ] -> apply callback value |> Result.map (Some >> VOption)
        | "Option.map", [ _; VOption None ] -> Ok(VOption None)
        | "Map.empty", [] -> Ok(VMap [])
        | "Map.count", [ VMap entries ] -> Ok(VInt(int64 entries.Length))
        | "Map.containsKey", [ key; VMap entries ] -> Ok(VBool(entries |> List.exists (fst >> equal key)))
        | "Map.tryGet", [ key; VMap entries ] -> Ok(VOption(entries |> List.tryPick (fun (itemKey, value) -> if equal itemKey key then Some value else None)))
        | "Map.add", [ key; value; VMap entries ] -> Ok(VMap(mapSet key value entries))
        | "Map.ofList", [ VList pairs ] ->
            let entries = System.Collections.Generic.Dictionary<LirValue, LirValue>()
            let rec build = function
                | [] -> Ok(finishMap entries)
                | VTuple [key; value] :: rest ->
                    entries[key] <- value
                    build rest
                | _ -> fail "FSI3022" span "Map.ofList expects key/value tuples."
            build pairs
        | "Map.fold", [ callback; state; VMap entries ] ->
            entries |> List.fold (fun result (key, value) -> result |> Result.bind (fun current -> apply callback current |> Result.bind (fun withKey -> apply withKey key |> Result.bind (fun withValue -> apply withValue value)))) (Ok state)
        | "Map.filter", [ callback; VMap entries ] ->
            let rec loop acc = function [] -> Ok(VMap(List.rev acc)) | (key, value as entry) :: rest -> apply callback key |> Result.bind (fun partial -> apply partial value |> expectBool |> Result.bind (fun keep -> loop (if keep then entry :: acc else acc) rest))
            loop [] entries
        | "Map.choose", [ callback; VMap entries ] ->
            let rec loop acc = function
                | [] -> Ok(VMap(List.rev acc))
                | (key, value) :: rest -> apply callback key |> Result.bind (fun partial -> apply partial value |> Result.bind (function VOption(Some chosen) -> loop ((key, chosen) :: acc) rest | VOption None -> loop acc rest | _ -> fail "FSI3022" span "Map.choose callback must return option."))
            loop [] entries
        | "Map.map", [ callback; VMap entries ] ->
            let rec loop acc = function [] -> Ok(VMap(List.rev acc)) | (key, value) :: rest -> apply callback value |> Result.bind (fun mapped -> loop ((key, mapped) :: acc) rest)
            loop [] entries
        | "Map.iter", [ callback; VMap entries ] ->
            let rec loop = function [] -> Ok VUnit | (key, value) :: rest -> apply callback key |> Result.bind (fun partial -> apply partial value |> Result.bind (fun _ -> loop rest))
            loop entries
        | "Map.remove", [ key; VMap entries ] -> Ok(VMap(entries |> List.filter (fst >> equal key >> not)))
        | _ -> unsupported ()

    let rec private matchPlan (plan: Lir.PatternPlan) value =
        let rec matchesType expected item =
            match expected, item with
            | TTask _, VPending _ -> true
            | TBounded r, VBounded(s,n) -> r = s && r.Contains n
            | TUnit, VUnit | TInt, VInt _ | TFloat, VFloat _ | TBool, VBool _ | TString, VString _ | TTypeToken, VTypeToken _ -> true
            | TApplied _, _ ->
                match Types.expand currentTypeDefinitions.Value expected, item with
                | TUnion (name, cases), VUnion (actualName, caseName, payload) when name = actualName ->
                    match cases.TryFind caseName, payload with
                    | Some None, None -> true
                    | Some (Some payloadType), Some value -> matchesType payloadType value
                    | _ -> false
                | expanded, _ -> expanded <> expected && matchesType expanded item
            | TTuple types, VTuple values -> types.Length = values.Length && List.forall2 matchesType types values
            | TList itemType, VList values -> values |> List.forall (matchesType itemType)
            | TOption _, VOption None -> true
            | TOption itemType, VOption(Some value) -> matchesType itemType value
            | (TRecord fields | TRecordShape(_,fields,_) | THostManaged(_,fields)), VRecord values -> fields |> Map.forall (fun name fieldType -> values |> Map.tryFind name |> Option.exists (matchesType fieldType))
            | TMap(keyType, valueType), VMap entries -> entries |> List.forall (fun (key, value) -> matchesType keyType key && matchesType valueType value)
            | TUnion(typeName, _), VUnion(valueType, _, _) | TNamed typeName, VUnion(valueType, _, _) -> typeName = valueType
            | TNamed _, VRecord _ -> true
            | TFun _, (VClosure _ | VConvert _ | VIntrinsic _ | VExternal _) -> true
            | TVar _, _ -> true
            | _ -> false
        let rec project (item: LirValue) (projection: Lir.ProjectionStep list) =
            match projection with
            | [] -> Some item
            | step :: rest ->
                let next =
                    match step, item with
                    | Lir.ListHead, VList(head :: _) -> Some head
                    | Lir.ListTail, VList(_ :: tail) -> Some(VList tail)
                    | Lir.TupleItem index, VTuple items when index >= 0 && index < items.Length -> Some items.[index]
                    | Lir.RecordField name, VRecord fields -> Map.tryFind name fields
                    | Lir.OptionValue, VOption(Some inner) -> Some inner
                    | Lir.UnionPayload, VUnion(_, _, Some inner) -> Some inner
                    | _ -> None
                next |> Option.bind (fun inner -> project inner rest)
        let addBinding (bindings: Map<Lir.SymbolId, LirValue>) id item =
            match Map.tryFind id bindings with
            | Some existing when not (equal existing item) -> None
            | _ -> Some(Map.add id item bindings)
        let rec run (currentPlan: Lir.PatternPlan) (root: LirValue) (bindings: Map<Lir.SymbolId, LirValue>) =
            if not (currentPlan.Checks |> List.forall (fun item ->
                // Checks are evaluated against the plan's current root.
                match item with
                | Lir.LiteralCheck(projection, literal) ->
                    project root projection |> Option.exists (fun value ->
                        match literal, value with
                        | Lir.Int n, VBounded(_,actual) -> n = actual
                        | _ -> equal (constantValue literal) value)
                | Lir.EmptyListCheck projection -> project root projection |> Option.exists (function VList [] -> true | _ -> false)
                | Lir.NonEmptyListCheck projection -> project root projection |> Option.exists (function VList(_ :: _) -> true | _ -> false)
                | Lir.TupleArityCheck(projection, arity) -> project root projection |> Option.exists (function VTuple items -> items.Length = arity | _ -> false)
                | Lir.RecordFieldCheck(projection, name) -> project root projection |> Option.exists (function VRecord fields -> Map.containsKey name fields | _ -> false)
                | Lir.SomeCheck projection -> project root projection |> Option.exists (function VOption(Some _) -> true | _ -> false)
                | Lir.NoneCheck projection -> project root projection |> Option.exists (function VOption None -> true | _ -> false)
                | Lir.UnionCaseCheck(projection, typeName, caseName, hasPayload) -> project root projection |> Option.exists (function VUnion(actualType, actualCase, payload) -> actualType = typeName && actualCase = caseName && payload.IsSome = hasPayload | _ -> false)
                | Lir.TypeCheck(projection, expected) -> project root projection |> Option.exists (matchesType expected))) then None
            else
                let withBindings =
                    currentPlan.Bindings
                    |> List.fold (fun state binding ->
                        state |> Option.bind (fun env -> project root binding.Projection |> Option.bind (addBinding env binding.Id))) (Some bindings)
                let runMap env (mapPlan: Lir.MapPlan) =
                    project root mapPlan.Projection
                    |> Option.bind (function
                        | VMap entries ->
                            let rec clauses current remaining locallyBound (pending: Lir.MapClausePlan list) =
                                match pending with
                                | [] ->
                                    match mapPlan.Tail with
                                    | Some tail -> run tail (VMap remaining) current
                                    | None when not mapPlan.RequireEmptyRemainder || remaining.IsEmpty -> Some current
                                    | None -> None
                                | clause :: rest ->
                                    let candidates =
                                        if Lir.simpleKeyBinding clause.Key |> Option.exists (fun id -> not (Set.contains id locallyBound)) then remaining |> List.truncate 1
                                        else remaining
                                    candidates
                                    |> List.indexed
                                    |> List.tryPick (fun (index, (key, item)) ->
                                        run clause.Key key current
                                        |> Option.bind (fun withKey -> run clause.Value item withKey)
                                        |> Option.map (fun withValue -> index,withValue))
                                    |> Option.bind (fun (index,withValue) ->
                                        let next = remaining |> List.indexed |> List.choose (fun (position, entry) -> if position=index then None else Some entry)
                                        let local=Set.union locallyBound (Set.union (Lir.planBindingIds clause.Key) (Lir.planBindingIds clause.Value))
                                        clauses withValue next local rest)
                            clauses env entries Set.empty mapPlan.Clauses
                        | _ -> None)
                currentPlan.Maps |> List.fold (fun state mapPlan -> state |> Option.bind (fun env -> runMap env mapPlan)) withBindings
        run plan value Map.empty

    // A call starts from its captured map, never from the caller's locals.
    // Tail calls therefore discard the entire previous frame.
    [<NoEquality; NoComparison>]
    type private Frame =
        | Root of Map<Lir.SymbolId, LirValue>
        | Argument of Lir.SymbolId * LirValue * Map<Lir.SymbolId, LirValue>
        | Local of Lir.SymbolId * LirValue * Frame

        member frame.Lookup id =
            let rec loop = function
                | Local(key, value, _) | Argument(key, value, _) when key = id -> ValueSome value
                | Local(_, _, parent) -> loop parent
                | Root bindings | Argument(_, _, bindings) ->
                    match bindings.TryFind id with Some value -> ValueSome value | None -> ValueNone
            loop frame

        member frame.Snapshot =
            match frame with
            | Root bindings -> bindings
            | Argument(key, value, bindings) -> bindings.Add(key, value)
            | Local(key, value, parent) -> parent.Snapshot.Add(key, value)

    let rec private evaluate (environment: Frame) (expression: Lir.Expression) =
        match expression.Node with
        | Lir.Constant(Lir.Int n) ->
            match expression.Type with
            | TBounded r -> Ok(VBounded(r,n))
            | _ -> Ok(VInt n)
        | Lir.Constant value ->
            Ok(constantValue value)
        | Lir.Load id ->
            match environment.Lookup id with
            | ValueSome value -> Ok value
            | ValueNone -> fail "FSI3001" expression.Span (sprintf "Unknown LIR symbol %%%d." (Lir.symbolNumber id))
        | Lir.MakeClosure(functionId, captures) ->
            let captured = captures |> List.choose (fun symbol -> match environment.Lookup symbol with ValueSome value -> Some(symbol, value) | ValueNone -> None) |> Map.ofList
            currentFunctions.Value
            |> Map.tryFind functionId
            |> Option.map (fun fn -> Ok(VClosure(fn.Parameter, fn.Name, fn.Body, ref captured)))
            |> Option.defaultWith (fun () -> fail "FSI3024" expression.Span $"Unknown lifted LIR function {Lir.functionNumber functionId}.")
        | Lir.CallClosure(fn, argument) ->
            evaluate environment fn
            |> Result.bind (fun fnValue -> evaluate environment argument |> Result.bind (applyValue expression.Span fnValue))
        | Lir.PipeClosure(argument, fn) ->
            evaluate environment argument
            |> Result.bind (fun argumentValue -> evaluate environment fn |> Result.bind (fun fnValue -> applyValue expression.Span fnValue argumentValue))
        | Lir.TailCallClosure(fn, argument) ->
            evaluate environment fn
            |> Result.bind (fun fnValue -> evaluate environment argument |> Result.bind (applyValue expression.Span fnValue))
        | Lir.TailPipeClosure(argument, fn) ->
            evaluate environment argument
            |> Result.bind (fun argumentValue -> evaluate environment fn |> Result.bind (fun fnValue -> applyValue expression.Span fnValue argumentValue))
        | Lir.Branch(condition, whenTrue, whenFalse) ->
            match evaluate environment condition with
            | Ok(VBool true) -> evaluate environment whenTrue
            | Ok(VBool false) -> evaluate environment whenFalse
            | Ok _ -> fail "FSI3004" expression.Span "Branch condition is not Boolean."
            | Error errors -> Error errors
        | Lir.Operation(Lir.BooleanAnd, [ left; right ]) ->
            evaluate environment left
            |> Result.bind (function
                | VBool false -> Ok(VBool false)
                | VBool true ->
                    evaluate environment right
                    |> Result.bind (function VBool value -> Ok(VBool value) | _ -> fail "FSI3006" expression.Span "Primitive operands do not match their LIR operation.")
                | _ -> fail "FSI3006" expression.Span "Primitive operands do not match their LIR operation.")
        | Lir.Operation(Lir.BooleanOr, [ left; right ]) ->
            evaluate environment left
            |> Result.bind (function
                | VBool true -> Ok(VBool true)
                | VBool false ->
                    evaluate environment right
                    |> Result.bind (function VBool value -> Ok(VBool value) | _ -> fail "FSI3006" expression.Span "Primitive operands do not match their LIR operation.")
                | _ -> fail "FSI3006" expression.Span "Primitive operands do not match their LIR operation.")
        | Lir.Operation(Lir.Complement,[operand]) ->
            evaluate environment operand |> Result.bind (function
                | VInt n -> Ok(VInt(~~~n))
                | VNative(d,(:? EnumValue as e)) when Types.isFlagsName d.Name -> Ok(VNative(d,e.Complement()))
                | _ -> fail "FSI3006" expression.Span "Expected a bitwise operand.")
        | Lir.Operation(op, [leftExpr;rightExpr]) ->
            match evaluate environment leftExpr with
            | Error errors -> Error errors
            | Ok left ->
                match evaluate environment rightExpr with
                | Error errors -> Error errors
                | Ok right ->
                    match op, left, right with
                    | Lir.NumericLessThan, VBounded(_,a), VBounded(_,b) -> Ok(VBool(a < b))
                    | Lir.NumericGreaterThan, VBounded(_,a), VBounded(_,b) -> Ok(VBool(a > b))
                    | Lir.NumericLessThanOrEqual, VBounded(_,a), VBounded(_,b) -> Ok(VBool(a <= b))
                    | Lir.NumericGreaterThanOrEqual, VBounded(_,a), VBounded(_,b) -> Ok(VBool(a >= b))
                    | _, VBounded(r,a), VBounded(s,b) when r = s && op <> Lir.StructuralEqual ->
                        let symbol =
                            match op with
                            | Lir.NumericAdd -> "+" | Lir.NumericSubtract -> "-" | Lir.NumericMultiply -> "*"
                            | Lir.NumericDivide -> "/" | Lir.IntRemainder -> "%" | _ -> ""
                        if symbol = "" then fail "FSI3006" expression.Span "Invalid bounded integer operation."
                        else
                            match IntegerRange.arithmetic r symbol a b with
                            | Ok n -> Ok(VBounded(r,n))
                            | Error message -> fail (if message = "Division by zero." then "FSI3005" else "FSI3011") expression.Span message
                    | (Lir.IntAdd | Lir.NumericAdd), VInt a, VInt b -> Ok(VInt(a + b))
                    | (Lir.FloatAdd | Lir.NumericAdd), VFloat a, VFloat b -> Ok(VFloat(a + b))
                    | (Lir.IntSubtract | Lir.NumericSubtract), VInt a, VInt b -> Ok(VInt(a - b))
                    | (Lir.FloatSubtract | Lir.NumericSubtract), VFloat a, VFloat b -> Ok(VFloat(a - b))
                    | (Lir.IntMultiply | Lir.NumericMultiply), VInt a, VInt b -> Ok(VInt(a * b))
                    | (Lir.FloatMultiply | Lir.NumericMultiply), VFloat a, VFloat b -> Ok(VFloat(a * b))
                    | (Lir.IntDivide | Lir.NumericDivide), VInt _, VInt 0L -> fail "FSI3005" expression.Span "Division by zero."
                    | (Lir.IntDivide | Lir.NumericDivide), VInt a, VInt b -> Ok(VInt(a / b))
                    | (Lir.FloatDivide | Lir.NumericDivide), VFloat a, VFloat b -> Ok(VFloat(a / b))
                    | Lir.IntRemainder, VInt _, VInt 0L -> fail "FSI3005" expression.Span "Division by zero."
                    | Lir.IntRemainder, VInt a, VInt b -> Ok(VInt(a % b))
                    | Lir.Bitwise op, VInt a, VInt b -> Ok(VInt(op.Apply(a,b)))
                    | Lir.Bitwise op, VNative(d,(:? EnumValue as a)), VNative(_,(:? EnumValue as b))
                        when a.TypeName = b.TypeName && Types.isFlagsName a.TypeName ->
                        Ok(VNative(d,{ a with Bits = op.Apply(a.Bits,b.Bits) }))
                    | Lir.Flags op, VNative(_,(:? EnumValue as a)), VNative(_,(:? EnumValue as b)) ->
                        match op.Apply(a,b) with
                        | Choice1Of2 value -> Ok(constantValue (Lir.Enum value))
                        | Choice2Of2 value -> Ok(VBool value)
                    | Lir.StructuralEqual, a, b ->
                        try Ok(VBool(equal a b))
                        with :? System.InvalidOperationException as ex -> fail "FSI3022" expression.Span ex.Message
                    | Lir.NumericLessThan, VInt a, VInt b -> Ok(VBool(a < b))
                    | Lir.NumericLessThan, VFloat a, VFloat b -> Ok(VBool(a < b))
                    | Lir.NumericGreaterThan, VInt a, VInt b -> Ok(VBool(a > b))
                    | Lir.NumericGreaterThan, VFloat a, VFloat b -> Ok(VBool(a > b))
                    | Lir.NumericLessThanOrEqual, VInt a, VInt b -> Ok(VBool(a <= b))
                    | Lir.NumericLessThanOrEqual, VFloat a, VFloat b -> Ok(VBool(a <= b))
                    | Lir.NumericGreaterThanOrEqual, VInt a, VInt b -> Ok(VBool(a >= b))
                    | Lir.NumericGreaterThanOrEqual, VFloat a, VFloat b -> Ok(VBool(a >= b))
                    | Lir.BooleanAnd, VBool a, VBool b -> Ok(VBool(a && b))
                    | Lir.BooleanOr, VBool a, VBool b -> Ok(VBool(a || b))
                    | _ -> fail "FSI3006" expression.Span "Primitive operands do not match their LIR operation."
        | Lir.Operation _ -> fail "FSI3002" expression.Span "Invalid primitive arity."
        | Lir.Tuple items -> evaluateMany environment items |> Result.map VTuple
        | Lir.List items -> evaluateMany environment items |> Result.map VList
        | Lir.Record fields ->
            evaluateNamed environment fields |> Result.map (Map.ofList >> VRecord)
        | Lir.FieldGet(target, name) ->
            match evaluate environment target with
            | Ok(VRecord fields) -> fields |> Map.tryFind name |> Option.map Ok |> Option.defaultWith (fun () -> fail "FSI3007" expression.Span $"Record field '{name}' was not found.")
            | Ok _ -> fail "FSI3007" expression.Span "Field access requires a record."
            | Error errors -> Error errors
        | Lir.SomeValue item -> evaluate environment item |> Result.map (Some >> VOption)
        | Lir.NoneValue -> Ok(VOption None)
        | Lir.Cons(head, tail) ->
            evaluate environment head
            |> Result.bind (fun headValue ->
                evaluate environment tail
                |> Result.bind (function VList tailValues -> Ok(VList(headValue :: tailValues)) | _ -> fail "FSI3008" expression.Span "Cons tail must be a list."))
        | Lir.Append(left, right) ->
            evaluate environment left
            |> Result.bind (fun leftValue ->
                evaluate environment right
                |> Result.bind (fun rightValue ->
                    match leftValue, rightValue with
                    | VList leftValues, VList rightValues -> Ok(VList(leftValues @ rightValues))
                    | _ -> fail "FSI3009" expression.Span "Append operands must be lists."))
        | Lir.Let(id, _, recursive, binding, body) ->
            if recursive then
                match evaluate environment binding with
                | Ok(VClosure(_, _, _, captured) as closure) ->
                    let next = environment.Snapshot |> Map.add id closure
                    captured.Value <- next
                    evaluate (Root next) body
                | Ok _ -> fail "FSI3010" expression.Span "Recursive local bindings must be functions."
                | Error errors -> Error errors
            else
                evaluate environment binding |> Result.bind (fun value -> evaluate (Local(id, value, environment)) body)
        | Lir.LetRecursiveGroup(bindings, body) ->
            let evaluated = bindings |> List.map (fun (id, _, _, binding) -> id, evaluate environment binding)
            let error = evaluated |> List.tryPick (fun (_, result) -> match result with Error value -> Some value | Ok _ -> None)
            if error.IsSome then Error error.Value
            elif evaluated |> List.exists (fun (_, result) -> match result with Ok(VClosure _) -> false | _ -> true) then
                fail "FSI3010" expression.Span "Recursive local groups must contain only functions."
            else
                let recursiveEnvironment = evaluated |> List.fold (fun env (id, result) -> match result with Ok value -> Map.add id value env | Error _ -> env) environment.Snapshot
                evaluated |> List.iter (fun (_, result) -> match result with Ok(VClosure(_, _, _, captured)) -> captured.Value <- recursiveEnvironment | _ -> ())
                evaluate (Root recursiveEnvironment) body
        | Lir.Fail value ->
            match evaluate environment value with
            | Ok(VString message) -> fail "FSI3011" expression.Span message
            | Ok _ -> fail "FSI3011" expression.Span "FScript program raised a non-string value."
            | Error errors -> Error errors
        | Lir.DecisionTree(target, cases) ->
            evaluate environment target |> Result.bind (fun targetValue ->
                let rec run (remaining: Lir.DecisionCase list) =
                    match remaining with
                    | [] -> fail "FSI3012" expression.Span "Match failure."
                    | case :: rest ->
                        match matchPlan case.Plan targetValue with
                        | None -> run rest
                        | Some bindings ->
                            let caseEnvironment = Map.fold (fun env id value -> Local(id, value, env)) environment bindings
                            match case.Guard with
                            | None -> evaluate caseEnvironment case.Body
                            | Some guard ->
                                match evaluate caseEnvironment guard with
                                | Ok(VBool true) -> evaluate caseEnvironment case.Body
                                | Ok(VBool false) -> run rest
                                | Ok _ -> fail "FSI3013" guard.Span "Match guard must evaluate to Boolean."
                                | Error errors -> Error errors
                run cases)
        | Lir.Range(startValue, endValue) ->
            evaluate environment startValue
            |> Result.bind (fun firstValue ->
                evaluate environment endValue
                |> Result.bind (fun lastValue ->
                    match firstValue, lastValue with
                    | VInt first, VInt last ->
                        let step = if first <= last then 1L else -1L
                        Ok(VList([ first .. step .. last ] |> List.map VInt))
                    | _ -> fail "FSI3014" expression.Span "Range endpoints must be integers."))
        | Lir.RecordUpdate(target, fields) ->
            match evaluate environment target with
            | Ok(VRecord existing) ->
                evaluateNamed environment fields
                |> Result.map (fun updates -> VRecord(List.fold (fun state (name, value) -> Map.add name value state) existing updates))
            | Ok _ -> fail "FSI3015" expression.Span "Record update requires a record."
            | Error errors -> Error errors
        | Lir.RecordConvert(target, _) ->
            match evaluate environment target with
            | Ok(VRecord _ as record) -> Ok record
            | Ok _ -> fail "FSI3015" expression.Span "Record conversion requires a record."
            | Error errors -> Error errors
        | Lir.IndexGet(target, index) ->
            evaluate environment target
            |> Result.bind (fun targetValue ->
                evaluate environment index
                |> Result.bind (fun indexValue ->
                    match targetValue, indexValue with
                    | VList values, VInt position ->
                        Ok(VOption(tryItem position values))
                    | VMap entries, key -> Ok(VOption(entries |> List.tryPick (fun (itemKey, value) -> if equal itemKey key then Some value else None)))
                    | _ -> fail "FSI3016" expression.Span "Index access requires a list and integer index."))
        | Lir.Interpolate parts ->
            evaluateInterpolation environment parts |> Result.map (String.concat "" >> VString)
        | Lir.UnionCase(typeName, caseName, payload) ->
            payload |> Option.map (fun value -> evaluate environment value |> Result.map Some) |> Option.defaultValue (Ok None)
            |> Result.map (fun value -> VUnion(typeName, caseName, value))
        | Lir.Map [] -> Ok(VMap [])
        | Lir.Map [Lir.KeyValue(key, item)] ->
            match evaluate environment key with
            | Error errors -> Error errors
            | Ok keyValue -> evaluate environment item |> Result.map (fun value -> VMap [keyValue, value])
        | Lir.Map entries ->
            let values = System.Collections.Generic.Dictionary<LirValue, LirValue>()
            let rec build = function
                | [] -> Ok(finishMap values)
                | Lir.KeyValue(key, item) :: rest ->
                    match evaluate environment key with
                    | Error errors -> Error errors
                    | Ok keyValue ->
                        match evaluate environment item with
                        | Error errors -> Error errors
                        | Ok value ->
                            values[keyValue] <- value
                            build rest
                | Lir.Spread item :: rest ->
                    match evaluate environment item with
                    | Ok(VMap spread) ->
                        for key, value in spread do values.TryAdd(key, value) |> ignore
                        build rest
                    | Ok _ -> fail "FSI3017" expression.Span "Map spread requires a map."
                    | Error errors -> Error errors
            build entries
        | Lir.Intrinsic ("Int.convert" | "Int.tryConvert") ->
            match expression.Type with
            | TFun(_,result) -> Ok(VConvert result)
            | _ -> fail "FSI3006" expression.Span "Expected conversion signature."
        | Lir.Intrinsic name ->
            if intrinsicArity name = 0 then invokeIntrinsic (applyValue expression.Span) (preparePair expression.Span) expression.Span name []
            else Ok(VIntrinsic(name, []))
        | Lir.HostExternal(name, 1) when name = JsonDeserialization.name && Map.containsKey name currentHostExternals.Value ->
            match expression.Type with
            | TFun(TString, TOption target) when not (NativeSpecialization.containsVariable target) ->
                let token = VTypeToken(JsonDeserialization.expandTarget currentTypeDefinitions.Value target)
                Ok(VExternal(name, 2, [token]))
            | _ -> fail "FSI3021" expression.Span "Json.deserialize requires a concrete target type."
        | Lir.HostExternal(name, arity) -> Ok(VExternal(name, arity, []))
        | Lir.RuntimeContext -> Ok VRuntimeContext
        | Lir.TargetImport(modulePath, memberName) -> Ok(VTargetImport(modulePath, memberName, arityFromType expression.Type, []))
        | Lir.ForEach(id, _, _, source, body) ->
            match evaluate environment source with
            | Ok(VList values) ->
                let rec loop remaining =
                    match remaining with
                    | [] -> Ok VUnit
                    | value :: tail -> evaluate (Local(id, value, environment)) body |> Result.bind (fun _ -> loop tail)
                loop values
            | Ok _ -> fail "FSI3018" expression.Span "For-loop source must be a list."
            | Error errors -> Error errors
        | Lir.TypeToken tokenType -> Ok(VTypeToken tokenType)

    // Resolve a curried folder once. Only bypass the first application when
    // its entire body constructs the second lambda, with no preceding effects.
    and private preparePair span callback =
        let fallback a b =
            applyValue span callback a |> Result.bind (fun partial -> applyValue span partial b)
        match callback with
        | VClosure(first, _, { Node = Lir.MakeClosure(id, _) }, captured) ->
            match currentFunctions.Value.TryFind id with
            | Some inner ->
                fun a b -> evaluate (Local(inner.Parameter, b, Argument(first, a, captured.Value))) inner.Body
            | None -> fallback
        | _ -> fallback

    and private applyValue span fn value =
        let rec loop currentFunction currentValue =
            match currentFunction with
            | VClosure(parameter, _, body, captured) -> tailEvaluate (Argument(parameter, currentValue, captured.Value)) body
            | VConvert result ->
                match currentValue with
                | VInt n | VBounded(_,n) ->
                    let rec convert = function
                        | TInt -> Ok(VInt n)
                        | TBounded r when r.Contains n -> Ok(VBounded(r,n))
                        | TBounded r -> fail "FSI3011" span (r.Error n)
                        | TOption t -> Ok(VOption(Result.toOption (convert t)))
                        | _ -> fail "FSI3006" span "Invalid integer conversion."
                    convert result
                | _ -> fail "FSI3006" span "Integer argument required."
            | VIntrinsic(name, existing) ->
                let arguments = existing @ [ currentValue ]
                if arguments.Length = intrinsicArity name then
                    match currentHostExternals.Value |> Map.tryFind name with
                    | Some external ->
                        match external.Invoke arguments with
                        | Ok result -> Ok result
                        | Error message -> fail "FSI3021" span $"Host external '{name}' failed: {message}"
                    | None -> invokeIntrinsic (applyValue span) (preparePair span) span name arguments
                else Ok(VIntrinsic(name, arguments))
            | VExternal(name, arity, existing) ->
                let arguments = existing @ [ currentValue ]
                if arguments.Length = arity then
                    match currentHostExternals.Value |> Map.tryFind name with
                    | Some external ->
                        match external.Invoke arguments with
                        | Ok result -> Ok result
                        | Error message -> fail "FSI3021" span $"Host external '{name}' failed: {message}"
                    | None -> fail "FSI3021" span $"Host external '{name}' is not executable from LIR."
                else Ok(VExternal(name, arity, arguments))
            | VTargetImport(modulePath, memberName, arity, existing) ->
                let arguments = existing @ [ currentValue ]
                if arguments.Length = arity then fail "FSI3023" span $"Target import '{modulePath}.{memberName}' is not executable from LIR."
                else Ok(VTargetImport(modulePath, memberName, arity, arguments))
            | _ -> fail "FSI3003" span "Attempted to call a non-function value."
        and tailEvaluate environment (expression: Lir.Expression) =
            match expression.Node with
            | Lir.TailCallClosure(fn, argument) ->
                evaluate environment fn
                |> Result.bind (fun fnValue -> evaluate environment argument |> Result.bind (loop fnValue))
            | Lir.TailPipeClosure(argument, fn) ->
                evaluate environment argument
                |> Result.bind (fun argumentValue -> evaluate environment fn |> Result.bind (fun fnValue -> loop fnValue argumentValue))
            | Lir.Branch(condition, whenTrue, whenFalse) ->
                evaluate environment condition
                |> Result.bind (function
                    | VBool true -> tailEvaluate environment whenTrue
                    | VBool false -> tailEvaluate environment whenFalse
                    | _ -> fail "FSI3004" expression.Span "Branch condition is not Boolean.")
            | Lir.Let(id, _, recursive, binding, body) ->
                if recursive then
                    match evaluate environment binding with
                    | Ok(VClosure(_, _, _, captured) as closure) ->
                        let next = Map.add id closure environment.Snapshot
                        captured.Value <- next
                        tailEvaluate (Root next) body
                    | Ok _ -> fail "FSI3010" expression.Span "Recursive local bindings must be functions."
                    | Error errors -> Error errors
                else
                    evaluate environment binding |> Result.bind (fun bound -> tailEvaluate (Local(id, bound, environment)) body)
            | Lir.LetRecursiveGroup(bindings, body) ->
                let evaluated = bindings |> List.map (fun (id, _, _, binding) -> id, evaluate environment binding)
                match evaluated |> List.tryPick (fun (_, result) -> match result with Error error -> Some error | Ok _ -> None) with
                | Some error -> Error error
                | None when evaluated |> List.exists (fun (_, result) -> match result with Ok(VClosure _) -> false | _ -> true) ->
                    fail "FSI3010" expression.Span "Recursive local groups must contain only functions."
                | None ->
                    let recursiveEnvironment = evaluated |> List.fold (fun env (id, result) -> match result with Ok bound -> Map.add id bound env | Error _ -> env) environment.Snapshot
                    evaluated |> List.iter (fun (_, result) -> match result with Ok(VClosure(_, _, _, captured)) -> captured.Value <- recursiveEnvironment | _ -> ())
                    tailEvaluate (Root recursiveEnvironment) body
            | Lir.DecisionTree(target, cases) ->
                evaluate environment target
                |> Result.bind (fun targetValue ->
                    let rec select (remaining: Lir.DecisionCase list) =
                        match remaining with
                        | [] -> fail "FSI3012" expression.Span "Match failure."
                        | case :: rest ->
                            match matchPlan case.Plan targetValue with
                            | None -> select rest
                            | Some bindings ->
                                let caseEnvironment = Map.fold (fun env id bound -> Local(id, bound, env)) environment bindings
                                match case.Guard with
                                | None -> tailEvaluate caseEnvironment case.Body
                                | Some guard ->
                                    evaluate caseEnvironment guard
                                    |> Result.bind (function
                                        | VBool true -> tailEvaluate caseEnvironment case.Body
                                        | VBool false -> select rest
                                        | _ -> fail "FSI3013" guard.Span "Match guard must evaluate to Boolean.")
                    select cases)
            | _ -> evaluate environment expression
        loop fn value

    and private evaluateMany environment items =
        match items with
        | [] -> Ok []
        | item :: rest ->
            evaluate environment item
            |> Result.bind (fun value -> evaluateMany environment rest |> Result.map (fun values -> value :: values))

    and private evaluateNamed environment fields =
        match fields with
        | [] -> Ok []
        | (name, item) :: rest ->
            evaluate environment item
            |> Result.bind (fun value -> evaluateNamed environment rest |> Result.map (fun values -> (name, value) :: values))

    and private evaluateInterpolation environment parts =
        match parts with
        | [] -> Ok []
        | Lir.TextPart text :: rest -> evaluateInterpolation environment rest |> Result.map (fun values -> text :: values)
        | Lir.ValuePart item :: rest ->
            evaluate environment item
            |> Result.bind (fun value -> evaluateInterpolation environment rest |> Result.map (fun values -> formatValue value :: values))

    let private loadValidated join (context: InterpreterContext) (hostExternals: HostExternal list) (program: Lir.Program) =
        let output = ResizeArray<string>()
        currentExitCode.Value <- ref 0
        currentOutput.Value <- output
        currentFunctions.Value <- program.Functions |> List.map (fun fn -> fn.Id, fn) |> Map.ofList
        currentHostExternals.Value <- hostExternals |> List.map (fun external -> external.Name, external) |> Map.ofList
        currentTypeDefinitions.Value <- program.Types |> List.map (fun declaration -> declaration.Name, declaration.Definition) |> Map.ofList
        let runtimeContext =
            VRecord(Map.ofList
                [ "ScriptName", VOption(Option.map VString context.ScriptName)
                  "Arguments", VList(List.map VString context.Arguments) ])
        let environment = ref Map.empty
        let mutable failure = None
        let rec initialize (declarations: Lir.Declaration list) =
            match declarations with
            | [] -> ()
            | declaration :: rest when not declaration.IsRecursive ->
                match evaluate (Root environment.Value) declaration.Value with
                | Error errors -> failure <- Some errors
                | Ok value ->
                    let initialized = match value with VRuntimeContext -> runtimeContext | _ -> value
                    environment.Value <- environment.Value |> Map.add declaration.Id initialized
                    initialize rest
            | _ ->
                let group = declarations |> List.takeWhile _.IsRecursive
                let remainder = declarations |> List.skip group.Length
                let closures = group |> List.map (fun declaration -> declaration, evaluate (Root environment.Value) declaration.Value)
                let error = closures |> List.tryPick (fun (_, result) -> match result with Error value -> Some value | Ok _ -> None)
                if error.IsSome then failure <- error
                else
                    let next = closures |> List.fold (fun env (declaration, result) -> match result with Ok closure -> Map.add declaration.Id closure env | Error _ -> env) environment.Value
                    for _, result in closures do
                        match result with Ok(VClosure(_, _, _, captured)) -> captured.Value <- next | _ -> ()
                    environment.Value <- next
                    initialize remainder
        initialize program.Declarations
        let finish value =
            join ()
            let exports =
                program.Declarations
                |> List.choose (fun declaration ->
                    declaration.Export
                    |> Option.bind (fun metadata -> environment.Value |> Map.tryFind declaration.Id |> Option.map (fun value -> metadata.Name, value)))
                |> Map.ofList
            { Program =
                { Program = program
                  Environment = environment.Value
                  Exports = exports
                  HostExternals = currentHostExternals.Value }
              Value = value
              Stdout = List.ofSeq output
              ExitCode = currentExitCode.Value.Value }
        match failure, program.Entry with
        | Some errors, _ -> Error errors
        | None, Some entry -> evaluate (Root environment.Value) entry |> Result.map finish
        | None, None -> Ok(finish VUnit)

    let private loadCore join
        (context: InterpreterContext)
        (hostExternals: HostExternal list)
        (program: Lir.Program)
        : Result<LoadResult, CompilerDiagnostic> =
        let prepare (validated: Lir.Program) =
            let suppliesJson = hostExternals |> List.exists (fun external -> external.Name = JsonDeserialization.name)
            let usesJson =
                validated.Declarations |> List.exists (fun declaration ->
                    match declaration.Value.Node with
                    | Lir.HostExternal(name, 1) -> name = JsonDeserialization.name
                    | _ -> false)
            if suppliesJson && usesJson then LirMonomorphization.specializeWithExports validated
            else Ok validated
        match LirValidation.validate program |> Result.bind prepare with
        | Error diagnostics -> Error diagnostics.Head
        | Ok validated ->
            let previous=currentExitCode.Value
            try loadValidated join context hostExternals validated
            finally currentExitCode.Value <- previous

    let load context hostExternals program = loadCore ignore context hostExternals program

    let private invokeCore (loaded: LoadedProgram) (exportName: string) (arguments: LirValue list) : Result<ExecutionResult, CompilerDiagnostic> =
        let output = ResizeArray<string>()
        currentExitCode.Value <- ref 0
        currentOutput.Value <- output
        currentFunctions.Value <- loaded.Program.Functions |> List.map (fun fn -> fn.Id, fn) |> Map.ofList
        currentHostExternals.Value <- loaded.HostExternals
        currentTypeDefinitions.Value <- loaded.Program.Types |> List.map (fun declaration -> declaration.Name, declaration.Definition) |> Map.ofList
        match loaded.Exports |> Map.tryFind exportName with
        | None ->
            Error
                { Code = "FSI3024"
                  Stage = Interpreter
                  Message = $"Unknown exported value '{exportName}'."
                  Span = None }
        | Some exported ->
            let span =
                loaded.Program.Declarations
                |> List.tryFind (fun declaration -> declaration.Export |> Option.exists (fun metadata -> metadata.Name = exportName))
                |> Option.map _.Span
                |> Option.defaultValue (Span.mk (Span.pos 0 0) (Span.pos 0 0))
            arguments
            |> List.fold (fun state argument -> state |> Result.bind (fun fn -> applyValue span fn argument)) (Ok exported)
            |> Result.map (fun value -> { Value = value; Stdout = List.ofSeq output; ExitCode = currentExitCode.Value.Value })

    let invoke loaded exportName arguments =
        let previous=currentExitCode.Value
        try invokeCore loaded exportName arguments
        finally currentExitCode.Value <- previous

    let executeWithHostExternals
        (context: InterpreterContext)
        (hostExternals: HostExternal list)
        (program: Lir.Program)
        : Result<ExecutionResult, CompilerDiagnostic> =
        load context hostExternals program
        |> Result.map (fun result -> { Value = result.Value; Stdout = result.Stdout; ExitCode = result.ExitCode })

    let execute (context: InterpreterContext) (program: Lir.Program) : Result<ExecutionResult, CompilerDiagnostic> =
        executeWithHostExternals context [] program

    /// Executable IR is data, never authority to load an arbitrary CLR method.
    /// The caller supplies the same trusted descriptors used during inference.
    let executeWithDotNetImports context permissions (bindings: (ExternalFunction * System.Reflection.MethodBase) list) (program: Lir.Program) =
        let rec toScript = function
            | VUnit -> Value.VUnit
            | VInt n -> Value.VInt n
            | VBool b -> Value.VBool b
            | VFloat x -> Value.VFloat x
            | VString s -> Value.VString s
            | VPending handle -> Value.VTask handle
            | VBounded(r,n) -> Value.VBounded(r,n)
            | VRecord fields -> Value.VRecord(Map.map (fun _ -> toScript) fields)
            | VUnion(t,c,v) -> Value.VUnionCase(t,c,Option.map toScript v)
            | VTypeToken t -> Value.VTypeToken t
            | VNative(d,v) -> Value.VHostManaged { Descriptor = d; Fields = Map.empty; Payload = v }
            | VTuple items -> Value.VTuple(List.map toScript items)
            | VOption v -> Value.VOption(Option.map toScript v)
            | VList values -> Value.VList(List.map toScript values)
            | VMap entries -> toLanguageMap toScript entries
            | _ -> invalidArg "value" "Unsupported .NET argument."
        let rec fromScript = function
            | Value.VUnit -> VUnit
            | Value.VInt n -> VInt n
            | Value.VBool b -> VBool b
            | Value.VFloat x -> VFloat x
            | Value.VString s -> VString s
            | Value.VTask handle -> VPending handle
            | Value.VBounded(r,n) -> VBounded(r,n)
            | Value.VRecord fields -> VRecord(Map.map (fun _ -> fromScript) fields)
            | Value.VUnionCase(t,c,v) -> VUnion(t,c,Option.map fromScript v)
            | Value.VTypeToken t -> VTypeToken t
            | Value.VHostManaged v -> VNative(v.Descriptor,v.Payload)
            | Value.VTuple items -> VTuple(List.map fromScript items)
            | Value.VOption v -> VOption(Option.map fromScript v)
            | Value.VList values -> VList(List.map fromScript values)
            | Value.VMap entries -> fromLanguageMap fromScript entries
            | _ -> invalidArg "value" "Unsupported .NET result."
        // Preserve the actual signature so host validation also applies to
        // callbacks. Each curried application still runs in the LIR evaluator.
        let adapt span signature value =
            match signature with
            | TFun _ ->
                let invoke _ args =
                    let apply fn arg =
                        match applyValue span fn (fromScript arg) with
                        | Ok result -> result
                        | Error error -> raise (EvalException { Span = defaultArg error.Span span; Message = error.Message })
                    List.fold apply value args |> toScript
                Value.VExternal({ Name = "<.NET callback>"; RequiredPermissions = HostPermissions.None
                                  Arity = arityFromType signature; Scheme = Forall([],signature); Impl = invoke },[])
            | _ -> toScript value
        let rec inputs = function TFun(t,rest) -> t :: inputs rest | _ -> []
        let definitions = program.Types |> List.map (fun t -> t.Name,t.Definition) |> Map.ofList
        let supplied = bindings |> List.map (fun (fn, method) -> fn.Name, (fn, method)) |> Map.ofList
        let mutable foreground = None
        let run invokeScoped join =
            let externals = ResizeArray<HostExternal>()
            let add span signature (fn: ExternalFunction) =
                let types = inputs signature
                let invoke (arguments: LirValue list) =
                    if arguments.Length <> types.Length then Error $"Invalid arity for '{fn.Name}'."
                    else
                        try
                            let args = List.map2 (adapt span) types arguments
                            Ok(fromScript (invokeScoped span fn args))
                        // Let the evaluator deduplicate a task failure rethrown at await.
                        with :? System.ArgumentException as ex -> Error ex.Message
                externals.Add { Name = fn.Name; Invoke = invoke }
            let bind (declaration: Lir.Declaration) =
                match declaration.Value.Node, supplied.TryFind declaration.Name with
                | Lir.TargetImport(path, memberName), Some(fn, method)
                    when method.Name = memberName && ClrBindings.directMethodLink method = path
                         && fn.Scheme = Forall([], declaration.Value.Type) ->
                    add declaration.Span declaration.Value.Type { fn with RequiredPermissions = fn.RequiredPermissions ||| HostPermissions.Native }
                    { declaration with Value = { declaration.Value with Node = Lir.HostExternal(fn.Name, fn.Arity) } }
                | _ -> declaration
            let linked = { program with Declarations = List.map bind program.Declarations }
            for fn in TaskFunctions.all do
                let (Forall(_,signature)) = fn.Scheme
                add (Span.mk (Span.pos 0 0) (Span.pos 0 0)) signature fn
            match loadCore join context (List.ofSeq externals) linked with
            | Ok result -> Ok { Value = result.Value; Stdout = result.Stdout; ExitCode = result.ExitCode }
            | Error diagnostic ->
                foreground <- Some diagnostic
                Error diagnostic
        try Eval.withExternalScope permissions definitions run
        with EvalException error ->
            // The evaluator joins outstanding operations even when LIR returned
            // an error. Preserve that diagnostic alongside independent failures.
            match foreground with
            | Some diagnostic -> Error { diagnostic with Message = diagnostic.Message + "\n" + error.Message }
            | None -> fail "FSI3021" error.Span error.Message
