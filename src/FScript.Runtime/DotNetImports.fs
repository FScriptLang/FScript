namespace FScript.Runtime

open System
open System.Reflection
open System.Linq.Expressions
open FScript.Language

/// Explicit opt-in for trusted scripts. Ordinary host registration never discovers CLR members.
module DotNetImports =
    open DotNetDiagnostics
    type Binding =
        { Function: ExternalFunction
          Method: MethodBase }

    type Prepared =
        { Program: Program
          Registration: ExtensionRegistration
          Bindings: Binding list
          NativeTypes: (string * System.Type) list }

    type private Input =
        | Supplied of int
        | Constant of Expr
        | ZeroStruct of System.Type

    type private Candidate =
        { Method: MethodBase
          Signature: FScript.Language.Type
          Return: FScript.Language.Type
          Outputs: (int * FScript.Language.Type) list
          InterfaceFallback: bool
          Rank: int * int * int
          Arity: int
          Plan: (Candidate * Input list) option
          // Constructed nominal types involving a method parameter (IComparer<T>).
          Shapes: Map<int,System.Type> }

    let private fail span message = raise (TypeException { Span = span; Message = message })

    // Look up exact type names only in known framework assemblies. Never interpret
    // a namespace as an assembly path or consult an application's loaded plugins.
    let private framework = lazy (
        [ typeof<obj>; typeof<System.Drawing.Point>; typeof<System.Linq.Enumerable>; typeof<Console>; typeof<Uri>; typeof<System.IO.File>; typeof<System.Text.RegularExpressions.Regex>
          typeof<System.Security.Cryptography.SHA256>; typeof<System.Diagnostics.Process>
          typeof<System.Net.IPAddress>; typeof<Net.Http.HttpMethod>; typeof<System.Text.Json.JsonDocument> ]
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

        let generic index info =
            property "GenericTypeArguments" info |> Option.bind (fun items ->
                let args = items :?> Array
                if index < args.Length then args.GetValue(index) |> Option.ofObj else None)

        let element array info =
            if array then property "ElementType" info else generic 0 info

    let private collectionTypes =
        [ typedefof<Collections.Generic.List<_>>; typedefof<Collections.Generic.IList<_>>
          typedefof<Collections.Generic.IReadOnlyList<_>>; typedefof<Collections.Generic.ICollection<_>>
          typedefof<Collections.Generic.IReadOnlyCollection<_>>; typedefof<Collections.Generic.IEnumerable<_>> ]

    let private elementType (t: System.Type) =
        if t.IsSZArray then Some(t.GetElementType() |> nonNull)
        elif t.IsGenericType && List.contains (t.GetGenericTypeDefinition()) collectionTypes then Some t.GenericTypeArguments[0]
        else None

    let private dictionary = typedefof<Collections.Generic.Dictionary<_,_>>
    let private dictionaryShape input (t: System.Type) =
        if not t.IsGenericType then false
        else
            let def = t.GetGenericTypeDefinition()
            def = dictionary || def = typedefof<Collections.Generic.IDictionary<_,_>> ||
            def = typedefof<Collections.Generic.IReadOnlyDictionary<_,_>> ||
            (not input && def = typedefof<Collections.ObjectModel.ReadOnlyDictionary<_,_>>)

    // Eager snapshots only need an unambiguous element type. A fresh List<T>
    // cannot satisfy an arbitrary concrete collection parameter in reverse.
    let private concreteElement available (t: System.Type) =
        if t = typeof<string> || t.IsAbstract || t.IsValueType || not t.IsVisible ||
           typeof<IDisposable>.IsAssignableFrom t || typeof<IAsyncDisposable>.IsAssignableFrom t ||
           not (typeof<Collections.IEnumerable>.IsAssignableFrom t) ||
           not (available t.Assembly) then None
        else
            t.GetInterfaces()
            |> Array.choose (fun i ->
                if i.IsGenericType && i.GetGenericTypeDefinition() = typedefof<Collections.Generic.IEnumerable<_>>
                then Some i.GenericTypeArguments[0] else None)
            |> function [|item|] -> Some item | _ -> None

    // A selected script type paired with the exact CLR parameter (or return)
    // is the conversion plan. Both are retained in typed LIR.
    type private Projection =
        { Script: FScript.Language.Type
          Numeric: int
          Lift: int
          CollectionCost: int }

    let private plain t = { Script = t; Numeric = 0; Lift = 0; CollectionCost = 0 }

    let private enumType available (t: System.Type) =
        t.IsEnum && t.IsVisible && not t.ContainsGenericParameters && available t.Assembly &&
        List.contains (Enum.GetUnderlyingType t) [typeof<byte>;typeof<sbyte>;typeof<int16>;typeof<uint16>;typeof<int>;typeof<uint32>;typeof<int64>;typeof<uint64>]

    // Keep closed types distinct without embedding assembly versions in
    // script signatures. The actual CLR identity stays in NativeTypes.
    let rec private displayType (t: System.Type) =
        if t.IsArray then displayType (t.GetElementType() |> nonNull) + "[]"
        elif t.IsGenericType then
            let name = t.GetGenericTypeDefinition().FullName |> nonNull
            let args = t.GetGenericArguments() |> Array.map displayType |> String.concat ", "
            name.Substring(0,name.IndexOf('`')) + "<" + args + ">"
        elif t = typeof<int64> then "int"
        elif t = typeof<double> then "float"
        elif t = typeof<string> then "string"
        elif t = typeof<bool> then "bool"
        else nonNull t.FullName

    let private nativeName (t: System.Type) =
        let prefix =
            if not t.IsEnum then Types.dotNetPrefix
            elif t.IsDefined(typeof<FlagsAttribute>,false) then Types.flagsPrefix
            else Types.enumPrefix
        prefix + displayType t

    // A snapshot of a flag array should share one immutable name table.
    let private flagNames = Collections.Concurrent.ConcurrentDictionary<System.Type,(int64 * string) list>()

    let private enumValue (t: System.Type) (value: obj) =
        let underlying = Enum.GetUnderlyingType t
        let bits (v: obj) =
            if underlying = typeof<uint64> then int64 (Convert.ToUInt64 v)
            else Convert.ToInt64 v
        let name = nativeName t
        let members =
            if Types.isFlagsName name then
                flagNames.GetOrAdd(t, fun typ ->
                    Enum.GetValues typ |> Seq.cast<obj> |> Seq.distinctBy bits
                    |> Seq.map (fun v -> bits v, string v) |> List.ofSeq)
            else
                match Enum.GetName(t,value) |> Option.ofObj with
                | Some label -> [bits value,label]
                | None -> []
        let width = Runtime.InteropServices.Marshal.SizeOf underlying
        let unsigned = List.contains underlying [typeof<byte>;typeof<uint16>;typeof<uint32>;typeof<uint64>]
        { TypeName = name; Bits = bits value; Width = 8 * width; Unsigned = unsigned; Members = members }

    let private descriptor name : HostTypeDescriptor =
        { Name = name; Fields = Map.empty; HostManaged = true; TypeParameters = [] }

    let private disposable (t: System.Type) = typeof<IDisposable>.IsAssignableFrom t

    // Streams often implement both interfaces. Only synchronous disposal
    // is available, and Task must stay excluded even though it is disposable.
    let private unsupportedLifetime (t: System.Type) =
        typeof<Threading.Tasks.Task>.IsAssignableFrom t ||
        (typeof<IAsyncDisposable>.IsAssignableFrom t && not (disposable t))

    // Keep delegates, generic containers and alternative numeric
    // representations out of the object fallback.
    let private objectSurface available (t: System.Type) =
        t.IsVisible && not (t.IsNested || (t.IsAbstract && t.IsSealed) || t.IsPrimitive ||
            t.IsEnum || t.IsByRefLike || t.HasElementType || t.IsPointer) &&
        not (t.IsGenericType && (t.IsValueType || t.GetGenericTypeDefinition() = typedefof<Collections.Generic.IAsyncEnumerable<_>>)) &&
        t <> typeof<ValueType> && t <> typeof<Enum> &&
        t <> typeof<Threading.Tasks.ValueTask> && t <> typeof<obj> && t <> typeof<string> && t <> typeof<Void> && t <> typeof<decimal> &&
        not (List.contains t.FullName ["System.Int128"; "System.UInt128"; "System.Half"; "System.Numerics.BFloat16"]) &&
        not (typeof<Delegate>.IsAssignableFrom t || unsupportedLifetime t || typeof<Collections.IEnumerable>.IsAssignableFrom t) &&
        available t.Assembly

    let private objectType available (t: System.Type) =
        not t.ContainsGenericParameters && objectSurface available t

    // Use the canonical FScript widths for receivers. Narrow numeric
    // projections are argument conversions, never alternative receiver types.
    let private primitiveReceivers =
        [ TString, typeof<string>; TInt, typeof<int64>; TFloat, typeof<double>; TBool, typeof<bool> ]

    let private receiverType register declaring =
        primitiveReceivers |> List.tryPick (fun (t,native) -> if native = declaring then Some t else None)
        |> Option.defaultWith (fun () -> TNamed(register declaring))

    let private optional input info (t: System.Type) projections =
        if Nullable.GetUnderlyingType(t) <> null || (not t.IsValueType && Nullability.nullable input info) then
            [ for p in projections do
                if input then yield { p with Lift = p.Lift + 1 }
                yield { p with Script = TOption p.Script } ]
        else projections

    let private project available register input info (native: System.Type) =
        let optional = optional input
        let scalar info (t: System.Type) =
            let core = Nullable.GetUnderlyingType(t) |> Option.ofObj |> Option.defaultValue t
            let projections =
                if core.IsGenericParameter then [plain (TVar(core.GenericParameterPosition+1))]
                elif core = typeof<string> then [plain TString]
                elif core = typeof<bool> then [plain TBool]
                elif core = typeof<int64> then [plain TInt]
                elif core = typeof<double> then [plain TFloat]
                elif core = typeof<single> then [{ plain TFloat with Numeric = 1 }]
                elif List.contains core [typeof<byte>;typeof<sbyte>;typeof<int16>;typeof<uint16>;typeof<int>;typeof<uint32>;typeof<uint64>] then
                    [{ plain TInt with Numeric = 1 }]
                elif enumType available core || objectType available core then [plain (TNamed(register core))]
                else []
            // An unconstrained T inherits the caller's nullability. Reflection
            // reports it as nullable even for an ordinary IEnumerable<T>.
            if t.IsGenericParameter then projections else optional info t projections
        // A concrete enumerable can expose itself (even via an expanding
        // generic definition). Only declared arrays and interfaces necessarily
        // shrink as we descend into their element types.
        let rec visit seen info (native: System.Type) =
            if dictionaryShape input native then
                let args = native.GenericTypeArguments
                [ for key in scalar None args[0] do
                    match key.Script with
                    | TString | TInt | TBool | TVar _ ->
                        for value in visit seen (Nullability.generic 1 info) args[1] do
                            yield { value with Script = TMap(key.Script,value.Script)
                                               Numeric = key.Numeric + value.Numeric
                                               CollectionCost = value.CollectionCost + 1 }
                    | _ -> () ]
                |> optional info native
            else
                let elements seen item =
                    visit seen (Nullability.element native.IsArray info) item
                    |> List.map (fun p ->
                        { p with Script = TList p.Script
                                 CollectionCost = p.CollectionCost + (if native.IsArray then 0 else 1) })
                    |> optional info native
                match elementType native with
                | Some item -> elements seen item
                | None when input -> scalar info native
                | None when native.IsGenericType && native.GetGenericTypeDefinition() = typedefof<Linq.IOrderedEnumerable<_>> ->
                    elements seen native.GenericTypeArguments[0]
                | None ->
                    match concreteElement available native with
                    | None -> scalar info native
                    | Some item when Array.contains item native.GenericTypeArguments ->
                        // Queue<Queue<int>> has a finite, strictly smaller element.
                        elements seen item
                    | Some item ->
                        let definition = if native.IsGenericType then native.GetGenericTypeDefinition() else native
                        if List.contains definition seen then [] else elements (definition::seen) item
        visit [] info native

    // Only the outer return may be a task. Reuse ordinary projections for T.
    let private projectReturn available register info (native: System.Type) =
        if native = typeof<Threading.Tasks.Task> then [plain (TTask TUnit)]
        elif native.IsGenericType && native.GetGenericTypeDefinition() = typedefof<Threading.Tasks.Task<_>> then
            project available register false (Nullability.generic 0 info) native.GenericTypeArguments[0]
            |> List.map (fun p -> { p with Script = TTask p.Script })
        else project available register false info native

    let private accessor (m: MethodBase) prefix = m.IsSpecialName && m.Name.StartsWith(prefix, StringComparison.Ordinal)

    let private unsupported available (t: System.Type) =
        let reason =
            if t.IsByRef then "ref and in parameters and byref returns are unsupported"
            elif t.IsPointer then "pointer"
            elif t.IsByRefLike then "byref-like type"
            elif typeof<Delegate>.IsAssignableFrom t then "delegate"
            elif typeof<Threading.Tasks.Task>.IsAssignableFrom t then "asynchronous task"
            elif unsupportedLifetime t then "asynchronous disposal only"
            elif typeof<Collections.IEnumerable>.IsAssignableFrom t && t <> typeof<string> then "unsupported collection shape"
            elif t.IsGenericType then "generic type"
            elif t.IsInterface then "interface"
            elif t.IsAbstract then "abstract class"
            elif not (available t.Assembly) then "unavailable assembly"
            else "no supported projection"
        $"{t} ({reason})"

    // Delegate signatures do not say whether the callee retains the callback
    // or dispatches it to a worker. Admit only synchronous framework families.
    let private synchronous (declaring: System.Type) name =
        declaring = typeof<Linq.Enumerable> || declaring = typeof<Array> ||
        (declaring = typeof<Text.RegularExpressions.Regex> && name = "Replace") ||
        (declaring = typeof<AggregateException> && name = "Handle") ||
        (declaring = typeof<Threading.SpinWait> && name = "SpinUntil")

    let private isDelegate (t: System.Type) = t.BaseType = typeof<MulticastDelegate>

    let private callbackProjection available register read (parameter: ParameterInfo) =
        let native = parameter.ParameterType
        // Func.Invoke describes an unconstrained TResult. Read the actual
        // collection nullability from the delegate at the call site.
        let info = read parameter
        let metadata index p =
            if native.IsGenericType && native.Namespace = "System" && native.Name.StartsWith("Func`",StringComparison.Ordinal) then
                Nullability.generic index info
            else read p
        let invoke = native.GetMethod("Invoke") |> nonNull
        let parameters = invoke.GetParameters() |> Array.toList
        let inputs = parameters |> List.mapi (fun i p -> project available register false (metadata i p) p.ParameterType)
        let output =
            if invoke.ReturnType = typeof<Void> then [plain TUnit]
            else project available register false (metadata parameters.Length invoke.ReturnParameter) invoke.ReturnType
        match output with
        | [result] when inputs |> List.forall (fun ps -> ps.Length = 1) ->
            let args = if inputs.IsEmpty then [TUnit] else inputs |> List.map (fun ps -> ps.Head.Script)
            let signature = List.foldBack (fun t rest -> TFun(t,rest)) args result.Script
            [ { plain signature with Numeric = result.Numeric + (inputs |> List.sumBy (fun ps -> ps.Head.Numeric)) } ]
        | _ -> []

    let private combinedResult returned outputs =
        match returned, List.map snd outputs with
        | t, [] -> t
        | TUnit, [t] -> t
        | TUnit, items -> TTuple items
        | t, items -> TTuple(t :: items)

    // For example, CollectionExtensions.Remove can return null through
    // out TValue only when TValue specializes to a reference type.
    let private nullableOutputs (m: MethodBase) =
        if not m.IsGenericMethodDefinition then Set.empty
        else
            m.GetParameters()
            |> Array.choose (fun p ->
                if p.IsOut && p.ParameterType.IsByRef && (p.ParameterType.GetElementType() |> nonNull).IsGenericParameter &&
                   p.CustomAttributes |> Seq.exists (fun a ->
                       a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute" ||
                       a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.MaybeNullAttribute") then Some p.Position
                else None)
            |> Set.ofArray

    let private nullableSlot (p: ParameterInfo) =
        let annotation name (attrs: seq<CustomAttributeData>) =
            attrs |> Seq.tryPick (fun a ->
                if a.AttributeType.FullName = "System.Runtime.CompilerServices." + name then
                    match a.ConstructorArguments[0].Value with
                    | :? byte as flag -> Some(flag = 2uy)
                    | _ -> None
                else None)
        annotation "NullableAttribute" p.CustomAttributes
        |> Option.orElseWith (fun () -> annotation "NullableContextAttribute" p.Member.CustomAttributes)
        |> Option.orElseWith (fun () -> annotation "NullableContextAttribute" (nonNull p.Member.DeclaringType).CustomAttributes)
        |> Option.defaultValue false

    // NullabilityInfoContext describes an unconstrained T as nullable even
    // after substitution. Distinguish a plain T from T? at its declaration.
    let private readClosedSlot read (p: ParameterInfo) =
        let owner = p.Member.DeclaringType |> nonNull
        let info = if p.ParameterType.IsPrimitive then None else read p
        if not owner.IsConstructedGenericType || p.ParameterType.IsValueType ||
           not (Nullability.nullable (p.Position >= 0) info) || nullableSlot p ||
           (p.CustomAttributes |> Seq.exists (fun a -> a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.MaybeNullAttribute")) then info
        else
            let flags = BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.Instance ||| BindingFlags.DeclaredOnly
            let original =
                owner.GetGenericTypeDefinition().GetMembers(flags)
                |> Array.tryPick (function
                    | :? MethodBase as m when m.MetadataToken = p.Member.MetadataToken ->
                        if p.Position >= 0 then Some(m.GetParameters().[p.Position].ParameterType)
                        else Some((m :?> MethodInfo).ReturnType)
                    | _ -> None)
            if original |> Option.exists (fun t -> t.IsGenericParameter && isNull t.DeclaringMethod) then None else info

    let private candidate available register read (rejections: ResizeArray<Rejection>) (declaring: System.Type) (method: MethodBase) =
        let setter = accessor method "set_"
        let getter = accessor method "get_"
        let instance = not (method.IsStatic || method.IsConstructor)
        let readonlyMember (attributes: seq<CustomAttributeData>) =
            attributes |> Seq.exists (fun a -> a.AttributeType.FullName = "System.Runtime.CompilerServices.IsReadOnlyAttribute")
        let reject reason =
            let arity =
                method.GetParameters()
                |> Array.filter (fun p -> not (p.ParameterType.IsByRef && p.IsOut && not p.IsIn && not method.IsConstructor))
                |> Array.length
            rejections.Add { ClrSignature = string method; Reason = reason; InputCount = arity }
            []
        if method.IsAbstract && method.IsStatic then reject "Static abstract interface member"
        elif method.ContainsGenericParameters && (not method.IsGenericMethodDefinition || declaring = typeof<Activator>) then
            reject "Open generic type or runtime activation"
        elif method.IsGenericMethodDefinition && method.CustomAttributes |> Seq.exists (fun a ->
                a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute" ||
                a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute") then
            reject "Generic method requires dynamic code or unreferenced metadata"
        elif method.CallingConvention.HasFlag CallingConventions.VarArgs then reject "Variable argument list"
        elif setter && declaring.IsValueType && (nonNull method.DeclaringType).IsInterface then
            reject "Interface setters on structs would update a boxed copy"
        elif instance && declaring.IsValueType && not (getter || setter ||
                readonlyMember declaring.CustomAttributes || readonlyMember method.CustomAttributes) then
            reject "Potentially mutating struct method"
        else
            // Only pure out parameters disappear from the script's inputs.
            // ref, in and mixed [In, Out] byrefs have no input projection.
            let outputs, parameters =
                method.GetParameters() |> Array.toList |> List.partition (fun p ->
                    p.ParameterType.IsByRef && p.IsOut && not p.IsIn && not method.IsConstructor)
            let mutable shapes = Map.empty
            let projectSlot input info (t: System.Type) =
                let normal =
                    if input then project available register true info t
                    else projectReturn available register info t
                if normal.IsEmpty && method.IsGenericMethodDefinition && t.IsConstructedGenericType &&
                   t.ContainsGenericParameters && objectSurface available t &&
                   (t.GenericTypeArguments |> Array.forall (fun a -> a.IsGenericParameter || not a.ContainsGenericParameters)) then
                    let id = method.GetGenericArguments().Length + shapes.Count + 1
                    shapes <- Map.add id t shapes
                    optional input info t [plain (TVar id)]
                else normal
            let projectedOutputs =
                outputs |> List.choose (fun p ->
                    match project available register false (read p) (p.ParameterType.GetElementType() |> nonNull) with
                    | [value] -> Some(p.Position, value.Script)
                    | _ -> None)
            let inputs = parameters |> List.map (fun p ->
                if isDelegate p.ParameterType && synchronous declaring method.Name then
                    callbackProjection available register read p
                else projectSlot true (read p) p.ParameterType)
            let result, attributes =
                match method with
                | :? MethodInfo as m when not setter ->
                    let output =
                        if m.ReturnType = typeof<Void> then [plain TUnit]
                        // This API guarantees string entries despite the legacy
                        // IDictionary signature. Never infer object projections.
                        elif declaring = typeof<Environment> && m.Name = "GetEnvironmentVariables" && m.ReturnType = typeof<Collections.IDictionary> then
                            [plain (TMap(TString,TString))]
                        else projectSlot false (read m.ReturnParameter) m.ReturnType
                    output, m.ReturnParameter.CustomAttributes
                | _ when method.IsConstructor && dictionaryShape false declaring ->
                    project available register false None declaring, Seq.empty
                | _ -> [plain (TNamed(register declaring))], Seq.empty
            match result with
            | [{ Script = TTask _ }] when not outputs.IsEmpty || parameters |> List.exists (fun p ->
                    isDelegate p.ParameterType || (p.ParameterType = typeof<Threading.CancellationToken> && not p.IsOptional)) ->
                reject "Async imports cannot take callbacks, out parameters or required cancellation tokens"
            | [output] when projectedOutputs.Length = outputs.Length && not (List.exists List.isEmpty inputs) ->
                let conditions =
                    attributes
                    |> Seq.choose (fun a ->
                        if a.AttributeType.FullName = "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute" then
                            Some(string a.ConstructorArguments[0].Value)
                        else None) |> Set.ofSeq
                let combinations = List.foldBack (fun choices tails -> [for c in choices do for tail in tails -> c::tail]) inputs [[]]
                [ for args in combinations do
                    let guaranteed =
                        List.exists2 (fun (p: ParameterInfo) a ->
                            (Option.ofObj p.Name |> Option.exists conditions.Contains) && (match a.Script with TOption _ -> false | _ -> true)) parameters args
                    let returnType = match output.Script with TOption t when guaranteed -> t | t -> t
                    let resultType = combinedResult returnType projectedOutputs
                    let types = if args.IsEmpty && not (getter && instance) then [TUnit] else List.map _.Script args
                    let types = if instance then receiverType register declaring :: types else types
                    yield { Method = method; InterfaceFallback = instance && not declaring.IsInterface && (nonNull method.DeclaringType).IsInterface
                            Shapes = shapes; Plan = None; Arity = types.Length; Return = returnType; Outputs = projectedOutputs
                            Rank = (List.sumBy _.CollectionCost args, List.sumBy _.Numeric args, List.sumBy _.Lift args)
                            Signature = List.foldBack (fun arg rest -> TFun(arg, rest)) types resultType } ]
            | _ ->
                [ for p,projections in List.zip parameters inputs do
                    if projections.IsEmpty then
                        if isDelegate p.ParameterType && not (synchronous declaring method.Name) then
                            yield $"Parameter '{p.Name}' requires a delegate outside the supported synchronous APIs"
                        else yield $"Parameter '{p.Name}' uses {unsupported available p.ParameterType}"
                  for p in outputs do
                    if not (projectedOutputs |> List.exists (fun (i,_) -> i = p.Position)) then
                        yield $"Output '{p.Name}' uses {unsupported available (p.ParameterType.GetElementType() |> nonNull)}"
                  match method with
                  | :? MethodInfo as m when result.IsEmpty -> yield $"Return type is {unsupported available m.ReturnType}"
                  | _ -> () ]
                |> String.concat ". " |> reject

    let rec private arguments = function TFun(a,b) -> a :: arguments b | _ -> []

    let private bestRanks choices =
        let rank c =
            let defaults =
                match c.Plan with
                | None -> 0
                | Some(_,inputs) -> inputs |> List.sumBy (function Supplied _ -> 0 | _ -> 1)
            c.InterfaceFallback,c.Rank,defaults,not c.Outputs.IsEmpty,c.Method.IsGenericMethod
        let best = choices |> List.map rank |> List.min
        choices |> List.filter (fun c -> rank c = best)

    let private lookupFrameworkType typeName =
        framework.Value
        |> List.tryPick (fun assembly -> assembly.GetType(typeName, false, false) |> Option.ofObj)
        |> Option.filter _.IsVisible

    let private unknownType lookupType span (name: string) =
        match [1..8] |> List.tryPick (fun arity -> lookupType $"{name}`{arity}") with
        | Some _ -> report span name (UnsupportedType "Open generic types are unsupported.") [] []
        | None -> report span name UnknownType [] []

    let private indexer = "#index"

    let private memberDisplay (declaring: System.Type) memberName =
        let label = if declaring.IsGenericType then displayType declaring else nonNull declaring.FullName
        if memberName = ".ctor" then label + " constructor"
        elif memberName = indexer then label + "[]"
        else label + "." + memberName

    // Keep the interface MethodInfo for invocation and code generation. The
    // concrete receiver remains the first parameter of the FScript signature.
    let private interfaces available (declaring: System.Type) instance =
        if instance && objectType available declaring then
            declaring.GetInterfaces() |> Array.filter (objectType available)
        else Array.empty

    let private explicitImplementation (declaring: System.Type) (method: MethodBase) =
        let owner = nonNull method.DeclaringType
        if not owner.IsInterface || declaring.IsInterface then true
        else
            let mapping = declaring.GetInterfaceMap owner
            mapping.InterfaceMethods |> Array.tryFindIndex (fun m -> (m :> MethodBase) = method)
            |> Option.exists (fun index ->
                let target = mapping.TargetMethods[index]
                isNull target || not target.IsPublic || target.Name <> method.Name || (nonNull target.DeclaringType).IsInterface)

    let private discover available register span (declaring: System.Type) instance memberName updating =
        let name = memberDisplay declaring memberName
        let flags =
            if not instance then BindingFlags.Public ||| BindingFlags.Static ||| BindingFlags.DeclaredOnly
            elif primitiveReceivers |> List.exists (fun (_,native) -> native = declaring) then
                BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.DeclaredOnly
            else BindingFlags.Public ||| BindingFlags.Instance
        let owners = Array.append [|declaring|] (interfaces available declaring instance)
        let methods =
            if memberName = indexer then
                // Only the default indexed property can use C# bracket access.
                // Inspect metadata without executing any attributes or getters.
                owners |> Array.collect (fun owner ->
                    owner.GetDefaultMembers()
                    |> Array.choose (function
                        | :? PropertyInfo as p when p.GetIndexParameters().Length = 1 ->
                            p.GetGetMethod() |> Option.ofObj |> Option.filter (fun m -> not m.IsStatic)
                            |> Option.map (fun m -> m :> MethodBase)
                        | _ -> None))
            elif memberName = ".ctor" then
                if declaring.IsAbstract || not (objectType available declaring || dictionaryShape true declaring) then report span name (UnsupportedType (unsupported available declaring)) [] []
                let constructors = declaring.GetConstructors() |> Array.map (fun c -> c :> MethodBase)
                if declaring.IsValueType && not (constructors |> Array.exists (fun c -> c.GetParameters().Length = 0)) then
                    // Implicit zero initialization has no ConstructorInfo. Keep a
                    // closed, parameterless factory for interpreter invocation.
                    let factory = typeof<Activator>.GetMethods() |> Array.find (fun m ->
                        m.Name = "CreateInstance" && m.IsGenericMethodDefinition && m.GetParameters().Length = 0)
                    Array.append constructors [|factory.MakeGenericMethod(declaring) :> MethodBase|]
                else constructors
            else
                let properties =
                    owners |> Array.collect (fun t -> t.GetMember(memberName, MemberTypes.Property, flags) |> Array.map (fun p -> p :?> PropertyInfo))
                    |> Array.filter (fun p -> p.Name = memberName && p.GetIndexParameters().Length = 0)
                    |> Array.choose (fun p ->
                        let accessor = if updating then p.GetSetMethod() else p.GetGetMethod()
                        accessor |> Option.ofObj |> Option.filter (fun m ->
                            not updating || not (m.ReturnParameter.GetRequiredCustomModifiers()
                                |> Array.exists (fun t -> t.FullName = "System.Runtime.CompilerServices.IsExternalInit"))))
                if updating && properties.Length = 0 then report span name (MissingMember "writable public property") [] []
                let ordinary =
                    if updating then Array.empty else
                    owners |> Array.collect (fun t -> t.GetMember(memberName, MemberTypes.Method, flags))
                    |> Array.choose (function :? MethodInfo as m when not m.IsSpecialName -> Some m | _ -> None)
                Array.append properties ordinary |> Array.map (fun m -> m :> MethodBase)
        let methods =
            if owners.Length = 1 then methods
            else
                let methods = methods |> Array.filter (explicitImplementation declaring)
                methods |> Array.filter (fun m ->
                    methods |> Array.exists (fun other ->
                        (nonNull m.DeclaringType).IsInterface && (nonNull other.DeclaringType).IsInterface &&
                        m.DeclaringType <> other.DeclaringType &&
                        (nonNull m.DeclaringType).IsAssignableFrom(other.DeclaringType) &&
                        Array.map (fun (p: ParameterInfo) -> p.ParameterType) (m.GetParameters()) = Array.map (fun (p: ParameterInfo) -> p.ParameterType) (other.GetParameters())) |> not)
        if methods.Length = 0 then
            let kind =
                if memberName = indexer then "readable single-argument indexer"
                elif instance then "instance method or property"
                else "static method or property"
            report span name (MissingMember ("public " + kind)) [] []
        let read = readClosedSlot (Nullability.reader ())
        let rejected = ResizeArray<Rejection>()
        let choices =
            methods |> Array.toList |> List.collect (candidate available register read rejected declaring)
        let rejected = rejected |> Seq.sortBy _.ClrSignature |> List.ofSeq
        if choices.IsEmpty then report span name UnsupportedSignature [] rejected
        choices,rejected

    let private rankCandidates choices =
        choices
            |> List.groupBy (fun c -> arguments c.Signature)
            |> List.collect (fun (_,group) ->
                // Keep distinct output shapes until tuple patterns and result
                // annotations have constrained the application.
                if group |> List.exists (fun c -> not c.Outputs.IsEmpty) then
                    group |> List.groupBy _.Signature |> List.collect (snd >> bestRanks)
                else bestRanks group)

    let private inputParameters (c: Candidate) =
        c.Method.GetParameters() |> Array.toList
        |> List.filter (fun p -> not (c.Outputs |> List.exists (fun (i,_) -> i = p.Position)))

    let private defaultInput span (p: ParameterInfo) typ =
        let native = p.ParameterType
        let literal l = Some(Constant(ELiteral(l,span)))
        if not p.HasDefaultValue then None
        else
            match p.DefaultValue,typ with
            | null,TOption _ -> Some(Constant(ENone span))
            | null,TNamed _ when native.IsValueType && native.GetConstructor(System.Type.EmptyTypes) = null ->
                Some(ZeroStruct native)
            | null,_ -> None
            | (:? string as v),TString -> literal (LString v)
            | (:? bool as v),TBool -> literal (LBool v)
            | v,TInt ->
                try literal (LInt(Convert.ToInt64 v))
                with :? OverflowException -> None
            | v,TFloat -> literal (LFloat(Convert.ToDouble v))
            | v,TNamed _ when native.IsEnum -> literal (LEnum(enumValue native v))
            | _ -> None

    // Inference sees source-order arguments. Keep the original CLR projection
    // intact for linkage and reconstruct its input order after selection.
    let private adapt span offset args (c: Candidate) =
        let ps = inputParameters c
        let named = List.exists (CallArguments.label >> Option.isSome) args
        if not named && not (ps |> List.exists _.IsOptional) then Ok c
        else
            let parameters = ps |> List.map (fun p -> defaultArg (Option.ofObj p.Name) $"arg{p.Position+1}",p.IsOptional)
            let required = parameters |> List.indexed |> List.choose (fun (i,(_,opt)) -> if opt then None else Some i)
            let positions =
                if named then CallArguments.positions parameters args
                elif args.Length <= required.Length || (required.IsEmpty && args.Length = 1) then Ok required
                else
                    let p = ps |> List.find _.IsOptional
                    Error(Ast.spanOfExpr args[required.Length], $"Optional parameter '{p.Name}' must be supplied by name")
            match positions with
            | Error e -> Error e
            | Ok indices ->
                let original = arguments c.Signature
                let inputs = List.skip offset original
                let rec plan i acc = function
                    | [] -> Ok(List.rev acc)
                    | (p: ParameterInfo)::tail ->
                        match List.tryFindIndex ((=) i) indices with
                        | Some _ when p.ParameterType = typeof<Threading.CancellationToken> && (match c.Return with TTask _ -> true | _ -> false) ->
                            Error(span,"Omit the cancellation token for asynchronous .NET imports.")
                        | Some j -> plan (i+1) (Supplied(j+offset)::acc) tail
                        | None when not p.IsOptional -> Error(span,$"Missing required parameter '{p.Name}'")
                        | None ->
                            match defaultInput span p inputs[i] with
                            | Some v -> plan (i+1) (v::acc) tail
                            | None -> Error(span,$"Supply '{p.Name}' explicitly. Its .NET default cannot be represented.")
                match plan 0 [] ps with
                | Error e -> Error e
                | Ok slots ->
                    let rec result = function TFun(_,t) -> result t | t -> t
                    let suppliedTypes = if indices.IsEmpty then [TUnit] else indices |> List.map (fun i -> inputs[i])
                    let types = List.take offset original @ suppliedTypes
                    let signature = List.foldBack (fun t rest -> TFun(t,rest)) types (result c.Signature)
                    let slots = if offset = 1 then Supplied 0::slots else slots
                    Ok { c with Signature = signature; Arity = types.Length; Plan = Some(c,slots) }

    // Keep primitive elements unboxed while filling a fresh CLR container.
    // Interface inputs still get a mutable List, even for an empty source.
    let private copyScalars array convert (values: Value list) =
        if array then
            let result = Array.zeroCreate values.Length
            let mutable i = 0
            for value in values do
                result[i] <- convert value
                i <- i + 1
            box result
        else
            let result = ResizeArray(values.Length)
            for value in values do result.Add(convert value)
            box result

    let private integer = function VInt n -> n | _ -> invalidArg "value" "Expected an integer."
    let private floating = function VFloat x -> x | _ -> invalidArg "value" "Expected a float."
    let private boolean = function VBool b -> b | _ -> invalidArg "value" "Expected a bool."

    let rec internal argument (native: System.Type) value : obj | null =
        match value with
        | VHostManaged host when Types.isEnumName host.Descriptor.Name ->
            let core = Nullable.GetUnderlyingType(native) |> Option.ofObj |> Option.defaultValue native
            if not core.IsEnum || nativeName core <> host.Descriptor.Name then invalidArg "value" "Expected matching enum type."
            Enum.ToObject(core,(unbox<EnumValue> host.Payload).Bits)
        | VHostManaged host when native.IsInstanceOfType host.Payload -> host.Payload
        | VOption None -> null
        | VOption(Some v) -> argument native v
        | VMap values ->
            let types = native.GenericTypeArguments
            let result = Activator.CreateInstance(dictionary.MakeGenericType(types)) :?> Collections.IDictionary
            for KeyValue(key,value) in values do
                let scalar =
                    match key with
                    | MKString s -> VString s
                    | MKBool b -> VBool b
                    | MKInt i -> VInt i
                    | _ -> invalidArg "key" "Unsupported .NET dictionary key."
                result.Add(argument types[0] scalar |> nonNull, argument types[1] value)
            box result
        | VList values ->
            let element = elementType native |> Option.get
            if element = typeof<int64> then copyScalars native.IsArray integer values
            elif element = typeof<int32> then copyScalars native.IsArray (integer >> Checked.int32) values
            elif element = typeof<byte> then copyScalars native.IsArray (integer >> Checked.byte) values
            elif element = typeof<double> then copyScalars native.IsArray floating values
            elif element = typeof<bool> then copyScalars native.IsArray boolean values
            elif native.IsArray then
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

    // CLR array casts allow signed and unsigned elements of the same width.
    // Those must use checked numeric conversion instead of bit reinterpretation.
    let private exactElements (items: seq<'T>) =
        let t = items.GetType()
        not t.IsArray || t = typeof<'T[]>

    let rec internal decode semantic (value: obj | null) =
        match semantic, value with
        | TUnit, _ -> VUnit
        | TOption t, v -> VOption(Option.ofObj v |> Option.map (decode t))
        | _, null -> invalidOp "Unexpected null returned by .NET."
        | TMap(k,v), (:? Collections.IEnumerable as items) ->
            let mutable result = Map.empty
            let add key value =
                let key =
                    match decode k key with
                    | VString s -> MKString s
                    | VBool b -> MKBool b
                    | VInt n -> MKInt n
                    | _ -> invalidOp "Unsupported .NET dictionary key."
                if result.ContainsKey key then invalidOp "Duplicate key in .NET dictionary snapshot."
                result <- result.Add(key,decode v value)
            match items with
            | :? Collections.IDictionary as dict ->
                let it = dict.GetEnumerator()
                try
                    while it.MoveNext() do add it.Key it.Value
                finally
                    match it with :? IDisposable as d -> d.Dispose() | _ -> ()
            | _ ->
                // An IReadOnlyDictionary need not implement IDictionary.
                for pair in items do
                    let pair = nonNull pair
                    let t = pair.GetType()
                    add ((t.GetProperty("Key") |> nonNull).GetValue pair) ((t.GetProperty("Value") |> nonNull).GetValue pair)
            VMap result
        | TList TInt, (:? seq<int64> as items) when exactElements items -> VList [for n in items -> VInt n]
        | TList TInt, (:? seq<int32> as items) when exactElements items -> VList [for n in items -> VInt(int64 n)]
        | TList TInt, (:? seq<byte> as items) when exactElements items -> VList [for n in items -> VInt(int64 n)]
        | TList TFloat, (:? seq<double> as items) -> VList [for x in items -> VFloat x]
        | TList TBool, (:? seq<bool> as items) -> VList [for b in items -> VBool b]
        | TList t, (:? Collections.IEnumerable as items) ->
            items |> Seq.cast<obj | null> |> Seq.map (decode t) |> List.ofSeq |> VList
        | TNamed name, payload when Types.isEnumName name ->
            VHostManaged { Descriptor = descriptor name; Fields = Map.empty; Payload = enumValue (payload.GetType()) payload }
        | TNamed name, payload -> VHostManaged { Descriptor = descriptor name; Fields = Map.empty; Payload = payload }
        | TInt, n -> VInt(Convert.ToInt64(n, Globalization.CultureInfo.InvariantCulture))
        | TFloat, x -> VFloat(Convert.ToDouble(x, Globalization.CultureInfo.InvariantCulture))
        | TBool, (:? bool as b) -> VBool b
        | TString, (:? string as s) -> VString s
        | _ -> invalidOp "Unsupported .NET result."

    // The delegate may be invoked by a lazy iterator during decode. Keep its
    // scope open until the entire result has been materialized, even on failure.
    type internal CallbackScope() =
        let mutable thread = Environment.CurrentManagedThreadId
        member _.Check() =
            if thread <> Environment.CurrentManagedThreadId then
                invalidOp "A .NET callback must run synchronously on the calling thread."
        interface IDisposable with member _.Dispose() = thread <- 0

    // Build the typed adapter once per binding. Only the invocation captures
    // the script function, execution context and lifetime of the current call.
    let internal callbackFactory (native: System.Type) signature =
        let invoke = native.GetMethod("Invoke") |> nonNull
        let parameters = invoke.GetParameters() |> Array.map (fun p -> Expression.Parameter(p.ParameterType,p.Name))
        let inputs = arguments signature |> List.toArray
        let boxed = parameters |> Array.map (fun p -> Expression.Convert(p,typeof<obj>) :> Expression)
        let apply = Expression.Parameter(typeof<Func<obj array,obj>>, "apply")
        let call = Expression.Invoke(apply,Expression.NewArrayInit(typeof<obj>,boxed))
        let body : Expression =
            if invoke.ReturnType = typeof<Void> then Expression.Block(call,Expression.Empty())
            else Expression.Convert(call,invoke.ReturnType)
        let adapter = Expression.Lambda(native,body,parameters)
        let factory = Expression.Lambda<Func<Func<(obj | null) array,obj | null>,Delegate>>(adapter,apply).Compile(true)
        fun (scope: CallbackScope) (context: ExternalCallContext) fn ->
            factory.Invoke(fun values ->
                scope.Check()
                context.CheckRuntime()
                let mutable result = fn
                if values.Length = 0 then result <- context.Apply fn VUnit
                else
                    for i in 0 .. values.Length-1 do
                        result <- context.Apply result (decode inputs[i] values[i])
                if invoke.ReturnType = typeof<Void> then null else argument invoke.ReturnType result)

    // Compare nullable annotations recursively, including element types. A
    // nullable string/array must retain the distinction between null and empty.
    let private spanTarget method =
        let reader = lazy (Nullability.reader())
        let rec equivalent input (t: System.Type) a b =
            Nullability.nullable input a = Nullability.nullable input b &&
            if t.HasElementType then
                equivalent input (nonNull (t.GetElementType())) (Nullability.element true a) (Nullability.element true b)
            else
                t.GenericTypeArguments |> Array.mapi (fun i arg ->
                    equivalent input arg (Nullability.generic i a) (Nullability.generic i b)) |> Array.forall id
        let compatible (a: ParameterInfo) (b: ParameterInfo) upgrade =
            let x,y = reader.Value a,reader.Value b
            let input = a.Position >= 0 && not a.IsOut
            if not upgrade then equivalent input a.ParameterType x y
            else
                not (Nullability.nullable true x) &&
                (a.ParameterType = typeof<string> ||
                 equivalent true (nonNull (a.ParameterType.GetElementType())) (Nullability.element true x) (Nullability.generic 0 y))
        SpanOverloads.select compatible method

    let private bind name span (choice: Candidate) =
        let original = choice.Method
        let method = spanTarget original
        let adapter = if method = original then None else Some(SpanOverloads.adapter original method)
        let parameters = original.GetParameters() |> Array.map _.ParameterType
        let display = (method.DeclaringType |> nonNull).FullName + "." + method.Name
        let inputSlots = parameters |> Array.indexed |> Array.filter (fun (_,t) -> not t.IsByRef)
        let callbacks =
            if inputSlots |> Array.exists (snd >> isDelegate) then
                let offset = if method.IsStatic || method.IsConstructor then 0 else 1
                let types = arguments choice.Signature |> List.toArray
                inputSlots |> Array.mapi (fun i (_,t) ->
                    if isDelegate t then Some(lazy (callbackFactory t types[i+offset])) else None)
            else [||]
        // Select common numeric conversions once for the closed overload.
        let converters = inputSlots |> Array.map (fun (_,t) ->
            if t = typeof<int64> then integer >> box
            elif t = typeof<int32> then integer >> Checked.int32 >> box
            elif t = typeof<byte> then integer >> Checked.byte >> box
            else argument t)
        let taskResult =
            match choice.Return,method with
            | TTask t, (:? MethodInfo as m) ->
                let result = if t = TUnit then None else Some(m.ReturnType.GetProperty("Result") |> nonNull)
                Some(t,result)
            | _ -> None
        let permissions =
            if taskResult.IsSome then HostPermissions.Native ||| HostPermissions.Threading else HostPermissions.Native
        let instance = not (method.IsStatic || method.IsConstructor)
        let setter = accessor method "set_"
        let projectResult =
            match choice.Return with
            | TNamed name when not (Types.isEnumName name) ->
                let description = descriptor name
                fun (payload:obj | null) ->
                    match payload with
                    | null -> invalidOp "Unexpected null returned by .NET."
                    | payload -> VHostManaged { Descriptor = description; Fields = Map.empty; Payload = payload }
            | t -> decode t
        let invoke (context: ExternalCallContext) args =
            context.CheckPermissions permissions
            try
                let target =
                    if not instance then null
                    else
                        match args with
                        | VHostManaged host :: _ ->
                            // A setter or getter on a boxed struct must never change the original box.
                            System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(host.Payload)
                        | ((VString _ | VInt _ | VFloat _ | VBool _) as value) :: _ ->
                            argument (nonNull method.DeclaringType) value
                        | _ -> invalidOp "Expected a .NET receiver."
                let args = if instance then List.tail args else args
                let inputs = if parameters.Length = 0 then Array.empty else Array.zeroCreate<obj | null> parameters.Length
                use scope : CallbackScope | null = if callbacks.Length > 0 then new CallbackScope() else null
                if inputSlots.Length > 0 then
                    args |> List.iteri (fun i arg ->
                        let index,_ = inputSlots[i]
                        inputs[index] <-
                            match scope with
                            | null -> converters[i] arg
                            | active ->
                                match callbacks[i] with
                                | Some factory -> factory.Value active context arg
                                | None -> converters[i] arg)
                let value =
                    match adapter,method with
                    | Some call,_ -> call.Value.Invoke(target,inputs)
                    | None,(:? ConstructorInfo as ctor) -> ctor.Invoke(inputs)
                    | _ ->
                        let value = method.Invoke(target, inputs)
                        if setter then target else value
                let returned =
                    match taskResult with
                    | None -> projectResult value
                    | Some(t,result) ->
                        let pending = nonNull value :?> Threading.Tasks.Task
                        HostInterop.startTask context (fun _ -> task {
                            try
                                do! pending.ConfigureAwait(false)
                                match result with
                                | None -> return VUnit
                                | Some property -> return decode t (property.GetValue pending)
                            with error ->
                                return raise (EvalException { Span = span; Message = $"{display}: {error.Message}" })
                        })
                match choice.Outputs with
                | [] -> returned
                | slots ->
                    let outputs = slots |> List.map (fun (index,t) -> decode t inputs[index])
                    match returned, outputs with
                    | VUnit, [item] -> item
                    | VUnit, items -> VTuple items
                    | _ -> VTuple(returned :: outputs)
            with ex ->
                match ex.GetBaseException() with
                | EvalException _ as original -> raise original
                | :? OperationCanceledException as canceled -> raise canceled
                | error -> raise (EvalException { Span = span; Message = $"{display}: {error.Message}" })
        { Method = method
          Function = { Name = name; RequiredPermissions = permissions
                       Scheme = Forall([], choice.Signature); Arity = choice.Arity; Impl = invoke } }

    // NullabilityInfo reports unconstrained T and T? alike. For a bare
    // generic return, the return annotation overrides the nullable context.
    // T? is optional for references but still a plain T for value types.
    let private nullableGenericResult (method: MethodBase) =
        match method with
        | :? MethodInfo as m when m.IsGenericMethodDefinition && m.ReturnType.IsGenericParameter ->
            nullableSlot m.ReturnParameter
        | _ -> false

    // Give each occurrence an independent provisional type. Preserve the parts
    // shared by all candidates so normal inference can propagate constraints
    // through let bindings, pipelines and higher-order arguments.
    let private provisional flexible name (choices: Candidate list) =
        // Template variables use the method's one-based generic positions.
        let mutable id = choices |> List.map (fun c ->
            if c.Method.IsGenericMethodDefinition then c.Method.GetGenericArguments().Length + c.Shapes.Count else 0) |> List.max
        let rec common types =
            match List.distinct types with
            | [t] -> t
            | ts ->
                let arrows = ts |> List.choose (function TFun(a,b) -> Some(a,b) | _ -> None)
                if arrows.Length = ts.Length then TFun(common (List.map fst arrows), common (List.map snd arrows))
                else
                    id <- id + 1
                    TVar id
        // A shared base parameter must not force its argument to have exactly
        // that type before the actual reference type has been observed.
        let rec openInputs index = function
            | TFun(input,rest) ->
                let parameter =
                    if flexible index input then
                        id <- id + 1
                        match input with TOption _ -> TOption(TVar id) | _ -> TVar id
                    else input
                TFun(parameter,openInputs (index+1) rest)
            | result -> result
        let template c =
            if nullableGenericResult c.Method || (not c.Outputs.IsEmpty && not (nullableOutputs c.Method).IsEmpty) then
                id <- id + 1
                let rec result = function TFun(a,b) -> TFun(a,result b) | _ -> TVar id
                result c.Signature
            else c.Signature
        let signature = common (choices |> List.map template) |> openInputs 0
        { Name = name; RequiredPermissions = HostPermissions.Native
          Scheme = Forall([1..id], signature); Arity = choices |> List.map _.Arity |> List.min
          Impl = fun _ _ -> invalidOp "Unresolved .NET method." }

    let rec private matches inferred concrete =
        match inferred, concrete with
        | TVar _, _ -> true
        | TBitwise _, TInt -> true
        | TBitwise _, TNamed n -> Types.isFlagsName n
        | TNumeric _, (TInt | TFloat) -> true
        | TIntegerLiteral _, TInt -> true
        | TMap(a,b), TMap(x,y)
        | TFun(a,b), TFun(x,y) -> matches a x && matches b y
        | TTask a, TTask b | TList a, TList b | TOption a, TOption b -> matches a b
        | TTuple xs, TTuple ys -> xs.Length = ys.Length && List.forall2 matches xs ys
        | _ -> inferred = concrete

    // Generic inference is local to one imported occurrence. Concrete numeric
    // arguments use FScript's native widths, never an arbitrary narrow overload.
    // When T itself is a collection, choose one concrete representation
    // consistently for every occurrence, including delegates and out values.
    let rec private nativeArgument (types: Collections.Generic.Dictionary<string,System.Type>) = function
        | TInt -> Some typeof<int64>
        | TFloat -> Some typeof<double>
        | TBool -> Some typeof<bool>
        | TString -> Some typeof<string>
        | TNamed name when types.ContainsKey name -> Some types[name]
        | TList t -> nativeArgument types t |> Option.map (fun t -> t.MakeArrayType())
        | TMap((TInt | TBool | TString) as k,v) ->
            match nativeArgument types k, nativeArgument types v with
            | Some key, Some value -> Some(dictionary.MakeGenericType(key,value))
            | _ -> None
        | TOption(TOption _) -> None
        | TOption t -> nativeArgument types t |> Option.map (fun t ->
            if t.IsValueType then typedefof<Nullable<_>>.MakeGenericType(t) else t)
        | _ -> None

    let private closeType (types: Collections.Generic.Dictionary<string,System.Type>) (lookup: Span -> string -> System.Type option) ns typ arguments span =
        let name = ns + "." + typ
        let rec annotation = function
            | TRName "string" -> TString
            | TRName "bool" -> TBool
            | TRName "int" -> TInt
            | TRName "float" -> TFloat
            | TRName n when types.ContainsKey n -> TNamed n
            | TRPostfix(t,"list") -> TList(annotation t)
            | TRPostfix(t,"map") -> TMap(TString,annotation t)
            | TRMap(k,v) -> TMap(annotation k,annotation v)
            | _ -> fail span "Expected a supported scalar, list, map or imported CLR type argument."
        let args = arguments |> List.map annotation
        let definition =
            lookup span (name + "`" + string args.Length)
            |> Option.filter _.IsGenericTypeDefinition
            |> Option.defaultWith (fun () -> fail span $"No public generic type '{name}' with {args.Length} type argument(s).")
        if definition = dictionary then
            match args with
            | (TString | TInt | TBool)::_ -> ()
            | _ -> fail span "Dictionary keys must be string, int or bool."
        let native = args |> List.map (fun arg ->
            nativeArgument types arg |> Option.defaultWith (fun () -> fail span "Unsupported CLR type argument or map key."))
        try definition.MakeGenericType(Array.ofList native)
        with :? ArgumentException -> fail span $"Type arguments do not satisfy the CLR constraints for '{name}'."

    let private closeGeneric available register (types: Collections.Generic.Dictionary<string,System.Type>) inferred (choice: Candidate) =
        let definition = choice.Method :?> MethodInfo
        let parameters = definition.GetGenericArguments()
        let mutable substitutions = Map.empty
        let mutable conflict = false
        let nullableResult = nullableGenericResult definition
        let optionalOut = if choice.Outputs.IsEmpty then Set.empty else nullableOutputs definition
        let rec collect template actual =
            match template,actual with
            | _, (TVar _ | TNumeric _ | TBitwise _) -> ()
            | TVar i, t when choice.Shapes.ContainsKey i ->
                // Infer from a matching closed interface when it is the only
                // source of evidence. Validate assignability after closing.
                let template = choice.Shapes[i]
                match nativeArgument types t with
                | Some actual ->
                    let matches =
                        Array.append [|actual|] (actual.GetInterfaces())
                        |> Array.filter (fun t -> t.IsGenericType && t.GetGenericTypeDefinition() = template.GetGenericTypeDefinition())
                    match matches with
                    | [|matched|] ->
                        Array.iter2 (fun (formal:System.Type) actual ->
                            if formal.IsGenericParameter then
                                match project available register false None actual with
                                | [p] when nativeArgument types p.Script = Some actual ->
                                    collect (TVar(formal.GenericParameterPosition+1)) p.Script
                                | _ -> ()) template.GenericTypeArguments matched.GenericTypeArguments
                    | _ -> ()
                | None -> ()
            | TVar i, t ->
                let t = match t with TIntegerLiteral _ -> TInt | _ -> t
                match Map.tryFind i substitutions with
                | _ when not (Types.ftvType t).IsEmpty -> ()
                | None -> substitutions <- Map.add i t substitutions
                | Some previous -> if previous <> t then conflict <- true
            | TMap(a,b),TMap(x,y)
            | TFun(a,b),TFun(x,y) -> collect a x; collect b y
            | TTask t,TTask v | TOption t,TOption v | TList t,TList v -> collect t v
            | TTuple ts,TTuple vs when ts.Length = vs.Length -> List.iter2 collect ts vs
            | _ -> ()
        let rec gather signature evidence =
            match signature,evidence with
            | TFun(a,b),TFun(x,y) -> collect a x; gather b y
            | _ when not optionalOut.IsEmpty -> ()
            | TVar i,TOption t when nullableResult ->
                if not (substitutions.ContainsKey i) then collect signature t
            | _ -> collect signature evidence
        gather choice.Signature inferred
        if conflict then Error "Conflicting types for a repeated generic parameter."
        elif substitutions.Count < parameters.Length then Ok choice
        else
            let nativeArgs = parameters |> Array.choose (fun p -> nativeArgument types substitutions[p.GenericParameterPosition+1])
            if nativeArgs.Length <> parameters.Length then Error "Generic arguments must be supported scalar or nominal .NET types, lists or maps."
            elif definition.DeclaringType = typeof<Enum> && not nativeArgs[0].IsEnum then
                Error "System.Enum requires an enum type argument."
            else
                try
                    let method = definition.MakeGenericMethod(nativeArgs)
                    for KeyValue(id,shape) in choice.Shapes do
                        let args = shape.GenericTypeArguments |> Array.map (fun t ->
                            if t.IsGenericParameter then nativeArgs[t.GenericParameterPosition] else t)
                        let closed = shape.GetGenericTypeDefinition().MakeGenericType(args)
                        substitutions <- Map.add id (TNamed(register closed)) substitutions
                    let substitute = Types.substitute substitutions
                    let optional t = match t with TOption _ -> t | _ -> TOption t
                    let returned = substitute choice.Return
                    let returned = if nullableResult && not method.ReturnType.IsValueType then optional returned else returned
                    let outputs = choice.Outputs |> List.map (fun (i,t) ->
                        let value = substitute t
                        if optionalOut.Contains i && not (method.GetParameters().[i].ParameterType.GetElementType() |> nonNull).IsValueType then
                            i,optional value
                        else i,value)
                    let result = combinedResult returned outputs
                    let rec close c =
                        let signature = List.foldBack (fun arg rest -> TFun(substitute arg,rest)) (arguments c.Signature) result
                        { c with Method = method; Signature = signature; Return = returned; Outputs = outputs
                                 Plan = c.Plan |> Option.map (fun (original,slots) -> close original,slots) }
                    Ok (close choice)
                with :? ArgumentException -> Error "The inferred type arguments do not satisfy the CLR generic constraints."

    // Only nominal reference inputs may widen. Neither structural FScript
    // values nor CLR value types participate, even through an interface.
    let private referenceUpcast (source: System.Type) (target: System.Type) =
        not source.IsValueType && not target.IsValueType && target <> typeof<obj> &&
        source <> target && target.IsAssignableFrom source

    let private reference (types: Collections.Generic.Dictionary<string,System.Type>) = function
        | TNamed n when types.ContainsKey n && not types[n].IsValueType -> Some types[n]
        | _ -> None

    let private canWiden types actual expected =
        let check a b =
            match reference types a, reference types b with
            | Some source,Some target -> referenceUpcast source target
            | _ -> false
        match actual,expected with
        | TOption a,TOption b -> check a b
        | _ -> check actual expected

    let private flexible types offset index input =
        let core = match input with TOption t -> t | t -> t
        index >= offset && (reference types core |> Option.exists (fun t -> not t.IsSealed))

    let private withInputs signature inputs =
        let rec result = function TFun(_,rest) -> result rest | t -> t
        List.foldBack (fun t rest -> TFun(t,rest)) inputs (result signature)

    // The FScript external consumes the source type, while MethodBase keeps
    // the CLR destination. Named/default calls also need the native slot order.
    let private specializeInputs types offset supplied inferred (c: Candidate) =
        let actual = arguments inferred
        let inputs = arguments c.Signature
        let adapted = inputs |> List.mapi (fun i target ->
            match List.tryItem i actual with
            | Some source when i >= offset && supplied i && canWiden types source target -> source
            | _ -> target)
        if inputs = adapted then c
        else
            let plan = c.Plan |> Option.map (fun (original,slots) ->
                let nativeInputs = List.map2 (fun t slot ->
                    match slot with Supplied i -> adapted[i] | _ -> t) (arguments original.Signature) slots
                { original with Signature = withInputs original.Signature nativeInputs }, slots)
            { c with Signature = withInputs c.Signature adapted; Plan = plan }

    // Prefer a more specific target only when every other parameter is at
    // least as specific. Unrelated interfaces and crossed preferences tie.
    let internal moreSpecific types left right =
        left <> right && List.length left = List.length right &&
        List.forall2 (fun a b -> a = b || canWiden types a b) left right

    type private Site =
        { Display: string
          Location: Span
          Offset: int
          Choices: Candidate list
          Rejections: Rejection list
          Arguments: Collections.Generic.Dictionary<int,Span * FScript.Language.Type> }

    let private diagnose site span choices issue =
        let candidates =
            choices |> List.map (fun (c: Candidate) ->
                let signature = match c.Signature with TFun(_,t) when site.Offset = 1 -> t | t -> t
                let owner = nonNull c.Method.DeclaringType
                let label = if owner.IsInterface then $"{displayType owner} — {c.Method}" else string c.Method
                { ClrSignature = label; ScriptType = signature })
            |> List.sortBy (fun c -> c.ClrSignature, Types.typeToString c.ScriptType)
        let rejected =
            match issue with
            | Ambiguous | IncompleteApplication _ -> []
            | ArgumentMismatch(_,_,[]) -> site.Rejections
            | _ -> site.Rejections |> List.filter (fun r -> choices |> List.exists (fun c -> c.Arity - site.Offset = r.InputCount))
        report span site.Display issue candidates rejected

    let private mismatch site span choices index actual =
        let expected = choices |> List.choose (fun c -> arguments c.Signature |> List.tryItem index) |> List.distinct
        diagnose site span choices (ArgumentMismatch(index + 1 - site.Offset, actual, expected))

    let private noMatch types site span choices inferred =
        let rec check index remaining = function
            | [] -> diagnose site span choices (NoMatch inferred)
            | actual::tail ->
                let compatible = remaining |> List.filter (fun c ->
                    arguments c.Signature |> List.tryItem index |> Option.exists (fun t -> matches actual t || canWiden types actual t))
                match compatible,site.Arguments.TryGetValue index with
                | [],(true,(argSpan,_)) when index >= site.Offset -> mismatch site argSpan remaining index actual
                | [],_ -> diagnose site span choices (NoMatch inferred)
                | _ -> check (index+1) compatible tail
        check 0 choices (arguments inferred)

    let private observeCall (sites: Collections.Generic.Dictionary<string,Site>) root index observation =
        match root with
        | EVar(name,_) when sites.ContainsKey name ->
            let site = sites[name]
            match observation with
            | Argument(expr,actual,rejected) when index >= site.Offset ->
                let span = Ast.spanOfExpr expr
                site.Arguments[index] <- span,actual
                if rejected then mismatch site span site.Choices index actual
            | FunctionMember span ->
                let remaining = site.Choices |> List.filter (fun c -> c.Arity > index)
                if not remaining.IsEmpty then
                    let missing = remaining |> List.map (fun c ->
                        inputParameters c |> List.filter (fun p -> not p.IsOptional)
                        |> List.skip (max 0 (index-site.Offset))
                        |> List.map (fun p -> { Name = defaultArg (Option.ofObj p.Name) $"arg{p.Position+1}"; ClrType = string p.ParameterType; Optional = p.IsOptional }))
                    diagnose site span remaining (IncompleteApplication (List.distinct missing))
            | _ -> ()
        | _ -> ()

    let private isAvailable (libraries: NuGetLibraries) (assembly: Assembly) =
        List.contains assembly framework.Value ||
        (not libraries.Paths.IsEmpty && not assembly.IsDynamic && libraries.Paths.Contains assembly.Location)

    let private prepare (libraries: NuGetLibraries) forInference (registration: ExtensionRegistration) prelude parse =
        let uses = ResizeArray<_>()
        let partial = Collections.Generic.HashSet<string>()
        let cache = Collections.Generic.Dictionary<System.Type * bool * string * bool, Candidate list * Rejection list>()
        let sites = Collections.Generic.Dictionary<string,Site>()
        let types = Collections.Generic.Dictionary<string,System.Type>()
        let available = isAvailable libraries
        let lookupLibraryType span (name: string) =
            let ns = name.Substring(0,name.LastIndexOf('.'))
            match libraries.Namespaces.Value.TryFind ns |> Option.bind (Map.tryFind name) with
            | None -> None
            | Some [t] -> Some t
            | Some ts ->
                let owners = ts |> List.map (fun t -> nonNull (t.Assembly.GetName().Name)) |> String.concat ", "
                fail span $"Ambiguous NuGet type '{name}' in assemblies {owners}."
        let register span native =
            let name = nativeName native
            match types.TryGetValue name with
            | true,existing when existing <> native ->
                fail span $"Conflicting CLR type identities for '{native.FullName}'."
            | _ -> types[name] <- native
            name
        let addMember qualified declaring instance memberName updating args span =
            let key = declaring, instance, memberName, updating
            let choices,rejected =
                match cache.TryGetValue key with
                | true, found -> found
                | _ ->
                    let found = discover available (register span) span declaring instance memberName updating
                    cache.Add(key, found)
                    found
            let name = $"#dotnet{uses.Count}.{displayType declaring}.{memberName}"
            let offset = if instance then 1 else 0
            let supplied = List.length args
            let attempts = choices |> List.map (fun c ->
                match c.Signature with
                | TFun(receiver,TFun(TUnit,result)) when qualified && args.IsEmpty ->
                    // The explicit receiver is already an argument. Keep the
                    // unit slot on the actual CLR binding, as for value.M().
                    Ok { c with Signature = TFun(receiver,result); Arity = 1
                                Plan = Some(c,[Supplied 0; Constant(EUnit span)]) }
                | _ -> adapt span offset args c)
            let choices = attempts |> List.choose (function Ok c -> Some c | _ -> None) |> rankCandidates
            if choices.IsEmpty then
                let at,reason = attempts |> List.pick (function Error e -> Some e | _ -> None)
                fail at $"{memberDisplay declaring memberName}: {reason}"
            let exact = choices |> List.filter (fun c -> c.Arity = supplied + offset)
            if supplied > 0 && exact.IsEmpty then partial.Add(name) |> ignore
            let selected = if exact.IsEmpty then choices else exact
            // A literal callback distinguishes string/delegate overloads and
            // indexed LINQ variants before inferring members in its body.
            let rec lambdaArity = function
                | EParen(e,_) | ENamedArgument(_,e,_) -> lambdaArity e
                | ELambda(_,body,_) -> 1 + lambdaArity body
                | _ -> 0
            let selected =
                args |> List.indexed |> List.fold (fun remaining (i,arg) ->
                    let count = lambdaArity arg
                    if count = 0 then remaining
                    else
                        let matching = remaining |> List.filter (fun c ->
                            arguments c.Signature |> List.tryItem (i+offset)
                            |> Option.exists (fun t -> (arguments t).Length = count))
                        if matching.IsEmpty then remaining else matching) selected
            sites[name] <- { Display = memberDisplay declaring memberName; Location = span; Offset = (if qualified then 0 else offset); Choices = selected
                             Rejections = rejected; Arguments = Collections.Generic.Dictionary() }
            uses.Add(name, span)
            EVar(name,span), selected
        let add = addMember false
        // Namespace imports are file-local, including when a file is inlined
        // into another module. Source-only scripts use None as their file key.
        let systemImports = Collections.Generic.HashSet<string option>()
        let resolver library : IncludeResolver.DotNetResolver =
            let lookup span = if library then lookupLibraryType span else lookupFrameworkType
            let typeCache = Collections.Generic.Dictionary<string,System.Type option>()
            let findType span name =
                match typeCache.TryGetValue name with
                | true,t -> t
                | _ ->
                    let t = lookup span name |> Option.filter (fun t -> not t.ContainsGenericParameters)
                    typeCache.Add(name,t)
                    t
            let closeType = closeType types lookup
            let memberExpression (declaring: System.Type) memberName supplied span =
                if declaring.IsInterface && objectType available declaring && memberName <> ".ctor" &&
                   declaring.GetMember(memberName, BindingFlags.Public ||| BindingFlags.Static).Length = 0 then
                    // Interface-qualified calls take the receiver explicitly.
                    // Ordinary imported argument widening checks its type.
                    match supplied with
                    | receiver::_ when CallArguments.label receiver |> Option.isSome ->
                        fail span "Supply the interface receiver positionally."
                    | _ ->
                        let args = match supplied with [] -> [] | _::rest -> rest
                        addMember true declaring true memberName false args span |> fst
                else
                    let fn, choices = add declaring false memberName false supplied span
                    if accessor choices.Head.Method "get_" then EApply(fn,EUnit span,span) else fn
            { Import = fun ns span ->
                if registration.Permissions &&& HostPermissions.Native <> HostPermissions.Native then
                    fail span "Direct .NET imports require Native permission."
                if library then
                    if not (libraries.Namespaces.Value.ContainsKey ns) then
                        fail span $"Unknown NuGet namespace '{ns}'. Declare its package with mode = 'library' in fscript.toml."
                elif ns <> "System" && not (ns.StartsWith("System.", StringComparison.Ordinal)) then
                    fail span $"Unsupported .NET namespace '{ns}'. Only System namespaces are available."
                elif ns = "System" then systemImports.Add span.Start.File |> ignore
              TypeName = fun ns typ span ->
                let name = ns + "." + typ
                match findType span name with
                | Some t when enumType available t || objectType available t -> register span t
                | Some t -> report span name (UnsupportedType (unsupported available t)) [] []
                | None -> unknownType (lookup span) span name
              EnumLiteral = fun ns typ field span ->
                match findType span (ns + "." + typ) with
                | Some t when enumType available t ->
                    match t.GetField(field,BindingFlags.Static ||| BindingFlags.Public) |> Option.ofObj with
                    | Some f when f.IsLiteral ->
                        register span t |> ignore
                        Some(LEnum(enumValue t (f.GetRawConstantValue() |> nonNull)))
                    | _ -> fail span $"Unknown enum constant '{typ}.{field}'."
                | _ -> None
              GenericType = fun ns typ arguments span ->
                let t = closeType ns typ arguments span
                if not (objectType available t) then report span (displayType t) (UnsupportedType (unsupported available t)) [] []
                register span t
              GenericMember = fun ns typ arguments memberName supplied span ->
                let t = closeType ns typ arguments span
                if not (objectType available t || (memberName = ".ctor" && dictionaryShape true t)) then
                    report span (displayType t) (UnsupportedType (unsupported available t)) [] []
                memberExpression t memberName supplied span
              Member = fun ns typ memberName supplied span ->
                let typeName = ns + "." + typ
                let declaring = findType span typeName |> Option.defaultWith (fun () -> unknownType (lookup span) span typeName)
                memberExpression declaring memberName supplied span }
        let program = CallArguments.lower (prelude @ parse (resolver false,Some(resolver true)))
        let probeFor name choices = provisional (flexible types sites[name].Offset) name choices
        let extend functions =
            { registration with Functions = functions @ registration.Functions
                                Types = (types.Keys |> Seq.map descriptor |> List.ofSeq) @ registration.Types }
        let primitive receiver expr =
            match expr with
            | EFieldGet(_,_,span) when systemImports.Contains span.Start.File ->
                let scalar = match receiver with TIntegerLiteral _ -> TInt | t -> t
                primitiveReceivers |> List.tryFind (fun (t,_) -> t = scalar)
            | _ -> None
        let receiverHint receiver expr =
            primitive receiver expr |> Option.map (fun (t,_) -> TRName(Types.typeToString t))
        let memberCall receiver expr supplied =
            let owner =
                match receiver with
                | TNamed name | THostManaged(name,_) when types.ContainsKey name -> Some types[name]
                | _ -> primitive receiver expr |> Option.map snd
            match owner with
            | Some declaring ->
                match expr with
                | EFieldGet(target,field,span) when declaring.IsEnum ->
                    let name = nativeName declaring
                    match FlagOperation.TryParse field with
                    | Some op when Types.isFlagsName name ->
                        let fn = TypeInfer.FlagExtension(target,name,op)
                        let result = if op = Has then TBool else TNamed name
                        Some(fn,Forall([],TFun(TNamed name,result)))
                    | _ -> fail span $"Unknown enum member '{field}'. Only [Flags] enums support combine, remove, toggle and has."
                | ERecordUpdate(_,_,span) when declaring.IsEnum -> fail span "Enums have no writable properties."
                | EFieldGet(target,field,span) ->
                    let fn, choices = add declaring true field false supplied span
                    let (Forall(vars,signature)) = (provisional (flexible types 1) "" choices).Scheme
                    match signature with
                    | TFun(_,result) -> Some(TypeInfer.MemberExpression(EApply(fn,target,span)),Forall(vars,result))
                    | _ -> fail span "Missing .NET receiver."
                | EIndexGet(target,key,span) ->
                    let fn, choices = add declaring true indexer false [key] span
                    let (Forall(vars,signature)) = (provisional (flexible types 1) "" choices).Scheme
                    match signature with
                    | TFun(_,TFun(_,result)) ->
                        let call = EApply(EApply(fn,target,span),key,span)
                        Some(TypeInfer.MemberExpression call,Forall(vars,result))
                    | _ -> fail span "Invalid .NET indexer."
                | ERecordUpdate(target,updates,span) ->
                    let update current (field,value) =
                        let fn,_ = add declaring true field true [value] (Ast.spanOfExpr value)
                        EApply(EApply(fn,current,span),value,span)
                    Some(TypeInfer.MemberExpression(List.fold update target updates),Forall([],receiver))
                | _ -> None
            | _ -> None
        let specialize site =
            specializeInputs types site.Offset site.Arguments.ContainsKey
        let applicable site typ c =
            let projected =
                if c.Method.IsGenericMethodDefinition then closeGeneric available (register site.Location) types typ c
                else Ok c
            match projected with
            | Error reason -> Error reason
            | Ok candidate when candidate.Method.IsGenericMethodDefinition -> Ok(Some(candidate,candidate))
            | Ok candidate ->
                let bound = specialize site typ candidate
                Ok(if matches typ bound.Signature then Some(candidate,bound) else None)
        let rec prepareMembers program =
            // A member selection on a partially applied alias identifies the
            // end of the call even when overloads have different arities.
            let mutable changed = false
            let observe root index observation =
                match root,observation with
                | EVar(name,_),UnresolvedMember when sites.ContainsKey name ->
                    let site = sites[name]
                    // A receiver such as (Math.Abs n) needs its result type
                    // before member discovery can lower the following call.
                    let observed = List.init index (fun i ->
                        match site.Arguments.TryGetValue i with
                        | true,(_,actual) -> actual
                        | _ -> TVar 0)
                    let inferred = withInputs (TVar 0) observed
                    let exact = site.Choices |> List.choose (fun c ->
                        if c.Arity <> index then None
                        else applicable site inferred c |> Result.defaultValue None |> Option.map fst)
                    if not exact.IsEmpty && (exact.Length < site.Choices.Length ||
                            List.exists2 (fun before after -> before.Method <> after.Method) site.Choices exact) then
                        sites[name] <- { site with Choices = exact }
                        changed <- true
                | _ -> observeCall sites root index observation
            let probe = uses |> Seq.map (fun (name,_) -> probeFor name sites[name].Choices) |> List.ofSeq |> extend
            let lowered, again = TypeInfer.prepareMemberCallsWithReceiverHints (forInference probe) program memberCall (Some observe) receiverHint
            if again || changed then prepareMembers lowered else lowered
        let discoverMembers =
            types.Count > 0 || systemImports.Count > 0 ||
            (sites.Values |> Seq.exists (fun site -> site.Choices |> List.exists (fun c -> not c.Shapes.IsEmpty)))
        let program = if discoverMembers then prepareMembers program else program
        let infer pending =
            let probe = pending |> List.map (fun (name,_,choices) -> probeFor name choices) |> extend
            let _,_,expressions =
                TypeInfer.inferProgramWithRegistrationAndTypesObserved (forInference probe) program (Some(observeCall sites))
            expressions
        let rec resolve first pending =
            let needsEvidence (name,_,choices) =
                match choices with
                | [c] when not c.Method.IsGenericMethodDefinition -> arguments c.Signature |> List.indexed |> List.exists (fun (i,t) -> flexible types sites[name].Offset i t)
                | _ -> true
            if not (List.exists needsEvidence pending) then
                // Programs without member lookup skip discovery. Property updates only
                // become applications after discovery lowers the setters.
                if first && not pending.IsEmpty &&
                   (not discoverMembers || pending |> List.exists (fun (n,_,cs) -> n.EndsWith("." + indexer,StringComparison.Ordinal) || accessor cs.Head.Method "set_")) then
                    infer pending |> ignore
                pending |> List.map (fun (name,span,choices) -> name,span,List.head choices)
            else
                let expressions = infer pending
                let observed =
                    expressions |> List.choose (fun e ->
                        match e.Expr with EVar(name,_) -> Some(name, e.Type) | _ -> None) |> Map.ofList
                // Generalization of a partial application may leave its last
                // inputs open at the original reference. Use the actual call
                // evidence for those slots, never an expected return type.
                let evidence name =
                    let site = sites[name]
                    let generic = site.Choices |> List.exists (fun c -> c.Method.IsGenericMethodDefinition)
                    let rec fill index typ =
                        match typ with
                        | TFun(input,rest) ->
                            let actual =
                                match input,site.Arguments.TryGetValue index with
                                | TVar _,(true,(_,((TNamed _ | TOption(TNamed _)) as t))) -> t
                                | _,(true,(_,t)) when generic && not (Types.ftvType input).IsEmpty && (Types.ftvType t).IsEmpty -> t
                                | _ -> input
                            TFun(actual,fill (index+1) rest)
                        | _ -> typ
                    observed |> Map.tryFind name |> Option.defaultValue (TVar 0) |> fill 0
                let mutable changed = false
                let narrowed = pending |> List.map (fun (name,span,choices) ->
                    let typ = evidence name
                    let mutable rejection = None
                    let compatible = choices |> List.choose (fun c ->
                        match applicable sites[name] typ c with
                        | Error reason -> rejection <- Some reason; None
                        | Ok None -> None
                        | Ok(Some(candidate,bound)) ->
                            if c.Method.IsGenericMethodDefinition && not candidate.Method.IsGenericMethodDefinition then changed <- true
                            Some(candidate,arguments bound.Signature))
                    let remaining = compatible |> List.choose (fun (c,inputs) ->
                        let dominated = compatible |> List.exists (fun (other,otherInputs) ->
                            (not other.InterfaceFallback || c.InterfaceFallback) && inputs = otherInputs && moreSpecific types (arguments other.Signature) (arguments c.Signature))
                        if dominated then None else Some c)
                    if remaining.IsEmpty then
                        match rejection with
                        | Some reason -> diagnose sites[name] span choices (GenericInference reason)
                        | None -> noMatch types sites[name] span choices typ
                    if remaining.Length < choices.Length then changed <- true
                    name,span,remaining)
                // Default unconstrained arguments (e.g. empty lists) to ordinary
                // values only after all available type evidence has propagated.
                let defaults = narrowed |> List.map (fun (name,span,choices) ->
                    // A still-open template cannot displace an applicable closed
                    // overload once all available evidence has propagated.
                    let closed = choices |> List.filter (fun c -> not c.Method.IsGenericMethodDefinition)
                    let choices = if closed.IsEmpty then choices else closed
                    let concrete = choices |> List.filter (fun c -> not c.InterfaceFallback)
                    let choices = if concrete.IsEmpty then choices else concrete
                    let ranked = choices |> List.groupBy (fun c -> arguments c.Signature) |> List.collect (snd >> bestRanks)
                    let preferred = ranked |> List.groupBy _.Method |> List.collect (fun (_,group) ->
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
                if changed then resolve false narrowed
                elif List.exists2 (fun (_,_,a) (_,_,b) -> List.length a <> List.length b) narrowed defaults then resolve false defaults
                else
                    for name,span,cs in narrowed do
                        if cs |> List.exists (fun c -> c.Method.IsGenericMethodDefinition) then
                            diagnose sites[name] span cs (GenericInference "Cannot infer all type arguments. Add a concrete argument or result type annotation.")
                    match narrowed |> List.tryFind (fun (_,_,xs) -> xs.Length > 1) with
                    | Some(name,span,choices) -> diagnose sites[name] span choices Ambiguous
                    | None -> narrowed |> List.map (fun (name,span,cs) -> name,span,specialize sites[name] (evidence name) cs.Head)
        let bindings = ResizeArray<Binding>()
        let wrappers = Collections.Generic.Dictionary<string,Expr>()
        let zero span (t: System.Type) =
            let name = $"#default{bindings.Count}.{t.FullName}"
            let ctor,_ = discover available (register span) span t false ".ctor" false
            let factory = ctor |> List.find (fun c -> c.Method.DeclaringType = typeof<Activator>)
            bindings.Add(bind name span factory)
            EApply(EVar(name,span),EUnit span,span)
        let pending = uses |> Seq.map (fun (name,span) -> name,span,sites[name].Choices) |> List.ofSeq
        for name,span,c in resolve true pending do
            match c.Return with
            | TTask _ when not (HostInterop.allows registration.Permissions HostPermissions.Threading) ->
                fail span "Asynchronous .NET imports require Threading permission in addition to Native."
            | _ -> ()
            match c.Plan with
            | None -> bindings.Add(bind name span c)
            | Some(original,slots) ->
                bindings.Add(bind name span original)
                let parameters = arguments c.Signature |> List.mapi (fun i typ ->
                    { Name = $"#arg{i}"; Default = None; Span = span
                      Annotation = if typ = TUnit then Some(TRName "unit") else None })
                let input = function
                    | Supplied i -> EVar(parameters[i].Name,span)
                    | Constant v -> v
                    | ZeroStruct t -> zero span t
                let body = List.fold (fun fn slot -> EApply(fn,input slot,span)) (EVar(name,span)) slots
                wrappers[name] <- List.foldBack (fun p e -> ELambda(p,e,span)) parameters body
        let program =
            if wrappers.Count = 0 then program
            else
                let rec rewrite expr =
                    match expr with
                    | EVar(n,_) when wrappers.ContainsKey n -> wrappers[n]
                    | EApply(fn,ENamedArgument(_,v,_),s) ->
                        let rec root = function EApply(f,_,_) | EParen(f,_) -> root f | EVar(n,_) -> wrappers.ContainsKey n | _ -> false
                        if root fn then EApply(rewrite fn,rewrite v,s)
                        else fail s "Named arguments require a known function declaration"
                    | _ -> CallArguments.mapExpressionChildren (fun _ -> id) rewrite expr
                program |> List.map (CallArguments.mapProgram rewrite)
        let bindings = List.ofSeq bindings
        { Program = program; Bindings = bindings
          NativeTypes = types |> Seq.map (fun pair -> pair.Key, pair.Value) |> List.ofSeq
          Registration = extend (bindings |> List.map _.Function) }

    let private noLibraries = NuGetLibraries.Create([],Set.empty)

    let prepareFileWithLibraries libraries forInference registration prelude root entry =
        prepare libraries forInference registration prelude (fun resolver -> IncludeResolver.parseFileWithClr resolver root entry)

    let prepareFileWithInference forInference registration prelude root entry =
        prepareFileWithLibraries noLibraries forInference registration prelude root entry

    let prepareFile registration prelude root entry =
        prepareFileWithInference id registration prelude root entry

    let prepareSourceWithLibraries libraries registration prelude source =
        let program = Parser.parseProgram source
        prepare libraries id registration prelude (fun resolver -> IncludeResolver.resolveClrImports resolver program)

    let prepareSource registration prelude source =
        prepareSourceWithLibraries noLibraries registration prelude source

    /// The caller supplies file access. In-memory documents without a root
    /// retain source-only import semantics. No imported member is invoked.
    let prepareDocument libraries registration prelude root entry source resolveSource =
        let mutable labels = Map.empty
        let mutable prefixes = Map.empty
        let parse resolver =
            match root with
            | Some directory ->
                let program, fields, aliases =
                    IncludeResolver.parseDocumentWithClr resolver directory entry source resolveSource
                labels <- fields
                prefixes <- aliases
                program
            | None ->
                let program, fields = Parser.parseProgramWithRecordFieldLabels (Some entry) source
                labels <- fields
                IncludeResolver.resolveClrImports resolver program
        let result = prepare (defaultArg libraries noLibraries) id registration prelude parse
        { result with Program = List.skip prelude.Length result.Program }, labels, prefixes

    type MemberDescription =
        { Name: string
          Signature: FScript.Language.Type
          Parameters: (string * bool) list
          Property: bool
          Method: MethodBase option }

    let private frameworkNamespaces = lazy (
        framework.Value |> Seq.collect _.GetExportedTypes()
        |> Seq.filter (fun t -> not t.IsNested && not (isNull t.Namespace) &&
                                (t.Namespace = "System" || t.Namespace.StartsWith("System.", StringComparison.Ordinal)))
        |> Seq.groupBy (fun t -> nonNull t.Namespace)
        |> Seq.map (fun (ns,ts) -> ns, ts |> List.ofSeq |> List.groupBy (fun t -> nonNull t.FullName) |> Map.ofList)
        |> Map.ofSeq)

    /// One catalog per loaded environment. Project signatures through discover
    /// so the editor never offers a rejected CLR overload or runs a getter.
    type EditorCatalog(libraries: NuGetLibraries option) =
        let libraries = defaultArg libraries noLibraries
        let available = isAvailable libraries
        let index library = if library then libraries.Namespaces.Value else frameworkNamespaces.Value
        let types library ns = (index library).TryFind ns |> Option.defaultValue Map.empty
        let cache = Collections.Concurrent.ConcurrentDictionary<System.Type * bool, MemberDescription list>()
        let visibleTypes = Collections.Concurrent.ConcurrentDictionary<bool * string,string list>()
        let describe (t: System.Type) instance =
            let pos = Span.posInFile "<metadata>" 1 1
            let span = Span.mk pos pos
            let projectMember name =
                try
                    let choices,_ = discover available nativeName span t instance name false
                    choices |> List.map (fun c ->
                        let property = name <> indexer && accessor c.Method "get_"
                        let signature =
                            match c.Signature with
                            | TFun(_,result) when instance || property -> result
                            | other -> other
                        { Name = if name = ".ctor" then t.Name.Split('`')[0] else name
                          Property = property
                          Signature = signature
                          Parameters = inputParameters c |> List.mapi (fun i p ->
                              defaultArg (Option.ofObj p.Name) $"arg{i+1}", p.IsOptional)
                          Method = Some (spanTarget c.Method) })
                with TypeException _ | :? System.IO.FileNotFoundException | :? TypeLoadException -> []
            if enumType available t then
                let typ = TNamed(nativeName t)
                if instance then
                    [ if Types.isFlagsName (nativeName t) then
                        for name in ["combine";"remove";"toggle";"has"] do
                            yield { Name = name; Property = false; Parameters = ["flags",false]; Method = None
                                    Signature = TFun(typ, if name = "has" then TBool else typ) } ]
                else
                    [ for name in Enum.GetNames t ->
                        { Name = name; Property = true; Parameters = []; Method = None; Signature = typ } ]
            else
                let flags = BindingFlags.Public ||| (if instance then BindingFlags.Instance else BindingFlags.Static ||| BindingFlags.DeclaredOnly)
                let owners = t :: List.ofArray(interfaces available t instance)
                [ if not instance && not t.IsAbstract && (objectType available t || dictionaryShape true t) then yield ".ctor"
                  for owner in owners do
                      for p in owner.GetProperties flags do
                          if p.GetGetMethod() <> null then
                              if p.GetIndexParameters().Length = 0 then yield p.Name
                              elif instance then yield indexer
                      for m in owner.GetMethods flags do
                          if not m.IsSpecialName then yield m.Name ]
                |> List.distinct |> List.collect projectMember
                |> List.distinctBy (fun m ->
                    let contract = m.Method |> Option.bind (fun methodInfo -> Option.ofObj methodInfo.DeclaringType) |> Option.filter _.IsInterface
                    m.Name,m.Parameters,m.Signature,contract)
        let members instance t =
            cache.GetOrAdd((t,instance),fun _ ->
                // A missing optional dependency can leave an otherwise usable
                // namespace only partially reflectable.
                try describe t instance
                with :? System.IO.FileNotFoundException | :? System.IO.FileLoadException | :? TypeLoadException -> [])
        let listTypes library ns =
            types library ns |> Map.toList |> List.choose (function
                | _,[t] when t.IsGenericTypeDefinition && not t.IsNested &&
                             (t = dictionary || objectSurface available t) ->
                    Some(t.Name.Split('`')[0])
                | _,[t] when not t.IsNested && not t.ContainsGenericParameters &&
                             (objectType available t || enumType available t || not (members false t).IsEmpty) -> Some t.Name
                | _ -> None) |> List.distinct
        member _.Namespaces library = index library |> Map.toList |> List.map fst
        member _.Types library ns =
            visibleTypes.GetOrAdd((library,ns),fun _ -> listTypes library ns)
        member private _.QualifiedMembers (t: System.Type) =
            let statics = members false t
            if not (t.IsInterface && objectType available t) then statics else
            let names = statics |> List.map _.Name |> Set.ofList
            let qualified =
                members true t |> List.choose (fun m ->
                    if m.Name = indexer || names.Contains m.Name then None else
                    let result = match m.Signature with TFun(TUnit,r) when not m.Property -> r | s -> s
                    Some { m with Property = false; Parameters = ("receiver",false)::m.Parameters
                                  Signature = TFun(TNamed(nativeName t),result) })
            statics @ qualified
        member this.Static library ns name =
            match (types library ns).TryFind (ns + "." + name) with
            | Some [t] when not t.IsNested && not t.ContainsGenericParameters -> this.QualifiedMembers t
            | _ -> []
        /// Parse a type expression in the file's alias scope. No constructors
        /// or members run while completing a partial call in the editor.
        member this.ClosedStatic (aliases: (string * bool * string) list) source =
            let known = Collections.Generic.Dictionary<string,System.Type>()
            let resolve span name =
                match (name:string).Split('.') with
                | [|alias;typ|] ->
                    let _,library,ns = aliases |> List.tryFind (fun (n,_,_) -> n = alias)
                                       |> Option.defaultWith (fun () -> fail span "Unknown alias.")
                    let lookup _ key =
                        match (types library ns).TryFind key with Some [t] -> Some t | _ -> None
                    ns,typ,lookup
                | _ -> fail span "Expected a qualified CLR name."
            let rec argument span = function
                | TRPostfix(t,suffix) -> TRPostfix(argument span t,suffix)
                | TRMap(k,v) -> TRMap(argument span k,argument span v)
                | TRName name when name.Contains('.') ->
                    let ns,typ,lookup = resolve span name
                    lookup span (ns+"."+typ) |> Option.map (register span) |> Option.defaultWith (fun () -> fail span "Unknown type.")
                | TRApplied(name,args) ->
                    let ns,typ,lookup = resolve span name
                    closeType known lookup ns typ (List.map (argument span) args) span |> register span
                | t -> t
            and register span t =
                if not (objectType available t || enumType available t) then fail span "Unsupported type argument."
                let key = nativeName t
                known[key] <- t
                TRName key
            try
                match FScript.parse source with
                | [SExpr(ETypeApply(EFieldGet(EVar(alias,_),name,_),args,span))] ->
                    let ns,typ,lookup = resolve span (alias+"."+name)
                    let t = closeType known lookup ns typ (List.map (argument span) args) span
                    if objectType available t || dictionaryShape true t then this.QualifiedMembers t else []
                | _ -> []
            with ParseException _ | TypeException _ | :? TypeLoadException | :? System.IO.FileNotFoundException -> []
        member private _.Receiver systemImported (nativeTypes: (string * System.Type) list) receiver =
            match receiver with
            | TNamed n | THostManaged(n,_) -> nativeTypes |> List.tryPick (fun (key,t) -> if key = n && available t.Assembly then Some t else None)
            | t when systemImported -> primitiveReceivers |> List.tryPick (fun (key,v) -> if key = t then Some v else None)
            | _ -> None
            |> Option.map (members true) |> Option.defaultValue []

        member this.Instance systemImported nativeTypes receiver =
            this.Receiver systemImported nativeTypes receiver |> List.filter (fun m -> m.Name <> indexer)

        member this.Indexers nativeTypes receiver =
            this.Receiver false nativeTypes receiver |> List.filter (fun m -> m.Name = indexer)

    let internal prepareInteractive libraries registration program =
        prepare libraries id registration [] (fun resolver -> IncludeResolver.resolveClrImports resolver program)
