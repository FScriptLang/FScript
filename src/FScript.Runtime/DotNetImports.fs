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
          Arity: int }

    let private fail span message = raise (TypeException { Span = span; Message = message })

    // Look up exact type names only in known framework assemblies. Never interpret
    // a namespace as an assembly path or consult an application's loaded plugins.
    let private framework = lazy (
        [ typeof<obj>; typeof<Console>; typeof<Uri>; typeof<System.IO.File>; typeof<System.Text.RegularExpressions.Regex>
          typeof<System.Security.Cryptography.SHA256>; typeof<System.Diagnostics.Process>
          typeof<System.Net.IPAddress>; typeof<System.Text.Json.JsonDocument> ]
        |> List.map _.Assembly |> List.distinct)

    let private scalar (t: System.Type) =
        if t = typeof<string> then Some TString
        elif t = typeof<bool> then Some TBool
        elif t = typeof<int64> then Some TInt
        elif t = typeof<double> then Some TFloat
        else None

    let private project (t: System.Type) =
        if t.IsSZArray then scalar (t.GetElementType() |> nonNull) |> Option.map TList
        else scalar t

    let private candidate (method: MethodInfo) =
        if method.IsSpecialName || method.ContainsGenericParameters ||
           method.CallingConvention.HasFlag CallingConventions.VarArgs then None
        else
            let inputs = method.GetParameters() |> Array.map (fun p -> project p.ParameterType)
            let result = if method.ReturnType = typeof<Void> then Some TUnit else project method.ReturnType
            match result with
            | Some output when Array.forall Option.isSome inputs ->
                let args = if inputs.Length = 0 then [TUnit] else inputs |> Array.choose id |> Array.toList
                Some { Method = method; Arity = args.Length
                       Signature = List.foldBack (fun arg rest -> TFun(arg, rest)) args output }
            | _ -> None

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
        let choices = methods |> Array.choose candidate |> Array.toList
        if choices.IsEmpty then fail span $"No supported signature for '{name}'. Expected bool, int64, double, string or arrays of these types."
        choices

    let private encode = function
        | VInt n -> box n
        | VFloat x -> box x
        | VString s -> box s
        | VBool b -> box b
        | _ -> invalidArg "value" "Unsupported .NET argument."

    let private argument (parameter: ParameterInfo) value =
        match value with
        | VList values ->
            let array = Array.CreateInstance(parameter.ParameterType.GetElementType() |> nonNull, values.Length)
            values |> List.iteri (fun i item -> array.SetValue(encode item, i))
            box array
        | _ -> encode value

    let private decode span name (value: obj | null) =
        match value with
        | :? int64 as n -> VInt n
        | :? double as x -> VFloat x
        | :? bool as b -> VBool b
        | :? string as s -> VString s
        | _ -> raise (EvalException { Span = span; Message = $".NET method '{name}' returned null or an unsupported value." })

    let private bind name span (choice: Candidate) =
        let method = choice.Method
        let parameters = method.GetParameters()
        let display = (method.DeclaringType |> nonNull).FullName + "." + method.Name
        let invoke (context: ExternalCallContext) args =
            context.CheckPermissions HostPermissions.Native
            let inputs =
                if parameters.Length = 0 then [||]
                else Array.map2 argument parameters (List.toArray args)
            let result =
                try method.Invoke(null, inputs)
                with :? TargetInvocationException as ex ->
                    let reason = ex.GetBaseException().Message
                    raise (EvalException { Span = span; Message = $"{display}: {reason}" })
            match result with
            | _ when method.ReturnType = typeof<Void> -> VUnit
            | :? Array as items -> items |> Seq.cast<obj> |> Seq.map (decode span display) |> List.ofSeq |> VList
            | _ -> decode span display result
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
        | TList a, TList b -> matches a b
        | _ -> inferred = concrete

    let private prepare forInference (registration: ExtensionRegistration) prelude parse =
        let uses = ResizeArray<_>()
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
                if changed then resolve narrowed
                else
                    let name,span,choices = narrowed |> List.find (fun (_,_,xs) -> xs.Length > 1)
                    let signatures = choices |> List.map (fun c -> Types.typeToString c.Signature) |> List.sort |> String.concat ", "
                    fail span $"Ambiguous .NET method '{display name}'. Add a type annotation. Candidates: {signatures}."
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
