namespace FScript.Runtime

open System
open System.Reflection
open System.Linq.Expressions

/// Resolve a strictly paired overload after ordinary CLR overload resolution.
/// Keep the original argument conversions. Only the last call sees a span.
module internal SpanOverloads =
    let private spanDefinition = typeof<obj>.Assembly.GetType("System.ReadOnlySpan`1")
    let private isSpan (t: Type) =
        t.IsGenericType && t.GetGenericTypeDefinition() = spanDefinition

    // Compare open signatures, too. Closing T over int must not turn a
    // different overload taking int[] instead of T[] into a match.
    let rec private sameType (a: Type) (b: Type) =
        a = b ||
        (a.IsGenericParameter && b.IsGenericParameter &&
         not (isNull a.DeclaringMethod) && not (isNull b.DeclaringMethod) &&
         a.GenericParameterPosition = b.GenericParameterPosition) ||
        (a.IsGenericType && b.IsGenericType && a.GetGenericTypeDefinition() = b.GetGenericTypeDefinition() &&
         Array.forall2 sameType a.GenericTypeArguments b.GenericTypeArguments) ||
        (a.HasElementType && b.HasElementType && a.IsByRef = b.IsByRef && a.IsPointer = b.IsPointer &&
         a.IsSZArray = b.IsSZArray && (not a.IsArray || a.GetArrayRank() = b.GetArrayRank()) &&
         sameType (nonNull (a.GetElementType())) (nonNull (b.GetElementType())))

    let private sameConstraints (a: Type) (b: Type) =
        let left,right = a.GetGenericParameterConstraints(),b.GetGenericParameterConstraints()
        a.GenericParameterAttributes = b.GenericParameterAttributes &&
        left.Length = right.Length && Array.forall2 sameType left right &&
        Seq.toList (a.CustomAttributes |> Seq.map string) = Seq.toList (b.CustomAttributes |> Seq.map string)

    let private parameterArray (p: ParameterInfo) =
        p.CustomAttributes |> Seq.exists (fun a ->
            a.AttributeType.FullName = "System.ParamArrayAttribute" ||
            a.AttributeType.FullName = "System.Runtime.CompilerServices.ParamCollectionAttribute")

    let private parametersMatch nullableMatch (a: ParameterInfo) (b: ParameterInfo) =
        let source,target = a.ParameterType,b.ParameterType
        (a.Position < 0 || a.Name = b.Name) && a.Attributes = b.Attributes &&
        a.HasDefaultValue = b.HasDefaultValue &&
        parameterArray a = parameterArray b &&
        (not a.HasDefaultValue || Object.Equals(a.RawDefaultValue,b.RawDefaultValue)) &&
        a.GetRequiredCustomModifiers() = b.GetRequiredCustomModifiers() &&
        a.GetOptionalCustomModifiers() = b.GetOptionalCustomModifiers() &&
        (if isSpan target then
             not a.IsOptional &&
             (if source = typeof<string> then target.GenericTypeArguments[0] = typeof<char>
              else source.IsSZArray && sameType (nonNull (source.GetElementType())) target.GenericTypeArguments[0])
         else sameType source target) &&
        nullableMatch a b (isSpan target)

    let private safeTarget (m: MethodBase) =
        let hasAttribute name (attributes: seq<CustomAttributeData>) =
            attributes |> Seq.exists (fun a -> a.AttributeType.FullName = name)
        let owner = nonNull m.DeclaringType
        let isReadonly = hasAttribute "System.Runtime.CompilerServices.IsReadOnlyAttribute"
        not (m.IsStatic && m.IsAbstract) &&
        (m.IsStatic || m.IsConstructor || not owner.IsValueType || isReadonly owner.CustomAttributes || isReadonly m.CustomAttributes) &&
        not (hasAttribute "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute" m.CustomAttributes ||
             hasAttribute "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute" m.CustomAttributes)

    let private definition (m: MethodBase) =
        if m.IsGenericMethod then (m :?> MethodInfo).GetGenericMethodDefinition() :> MethodBase else m

    let select nullableMatch (original: MethodBase) =
        let args = original.GetParameters()
        if (original.IsSpecialName && not original.IsConstructor) ||
           not (args |> Array.exists (fun p -> p.ParameterType.IsSZArray || p.ParameterType = typeof<string>)) then original
        else
            let owner = nonNull original.DeclaringType
            let flags = BindingFlags.Public ||| BindingFlags.DeclaredOnly |||
                        (if original.IsStatic then BindingFlags.Static else BindingFlags.Instance)
            let source = definition original
            let inputs = source.GetParameters()
            let matches (candidate: MethodBase) =
                let parameters = candidate.GetParameters()
                candidate.CallingConvention = source.CallingConvention &&
                parameters.Length = inputs.Length && Array.exists (fun (p: ParameterInfo) -> isSpan p.ParameterType) parameters &&
                safeTarget candidate &&
                (match source,candidate with
                 | (:? MethodInfo as a), (:? MethodInfo as b) ->
                     let ga,gb = a.GetGenericArguments(),b.GetGenericArguments()
                     ga.Length = gb.Length && Array.forall2 sameConstraints ga gb &&
                     parametersMatch nullableMatch a.ReturnParameter b.ReturnParameter
                 | (:? ConstructorInfo), (:? ConstructorInfo) -> true
                 | _ -> false) &&
                Array.forall2 (parametersMatch nullableMatch) inputs parameters
            let candidates =
                owner.GetMember(original.Name,flags)
                |> Array.choose (function :? MethodBase as method when matches method -> Some method | _ -> None)
            match candidates with
            | [|m|] when original.IsGenericMethod && not original.IsGenericMethodDefinition ->
                (m :?> MethodInfo).MakeGenericMethod(original.GetGenericArguments()) :> MethodBase
            | [|m|] -> m
            | _ -> original

    // MethodBase.Invoke cannot box a byref-like value. Generate a typed call
    // with spans confined to the call site and copy pure out slots back.
    let private buildAdapter (original: MethodBase) (target: MethodBase) =
        let receiver = Expression.Parameter(typeof<obj>,"receiver")
        let values = Expression.Parameter(typeof<obj[]>,"values")
        let locals = ResizeArray<ParameterExpression>()
        let outputs = ResizeArray<Expression>()
        let source = original.GetParameters()
        let arguments = target.GetParameters() |> Array.mapi (fun i p ->
            let slot = Expression.ArrayAccess(values,Expression.Constant(i))
            let t = p.ParameterType
            if t.IsByRef then
                let temp = Expression.Variable(nonNull (t.GetElementType()))
                locals.Add(temp)
                outputs.Add(Expression.Assign(slot,Expression.Convert(temp,typeof<obj>)))
                temp :> Expression
            else
                let input = source[i].ParameterType
                let value = Expression.Convert(slot,input)
                if not (isSpan t) then value :> Expression
                elif input = typeof<string> then
                    let asSpan = typeof<MemoryExtensions>.GetMethod("AsSpan",[|typeof<string>|]) |> nonNull
                    Expression.Call(asSpan,value) :> Expression
                else Expression.New(nonNull (t.GetConstructor([|input|])),value) :> Expression)
        let call =
            match target with
            | :? ConstructorInfo as ctor -> Expression.New(ctor,arguments) :> Expression
            | :? MethodInfo as method ->
                let instance = if method.IsStatic then null else Expression.Convert(receiver,nonNull method.DeclaringType)
                Expression.Call(instance,method,arguments) :> Expression
            | _ -> invalidOp "Expected a constructor or method."
        let result = Expression.Variable(typeof<obj>)
        locals.Add(result)
        let invoke =
            if call.Type = typeof<Void> then call
            else Expression.Assign(result,Expression.Convert(call,typeof<obj>)) :> Expression
        let body = Expression.Block(locals,seq { yield invoke; yield! outputs; yield result :> Expression })
        Expression.Lambda<Func<obj | null,(obj | null)[],obj | null>>(body,receiver,values).Compile()

    // The delegate references the target assembly. A weak key lets restored
    // package contexts unload when the last script binding goes away.
    let private adapters =
        Runtime.CompilerServices.ConditionalWeakTable<MethodBase,Lazy<Func<obj | null,(obj | null)[],obj | null>>>()

    let adapter original target =
        adapters.GetValue(original, fun source -> lazy (buildAdapter source target))
