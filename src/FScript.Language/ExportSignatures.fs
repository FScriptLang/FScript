namespace FScript.Language

module ExportSignatures =
    type ExportedFunctionSignature =
        { Name: string
          ParameterNames: string list
          ParameterTypes: Type list
          ReturnType: Type }

    let private flattenFunctionType (t: Type) : Type list * Type =
        let rec loop (acc: Type list) (current: Type) =
            match current with
            | TFun (argument, returnType) -> loop (argument :: acc) returnType
            | _ -> List.rev acc, current
        loop [] t

    let private flattenParameterNames (expression: Expr) : string list =
        let rec loop (acc: string list) (current: Expr) =
            match current with
            | ELambda (parameter, body, _) -> loop (parameter.Name :: acc) body
            | EClosureSignature(body, _) -> loop acc body
            | _ -> List.rev acc
        loop [] expression

    let private fromLet name expression expressionType =
        let parameterNames = flattenParameterNames expression
        let parameterTypes, returnType = flattenFunctionType expressionType
        if parameterNames.IsEmpty || parameterTypes.IsEmpty then
            None
        elif parameterNames.Length <> parameterTypes.Length then
            failwith $"Signature mismatch for function '{name}'"
        else
            Some
                { Name = name
                  ParameterNames = parameterNames
                  ParameterTypes = parameterTypes
                  ReturnType = returnType }

    // A recursive group has a single export flag. Omit its generated
    // implementations while keeping the source functions and their arities.
    let declaredBindings (program: TypeInfer.TypedProgram) =
        program
        |> List.collect (function
            | TypeInfer.TSLet(name, _, t, _, true, _) -> [name,t]
            | TypeInfer.TSLetRecGroup(bindings, true, _) ->
                CallArguments.sourceBindings bindings |> List.map (fun (name,_,t,_) -> name,t)
            | _ -> [])

    let fromTypedProgram (program: TypeInfer.TypedProgram) : Map<string, ExportedFunctionSignature> =
        program
        |> List.collect (function
            | TypeInfer.TSLet(name, expression, expressionType, _, isExported, _) when isExported ->
                match fromLet name expression expressionType with
                | Some signature -> [ signature.Name, signature ]
                | None -> []
            | TypeInfer.TSLetRecGroup(bindings, isExported, _) when isExported ->
                CallArguments.sourceBindings bindings
                |> List.choose (fun (name, expression, expressionType, _) ->
                    fromLet name expression expressionType
                    |> Option.map (fun signature -> signature.Name, signature))
            | _ -> [])
        |> Map.ofList

    type ExportInfo =
        { Name: string
          Signature: ExportedFunctionSignature option
          Metadata: Value option
          MetadataType: Type option
          Span: Span }

    /// Obtains declaration metadata from analysis alone; no script code is executed.
    let fromResolvedProgram (program: TypeInfer.ResolvedProgram) : ExportInfo list =
        let signatures = fromTypedProgram program.TypedProgram
        program.ResolvedStatements
        |> List.collect (fun statement ->
            match statement.Export with
            | None -> []
            | Some export ->
                let names =
                    match statement.Node with
                    | TypeInfer.ResolvedRecursiveDeclarations declarations -> declarations |> List.map (fun declaration -> declaration.Binding.Name) |> List.filter CallArguments.isSourceName
                    | _ -> [export.Name]
                names |> List.map (fun name ->
                    { Name = name; Signature = signatures.TryFind name
                      Metadata = export.Metadata |> Option.map snd
                      MetadataType = export.Metadata |> Option.map fst
                      Span = export.Span }))
