namespace FScript.Runtime

open System
open System.Reflection
open FScript.Language

/// Explicit opt-in for trusted scripts. Ordinary host registration never discovers CLR members.
module DotNetImports =
    type Binding =
        { Function: ExternalFunction
          Method: MethodInfo }

    type Prepared =
        { Program: Program
          Registration: ExtensionRegistration
          Bindings: Binding list }

    type private Candidate =
        { Method: MethodInfo
          Signature: FScript.Language.Type
          Rank: int * int * int
          Arity: int }

    let private fail span message = raise (TypeException { Span = span; Message = message })

    // Look up exact type names only in known framework assemblies. Never interpret
    // a namespace as an assembly path or consult an application's loaded plugins.
    let private framework = lazy (
        [ typeof<obj>; typeof<System.Linq.Enumerable>; typeof<Console>; typeof<Uri>; typeof<System.IO.File>; typeof<System.Text.RegularExpressions.Regex>
          typeof<System.Security.Cryptography.SHA256>; typeof<System.Diagnostics.Process>
          typeof<System.Net.IPAddress>; typeof<System.Text.Json.JsonDocument> ]
        |> List.map _.Assembly |> List.distinct)

    // NullabilityInfoContext is available on .NET 6+, but Runtime also targets
    // netstandard2.1. On older runtimes keep unannotated references strict.
    module private Nullability =
        let contextType = typeof<obj>.Assembly.GetType("System.Reflection.NullabilityInfoContext") |> Option.ofObj

        let reader () =
            match contextType with
            | None -> fun (_: ParameterInfo) -> None
            | Some t ->
                let context = Activator.CreateInstance(t)
                let create = t.GetMethod("Create", [|typeof<ParameterInfo>|]) |> nonNull
                fun p ->
                    try create.Invoke(context, [|p|]) |> Option.ofObj
                    with :? TargetInvocationException as ex when (ex.InnerException :? InvalidOperationException) -> None

        let property name (info: obj option) =
            info |> Option.bind (fun i -> (i.GetType().GetProperty(name) |> nonNull).GetValue(i) |> Option.ofObj)

        let nullable input info =
            property (if input then "WriteState" else "ReadState") info |> Option.exists (fun state -> string state = "Nullable")

        let element array info =
            if array then property "ElementType" info
            else property "GenericTypeArguments" info |> Option.bind (fun items -> (items :?> Array).GetValue(0) |> Option.ofObj)

    let private collectionTypes =
        [ typedefof<Collections.Generic.List<_>>; typedefof<Collections.Generic.IList<_>>
          typedefof<Collections.Generic.IReadOnlyList<_>>; typedefof<Collections.Generic.ICollection<_>>
          typedefof<Collections.Generic.IReadOnlyCollection<_>>; typedefof<Collections.Generic.IEnumerable<_>> ]

    let private elementType (t: System.Type) =
        if t.IsSZArray then Some(t.GetElementType() |> nonNull)
        elif t.IsGenericType && List.contains (t.GetGenericTypeDefinition()) collectionTypes then Some t.GenericTypeArguments[0]
        else None

    // A selected script type paired with the exact CLR parameter (or return)
    // is the conversion plan. Both are retained in typed LIR.
    type private Projection =
        { Script: FScript.Language.Type
          Numeric: int
          Lift: int
          CollectionCost: int }

    let private plain t = { Script = t; Numeric = 0; Lift = 0; CollectionCost = 0 }

    let private project input info (native: System.Type) =
        let optional info (t: System.Type) projections =
            if Nullable.GetUnderlyingType(t) <> null || (not t.IsValueType && Nullability.nullable input info) then
                [ for p in projections do
                    if input then yield { p with Lift = p.Lift + 1 }
                    yield { p with Script = TOption p.Script } ]
            else projections
        let scalar info (t: System.Type) =
            let core = Nullable.GetUnderlyingType(t) |> Option.ofObj |> Option.defaultValue t
            let projections =
                if core = typeof<string> then [plain TString]
                elif core = typeof<bool> then [plain TBool]
                elif core = typeof<int64> then [plain TInt]
                elif core = typeof<double> then [plain TFloat]
                elif core = typeof<single> then [{ plain TFloat with Numeric = 1 }]
                elif List.contains core [typeof<byte>;typeof<sbyte>;typeof<int16>;typeof<uint16>;typeof<int>;typeof<uint32>;typeof<uint64>] then
                    [{ plain TInt with Numeric = 1 }]
                else []
            optional info t projections
        match elementType native with
        | None -> scalar info native
        | Some t ->
            scalar (Nullability.element native.IsArray info) t
            |> List.map (fun p -> { p with Script = TList p.Script; CollectionCost = if native.IsArray then 0 else 1 })
            |> optional info native

    let private candidate read (method: MethodInfo) =
        if method.IsSpecialName || method.ContainsGenericParameters ||
           method.CallingConvention.HasFlag CallingConventions.VarArgs then []
        else
            let parameters = method.GetParameters() |> Array.toList
            let inputs = parameters |> List.map (fun p -> project true (read p) p.ParameterType)
            let result = if method.ReturnType = typeof<Void> then [plain TUnit] else project false (read method.ReturnParameter) method.ReturnType
            match result with
            | [output] when not (List.exists List.isEmpty inputs) ->
                let conditions =
                    method.ReturnParameter.CustomAttributes
                    |> Seq.choose (fun a ->
                        if a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute" then
                            Some(string a.ConstructorArguments[0].Value)
                        else None) |> Set.ofSeq
                let combinations = List.foldBack (fun choices tails -> [for c in choices do for tail in tails -> c::tail]) inputs [[]]
                [ for args in combinations do
                    let guaranteed =
                        List.exists2 (fun (p: ParameterInfo) a ->
                            conditions.Contains(p.Name |> nonNull) && (match a.Script with TOption _ -> false | _ -> true)) parameters args
                    let resultType = match output.Script with TOption t when guaranteed -> t | t -> t
                    let types = if args.IsEmpty then [TUnit] else List.map _.Script args
                    yield { Method = method; Arity = types.Length
                            Rank = (List.sumBy _.CollectionCost args, List.sumBy _.Numeric args, List.sumBy _.Lift args)
                            Signature = List.foldBack (fun arg rest -> TFun(arg, rest)) types resultType } ]
            | _ -> []

    let rec private arguments = function TFun(a,b) -> a :: arguments b | _ -> []

    let private discover span (typeName: string) memberName =
        let name = typeName + "." + memberName
        let declaring =
            framework.Value
            |> List.tryPick (fun assembly -> assembly.GetType(typeName, false, false) |> Option.ofObj)
            |> Option.filter (fun t -> t.IsVisible && not t.ContainsGenericParameters)
            |> Option.defaultWith (fun () -> fail span $"Unknown or unsupported .NET type '{typeName}'.")
        let methods =
            declaring.GetMethods(BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.DeclaredOnly)
            |> Array.filter (fun m -> m.Name = memberName)
        if methods.Length = 0 then fail span $"No public static method '{name}'."
        let read = Nullability.reader ()
        let choices =
            methods |> Array.toList |> List.collect (candidate read)
            |> List.groupBy (fun c -> arguments c.Signature)
            |> List.collect (fun (_,group) ->
                let best = group |> List.map _.Rank |> List.min
                group |> List.filter (fun c -> c.Rank = best))
        if choices.IsEmpty then fail span $"No supported signature for '{name}'. Expected supported scalars, nullable values or collections."
        choices

    let rec internal argument (native: System.Type) value : obj | null =
        match value with
        | VOption None -> null
        | VOption(Some v) -> argument native v
        | VList values ->
            let element = elementType native |> Option.get
            if native.IsArray then
                let array = Array.CreateInstance(element, values.Length)
                values |> List.iteri (fun i item -> array.SetValue(argument element item, i))
                box array
            else
                let target = typedefof<Collections.Generic.List<_>>.MakeGenericType(element)
                let list = Activator.CreateInstance(target) :?> Collections.IList
                for item in values do list.Add(argument element item) |> ignore
                box list
        | VInt n ->
            let core = Nullable.GetUnderlyingType(native) |> Option.ofObj |> Option.defaultValue native
            Convert.ChangeType(n, core, Globalization.CultureInfo.InvariantCulture)
        | VFloat x when native = typeof<single> || Nullable.GetUnderlyingType(native) = typeof<single> ->
            let rounded = single x
            if Single.IsInfinity rounded && not (Double.IsInfinity x) then raise (OverflowException("Value exceeds Single range."))
            box rounded
        | VFloat x -> box x
        | VString s -> box s
        | VBool b -> box b
        | _ -> invalidArg "value" "Unsupported .NET argument."

    let rec internal decode semantic (value: obj | null) =
        match semantic, value with
        | TUnit, _ -> VUnit
        | TOption t, v -> VOption(Option.ofObj v |> Option.map (decode t))
        | _, null -> invalidOp "Unexpected null returned by .NET."
        | TList t, (:? Collections.IEnumerable as items) ->
            items |> Seq.cast<obj | null> |> Seq.map (decode t) |> List.ofSeq |> VList
        | TInt, n -> VInt(Convert.ToInt64(n, Globalization.CultureInfo.InvariantCulture))
        | TFloat, x -> VFloat(Convert.ToDouble(x, Globalization.CultureInfo.InvariantCulture))
        | TBool, (:? bool as b) -> VBool b
        | TString, (:? string as s) -> VString s
        | _ -> invalidOp "Unsupported .NET result."

    let private bind name span (choice: Candidate) =
        let method = choice.Method
        let parameters = method.GetParameters() |> Array.map _.ParameterType
        let display = (method.DeclaringType |> nonNull).FullName + "." + method.Name
        let rec result = function TFun(_,t) -> result t | t -> t
        let output = result choice.Signature
        let invoke (context: ExternalCallContext) args =
            context.CheckPermissions HostPermissions.Native
            try
                let inputs = if parameters.Length = 0 then [||] else Array.map2 argument parameters (List.toArray args)
                decode output (method.Invoke(null, inputs))
            with ex ->
                let reason = ex.GetBaseException().Message
                raise (EvalException { Span = span; Message = $"{display}: {reason}" })
        { Method = method
          Function = { Name = name; RequiredPermissions = HostPermissions.Native
                       Scheme = Forall([], choice.Signature); Arity = choice.Arity; Impl = invoke } }

    // Give each occurrence an independent provisional type. Preserve the parts
    // shared by all candidates so normal inference can propagate constraints
    // through let bindings, pipelines and higher-order arguments.
    let private provisional name (choices: Candidate list) =
        let mutable id = 0
        let rec common types =
            match List.distinct types with
            | [t] -> t
            | ts ->
                let arrows = ts |> List.choose (function TFun(a,b) -> Some(a,b) | _ -> None)
                if arrows.Length = ts.Length then TFun(common (List.map fst arrows), common (List.map snd arrows))
                else
                    id <- id + 1
                    TVar id
        let signature = common (choices |> List.map _.Signature)
        { Name = name; RequiredPermissions = HostPermissions.Native
          Scheme = Forall([1..id], signature); Arity = choices |> List.map _.Arity |> List.min
          Impl = fun _ _ -> invalidOp "Unresolved .NET method." }

    let rec private matches inferred concrete =
        match inferred, concrete with
        | TVar _, _ -> true
        | TNumeric _, (TInt | TFloat) -> true
        | TIntegerLiteral _, TInt -> true
        | TFun(a,b), TFun(x,y) -> matches a x && matches b y
        | TList a, TList b | TOption a, TOption b -> matches a b
        | _ -> inferred = concrete

    let private prepare forInference (registration: ExtensionRegistration) prelude parse =
        let uses = ResizeArray<_>()
        let partial = Collections.Generic.HashSet<string>()
        let cache = Collections.Generic.Dictionary<string * string, Candidate list>()
        let resolver: IncludeResolver.DotNetResolver =
            { Import = fun ns span ->
                if registration.Permissions &&& HostPermissions.Native <> HostPermissions.Native then
                    fail span "Direct .NET imports require Native permission."
                if ns <> "System" && not (ns.StartsWith("System.", StringComparison.Ordinal)) then
                    fail span $"Unsupported .NET namespace '{ns}'. Only System namespaces are available."
              Member = fun ns typ memberName supplied span ->
                let typeName = ns + "." + typ
                let key = typeName, memberName
                let choices =
                    match cache.TryGetValue key with
                    | true, found -> found
                    | _ ->
                        let found = discover span typeName memberName
                        cache.Add(key, found)
                        found
                let name = $"#dotnet{uses.Count}.{typeName}.{memberName}"
                // Prefer a complete application over a longer overload that would
                // produce a partial function. Bare references use the expected type.
                let exact = choices |> List.filter (fun c -> c.Arity = supplied)
                if supplied > 0 && exact.IsEmpty then partial.Add(name) |> ignore
                uses.Add(name, span, if exact.IsEmpty then choices else exact)
                name }
        let program = prelude @ parse resolver
        let extend functions = { registration with Functions = functions @ registration.Functions }
        let display (name: string) = name.Substring(name.IndexOf('.') + 1)
        let rec resolve pending =
            if pending |> List.forall (fun (_,_,choices) -> List.length choices = 1) then
                pending |> List.map (fun (name,span,choices) -> bind name span (List.head choices))
            else
                let probe = pending |> List.map (fun (name,_,choices) -> provisional name choices) |> extend
                let _,_,expressions = TypeInfer.inferProgramWithRegistrationAndTypes (forInference probe) program
                let observed =
                    expressions |> List.choose (fun e ->
                        match e.Expr with EVar(name,_) -> Some(name, e.Type) | _ -> None) |> Map.ofList
                let mutable changed = false
                let narrowed = pending |> List.map (fun (name,span,choices) ->
                    let typ = observed |> Map.tryFind name |> Option.defaultValue (TVar 0)
                    let remaining = choices |> List.filter (fun c -> matches typ c.Signature)
                    if remaining.IsEmpty then fail span $"No matching overload of '{display name}' for {Types.typeToString typ}."
                    if remaining.Length < choices.Length then changed <- true
                    name,span,remaining)
                // Default unconstrained arguments (e.g. empty lists) to ordinary
                // values only after all available type evidence has propagated.
                let defaults = narrowed |> List.map (fun (name,span,choices) ->
                    let preferred = choices |> List.groupBy _.Method |> List.collect (fun (_,group) ->
                        let lift c = let _,_,n = c.Rank in n
                        let maximum = group |> List.map lift |> List.max
                        group |> List.filter (fun c -> lift c = maximum))
                    // A partial call may now match an additional overload with
                    // trailing numeric parameters. Prefer the shortest prefix.
                    let shortest =
                        if not (partial.Contains name) then preferred
                        else preferred |> List.filter (fun c ->
                            preferred |> List.exists (fun other ->
                                other.Arity < c.Arity &&
                                arguments other.Signature = List.take other.Arity (arguments c.Signature)) |> not)
                    name,span,shortest)
                if changed then resolve narrowed
                elif List.exists2 (fun (_,_,a) (_,_,b) -> List.length a <> List.length b) narrowed defaults then resolve defaults
                else
                    let name,span,choices = narrowed |> List.find (fun (_,_,xs) -> xs.Length > 1)
                    let signatures = choices |> List.map (fun c -> string c.Method + " as " + Types.typeToString c.Signature) |> List.sort |> String.concat ", "
                    let hint =
                        if choices |> List.distinctBy _.Signature |> List.length = 1 then "The CLR overloads have the same FScript type."
                        else "Add a type annotation."
                    fail span $"Ambiguous .NET method '{display name}'. {hint} Candidates: {signatures}."
        let bindings = resolve (List.ofSeq uses)
        { Program = program; Bindings = bindings
          Registration = if bindings.IsEmpty then registration else extend (bindings |> List.map _.Function) }

    let prepareFileWithInference forInference registration prelude root entry =
        prepare forInference registration prelude (fun resolver -> IncludeResolver.parseFileWithDotNet resolver root entry)

    let prepareFile registration prelude root entry =
        prepareFileWithInference id registration prelude root entry

    let prepareSource registration prelude source =
        let program = Parser.parseProgram source
        prepare id registration prelude (fun resolver -> IncludeResolver.resolveDotNetImports resolver program)
