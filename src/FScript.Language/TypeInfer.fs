namespace FScript.Language

module TypeInfer =
    open OpaqueInference
    let private unknownSpan = Span.mk (Span.pos 0 0) (Span.pos 0 0)
    type Subst = Map<int, Type>

    let private emptySubst : Subst = Map.empty

    let internal applyType (s: Subst) (t: Type) : Type =
        if Map.isEmpty s then
            t
        else
            let rec apply current =
                match current with
                | TVar v
                | TIntegerLiteral(v, _)
                | TBitwise v
                | TNumeric v ->
                    match s |> Map.tryFind v with
                    | Some mapped when mapped <> current -> apply mapped
                    | Some _ -> current
                    | None -> current
                | TRecordShape (id, fields, constructible) ->
                    match s.TryFind id with
                    | Some (TRecordShape (other, mappedFields, mappedConstructible)) when other = id ->
                        TRecordShape(id, mappedFields |> Map.map (fun _ t -> apply t), mappedConstructible)
                    | Some mapped when mapped <> current -> apply mapped
                    | _ -> TRecordShape(id, fields |> Map.map (fun _ t -> apply t), constructible)
                | _ -> Types.mapChildren apply current

            apply t

    let private applyScheme (s: Subst) ((Forall (vars, t)) as scheme) =
        if Map.isEmpty s then
            scheme
        else
            let s' = vars |> List.fold (fun acc v -> Map.remove v acc) s
            Forall (vars, applyType s' t)

    let private applyOpaqueEffect substitution effect = mapOpaqueEffect (applyType substitution) effect

    let private applyEnv (s: Subst) (env: InferenceEnv) =
        if Map.isEmpty s then env
        else
            let updated =
                env.OpenSchemes |> Map.fold (fun (state: InferenceEnv) name scheme ->
                    state.BindScheme(name, applyScheme s scheme)) env
            { updated with
                OpaqueEffects = env.OpaqueEffects |> Map.map (fun name effect ->
                    let (Forall(variables, _)) = env.Schemes[name]
                    let substitution = variables |> List.fold (fun state variable -> Map.remove variable state) s
                    applyOpaqueEffect substitution effect) }

    let private compose (s1: Subst) (s2: Subst) : Subst =
        if Map.isEmpty s1 then
            s2
        elif Map.isEmpty s2 then
            s1
        else
            let s2' = s2 |> Map.map (fun _ t -> applyType s1 t)
            Map.fold (fun acc k v -> Map.add k v acc) s1 s2'

    let private pendingInteger constraints =
        match Types.freshVar() with
        | TVar id -> TIntegerLiteral(id, constraints)
        | _ -> invalidOp "Expected fresh type variable"

    // Resolve literal constraints before let-generalization. Keep the substitution
    // for the evaluator and compiler, including literals buried in aggregates.
    let rec private finishLiterals = function
        | TIntegerLiteral _ -> TInt
        | t -> Types.mapChildren finishLiterals t

    let private resolveIntegers typ subst =
        let mutable defaults = Map.empty
        let rec visit t =
            match t with
            | TIntegerLiteral(id, _) -> defaults <- Map.add id TInt defaults
            | _ -> Types.mapChildren visit t |> ignore
            t
        visit (applyType subst typ) |> ignore
        for KeyValue(_, t) in subst do visit t |> ignore
        compose defaults subst

    let private occurs (v: int) (t: Type) =
        let rec loop current =
            match current with
            | TIntegerLiteral(currentVar, _) | TVar currentVar | TNumeric currentVar | TBitwise currentVar -> currentVar = v
            | TList item
            | TTask item
            | TOption item -> loop item
            | TApplied (_, items)
            | TTuple items -> items |> List.exists loop
            | TRecordShape (id, fields, _) -> id = v || (fields |> Map.exists (fun _ t -> loop t))
            | THostManaged _ -> false
            | TRecord fields -> fields |> Map.exists (fun _ fieldType -> loop fieldType)
            | TMap (keyType, valueType)
            | TFun (keyType, valueType) -> loop keyType || loop valueType
            | TUnit
            | TBounded _
            | TInt
            | TFloat
            | TBool
            | TString
            | TNamed _
            | TUnion _
            | TGenericDefinition _
            | TTypeToken -> false

        loop t

    // Structural constraints use the caller's visible field names. Full value
    // unification must retain private storage keys, even in the declaring module.
    let private unifyWithShapes (typeDefs: Map<string, Type>) expandShape (t1: Type) (t2: Type) (span: Span) : Subst =
        let rec uni (seen: Set<Type * Type>) a b =
            if seen.Contains(a, b) || seen.Contains(b, a) then
                emptySubst
            else
                let seen' = seen.Add(a, b)
                match a, b with
                | TUnit, TUnit
                | TInt, TInt
                | TFloat, TFloat
                | TBool, TBool
                | TString, TString
                | TTypeToken, TTypeToken -> emptySubst
                | TNamed x, TNamed y when x = y -> emptySubst
                | Types.TypeApplication (x, xs), Types.TypeApplication (y, ys) when x = y ->
                    uni seen' (TTuple xs) (TTuple ys)
                | TTuple xs, TTuple ys ->
                    if xs.Length <> ys.Length then
                        raise (TypeException { Message = "Tuple arity mismatch"; Span = span })
                    List.zip xs ys
                    |> List.fold (fun sAcc (x, y) ->
                        let s1 = uni seen' (applyType sAcc x) (applyType sAcc y)
                        compose s1 sAcc) emptySubst
                | TVar v, t
                | t, TVar v ->
                    if t = TVar v then emptySubst
                    elif t = TNumeric v || t = TBitwise v then Map.ofList [ v, t ]
                    elif occurs v t then raise (TypeException { Message = "Occurs check failed"; Span = span })
                    else Map.ofList [ v, t ]
                | TRecordShape (id, xf, xc), TRecordShape (other, yf, yc) ->
                    let shared = xf |> Map.filter (fun name _ -> yf.ContainsKey name)
                    let s = uni seen' (TRecord shared) (TRecord (yf |> Map.filter (fun name _ -> shared.ContainsKey name)))
                    let fields = Map.fold (fun acc name t -> Map.add name t acc) xf yf |> Map.map (fun _ t -> applyType s t)
                    if fields |> Map.exists (fun _ t -> occurs id t || occurs other t) then
                        raise (TypeException { Message = "Occurs check failed"; Span = span })
                    let merged = TRecordShape(other, fields, xc || yc)
                    let mergedSubst =
                        if id = other then Map.ofList [other, merged]
                        else Map.ofList [id, merged; other, merged]
                    compose mergedSubst s
                | TRecordShape (id, required, constructible), concrete
                | concrete, TRecordShape (id, required, constructible) ->
                    let rec fieldsOf t =
                        match t with
                        | TNamed _ | TApplied _ ->
                            let expanded = expandShape t
                            if expanded = t then None else fieldsOf expanded
                        | TRecord fields -> Some fields
                        | THostManaged (_, fields) when not constructible -> Some fields
                        | _ -> None
                    if occurs id concrete then
                        raise (TypeException { Message = "Occurs check failed"; Span = span })
                    match fieldsOf concrete with
                    | Some fields when required |> Map.forall (fun name _ -> fields.ContainsKey name) ->
                        let selected = fields |> Map.filter (fun name _ -> required.ContainsKey name)
                        let s = uni seen' (TRecord required) (TRecord selected)
                        compose (Map.ofList [id, applyType s concrete]) s
                    | _ -> raise (TypeException { Message = "Record constraint requires compatible fields and a constructible value for updates"; Span = span })
                | THostManaged (x, _), THostManaged (y, _) when x = y -> emptySubst
                | TRecord xf, TRecord yf ->
                    let fieldsToCheck, otherFields =
                        if xf.Count <= yf.Count then xf, yf
                        else yf, xf

                    if fieldsToCheck.Count <> otherFields.Count &&
                       otherFields |> Map.exists (fun key _ -> RecordField.isPrivate key && not (fieldsToCheck.ContainsKey key)) then
                        raise (TypeException { Message = "A record with private fields requires an instance from its declaring module"; Span = span })

                    if fieldsToCheck |> Map.exists (fun name _ -> not (otherFields.ContainsKey name)) then
                        raise (TypeException { Message = "Record field set mismatch"; Span = span })

                    fieldsToCheck
                    |> Map.toList
                    |> List.fold (fun sAcc (name, xt) ->
                        let yt = otherFields.[name]
                        let s1 = uni seen' (applyType sAcc xt) (applyType sAcc yt)
                        compose s1 sAcc) emptySubst
                | TFun (a1, b1), TFun (a2, b2) ->
                    let s1 = uni seen' a1 a2
                    let s2 = uni seen' (applyType s1 b1) (applyType s1 b2)
                    compose s2 s1
                | (TApplied _ as applied), t ->
                    match Types.expand typeDefs applied with
                    | TRecord _ as expanded -> uni seen' expanded t
                    | _ -> raise (TypeException { Message = sprintf "Type mismatch: %s vs %s" (Types.typeToString a) (Types.typeToString b); Span = span })
                | t, (TApplied _ as applied) ->
                    match Types.expand typeDefs applied with
                    | TRecord _ as expanded -> uni seen' t expanded
                    | _ -> raise (TypeException { Message = sprintf "Type mismatch: %s vs %s" (Types.typeToString a) (Types.typeToString b); Span = span })
                | TBitwise v, TBitwise w ->
                    if v = w then emptySubst else Map.ofList [v,TBitwise w]
                | TBitwise v, (TNamed name | THostManaged(name,_))
                | (TNamed name | THostManaged(name,_)), TBitwise v when Types.isFlagsName name ->
                    Map.ofList [v,TNamed name]
                // Only plain int satisfies both bitwise and numeric constraints.
                | TBitwise v, (TNumeric w | TIntegerLiteral(w,_))
                | (TNumeric w | TIntegerLiteral(w,_)), TBitwise v -> Map.ofList [v,TInt; w,TInt]
                | TBitwise v, TInt | TInt, TBitwise v -> Map.ofList [v,TInt]
                | TBitwise _, other | other, TBitwise _ ->
                    raise (TypeException { Message = $"Expected int or a [Flags] enum, got {Types.typeToString other}"; Span = span })
                | TNamed name, t ->
                    match typeDefs.TryFind name with
                    | Some expanded when expanded <> TNamed name -> uni seen' expanded t
                    | _ ->
                        match t with
                        | TNamed other when other = name -> emptySubst
                        | _ -> raise (TypeException { Message = sprintf "Type mismatch: %s vs %s" (Types.typeToString a) (Types.typeToString b); Span = span })
                | t, TNamed name ->
                    match typeDefs.TryFind name with
                    | Some expanded when expanded <> TNamed name -> uni seen' t expanded
                    | _ ->
                        match t with
                        | TNamed other when other = name -> emptySubst
                        | _ -> raise (TypeException { Message = sprintf "Type mismatch: %s vs %s" (Types.typeToString a) (Types.typeToString b); Span = span })
                | TBounded x, TBounded y when x = y -> emptySubst
                | TIntegerLiteral(i, xs), TIntegerLiteral(j, ys) ->
                    if i = j then emptySubst
                    else
                        // The extrema suffice to check every integer in a homogeneous group.
                        let constraints =
                            match xs, ys with
                            | [], values | values, [] -> values
                            | _ ->
                                let values = xs @ ys
                                [List.minBy fst values; List.maxBy fst values]
                        let merged = pendingInteger constraints
                        Map.ofList [ i, merged; j, merged ]
                | TIntegerLiteral(i, values), (TBounded range as target)
                | (TBounded range as target), TIntegerLiteral(i, values) ->
                    for n, at in values do
                        if not (range.Contains n) then
                            raise (TypeException { Message = range.Error n; Span = at })
                    Map.ofList [ i, target ]
                | TIntegerLiteral(i, _), TInt | TInt, TIntegerLiteral(i, _) -> Map.ofList [ i, TInt ]
                | TNumeric v, TNumeric w ->
                    if v = w then emptySubst else Map.ofList [ v, TNumeric w ]
                | TNumeric v, (TInt | TBounded _ | TIntegerLiteral _ | TFloat as concrete)
                | (TInt | TBounded _ | TIntegerLiteral _ | TFloat as concrete), TNumeric v -> Map.ofList [ v, concrete ]
                | TNumeric _, other | other, TNumeric _ ->
                    raise (TypeException { Message = sprintf "Expected numeric type, got %s" (Types.typeToString other); Span = span })
                | _ ->
                    raise (TypeException { Message = sprintf "Type mismatch: %s vs %s" (Types.typeToString a) (Types.typeToString b); Span = span })
        uni Set.empty t1 t2

    let private unify typeDefs = unifyWithShapes typeDefs (Types.expand typeDefs)

    // A public structural parameter can read a subset of a protected record.
    // This conversion is one-way and only applies to an actual call argument.
    let private unifyCall (env: InferenceEnv) typeDefs fn arg result span =
        let argument =
            match fn, arg with
            | TFun(TRecord required, _), (TNamed name | TApplied(name, _)) when env.ProtectedRecords.ContainsKey name ->
                match Types.expand env.CanonicalDefinitions arg with
                | TRecord fields when required |> Map.forall (fun key _ -> fields.ContainsKey key) ->
                    TRecord (fields |> Map.filter (fun key _ -> required.ContainsKey key))
                | _ -> arg
            | _ -> arg
        unifyWithShapes env.CanonicalDefinitions (Types.expand typeDefs) fn (TFun(argument, result)) span

    let private checkApplication (env: InferenceEnv) typeDefs fn arg fnType argType result span =
        match env.CallProbe with
        | None -> unifyCall env typeDefs fnType argType result span
        | Some observe ->
            let root,index = env.CallOrigin fn
            let subst =
                try unifyCall env typeDefs fnType argType result span
                with TypeException _ ->
                    observe root index (Argument(arg,argType,true))
                    reraise ()
            observe root index (Argument(arg,argType,false))
            subst

    let private instantiateWith (freshMap: Map<int, Type>) t =
        let rec subst t =
            match t with
            | TVar v -> freshMap |> Map.tryFind v |> Option.defaultValue t
            | TBitwise v ->
                match freshMap |> Map.tryFind v with
                | Some (TVar fresh) -> TBitwise fresh
                | _ -> t
            | TNumeric v ->
                match freshMap |> Map.tryFind v with
                | Some (TVar fresh) -> TNumeric fresh
                | _ -> t
            | TRecordShape (id, fields, constructible) ->
                let fresh = match freshMap.TryFind id with Some (TVar v) -> v | _ -> id
                TRecordShape(fresh, fields |> Map.map (fun _ t -> subst t), constructible)
            | _ -> Types.mapChildren subst t
        subst t

    let private freshParameters variables =
        variables |> List.map (fun id -> id, Types.freshVar ())

    let private instantiate (Forall (variables, typ)) =
        instantiateWith (freshParameters variables |> Map.ofList) typ

    let private instantiateExplicit typeDefs span parameters arguments signature =
        let fresh = freshParameters parameters
        let instantiated = instantiateWith (Map.ofList fresh) signature
        let mutable requirements = Map.empty
        let rec collect typ =
            match typ with
            | TBitwise id | TNumeric id | TRecordShape (id, _, _) -> requirements <- Map.add id typ requirements
            | _ -> ()
            Types.mapChildren (fun child -> collect child; child) typ |> ignore
        collect instantiated
        let substitution =
            List.zip fresh arguments
            |> List.fold (fun state ((_, variable), argument) ->
                let requirement =
                    match variable with
                    | TVar id -> Map.tryFind id requirements |> Option.defaultValue variable
                    | _ -> variable
                let next = unify typeDefs (applyType state requirement) (applyType state argument) span
                compose next state) emptySubst
        substitution, applyType substitution instantiated

    type TypedExpr = { Expr: Expr; Type: Type; Span: Span }
    type private InferredExpr = { Typed: TypedExpr; Opaque: OpaqueEffect option }
    let private withOpaqueEffect effect value = { value with Opaque = Some effect }
    let private effectOf value = value.Opaque |> Option.defaultValue noOpaque

    let private valueSignature (env: InferenceEnv) name typ =
        let effect = env.OpaqueEffects |> Map.tryFind name |> Option.defaultValue noOpaque
        if effect = noOpaque then typ, (fun typ -> typ, noOpaque)
        else
            let depths = effect.Latent |> Map.toList |> List.map fst
            let encode variables = TTuple(variables |> Set.toList |> List.map TVar)
            let signature = TTuple(typ :: encode effect.Live :: (depths |> List.map (fun depth -> encode effect.Latent[depth])))
            let decode = function
                | TTuple(typ :: live :: latent) ->
                    typ, { Live = Types.ftvType live
                           Latent = List.zip depths latent |> List.map (fun (depth, typ) -> depth, Types.ftvType typ) |> Map.ofList
                           FactoryDelay = effect.FactoryDelay }
                | _ -> failwith "Invalid opaque inference metadata"
            signature, decode

    let private instantiateValue env name (Forall(variables, typ)) =
        let signature, decode = valueSignature env name typ
        instantiate (Forall(variables, signature)) |> decode

    type LocalVariableTypeInfo =
        { Name: string
          Span: Span
          Type: Type }

    type ResolvedExpressionType =
        { Expr: Expr
          Type: Type
          Span: Span }

    type ResolvedSymbolReference =
        { SymbolId: int
          Name: string
          Kind: ResolvedSymbolKind
          Type: Type
          Span: Span }

    and ResolvedSymbolKind =
        | TypeSymbol
        | DeclarationSymbol
        | ParameterSymbol
        | PatternBindingSymbol
        | LocalSymbol
        | BuiltinSymbol
        | ExternSymbol
        | UnionCaseSymbol

    type ResolvedSymbol =
        { SymbolId: int
          Name: string
          Kind: ResolvedSymbolKind
          Span: Span
          Scheme: Scheme option }

    type ResolvedPrimitiveOperation =
        | NumericAddition | NumericSubtraction | NumericMultiplication | NumericDivision
        | IntegerAddition | FloatingAddition
        | IntegerSubtraction | FloatingSubtraction
        | IntegerMultiplication | FloatingMultiplication
        | IntegerDivision | FloatingDivision
        | Bitwise of BitwiseOperator
        | Complement
        | IntegerRemainder | StructuralEquality
        | NumericComparison of string
        | BooleanOperation of string

    type RecordCoercionEvidence =
        { SourceType: Type
          TargetType: Type
          TargetName: string option }

    type ResolvedLiteral =
        | ResolvedUnit
        | ResolvedEnum of EnumValue
        | ResolvedInt of int64
        | ResolvedFloat of float
        | ResolvedBool of bool
        | ResolvedString of string

    type ResolvedBinding =
        { SymbolId: int
          Name: string
          Type: Type
          Span: Span }

    type ResolvedExpression =
        { Type: Type
          Span: Span
          Reference: ResolvedSymbolReference option
          Primitive: ResolvedPrimitiveOperation option
          RecordCoercion: RecordCoercionEvidence option
          Node: ResolvedExpressionNode
          Children: ResolvedExpression list }

    and ResolvedExpressionNode =
        | ResolvedConstant of ResolvedLiteral
        | ResolvedReference of ResolvedSymbolReference
        | ResolvedLambda of ResolvedBinding * ResolvedExpression
        | ResolvedApply of ResolvedExpression * ResolvedExpression
        | ResolvedPipe of ResolvedExpression * ResolvedExpression
        | ResolvedIf of ResolvedExpression * ResolvedExpression * ResolvedExpression
        | ResolvedPrimitive of ResolvedPrimitiveOperation * ResolvedExpression list
        | ResolvedTuple of ResolvedExpression list
        | ResolvedList of ResolvedExpression list
        | ResolvedRecord of (string * ResolvedExpression) list
        | ResolvedFieldGet of ResolvedExpression * string
        | ResolvedSome of ResolvedExpression
        | ResolvedNone
        | ResolvedCons of ResolvedExpression * ResolvedExpression
        | ResolvedAppend of ResolvedExpression * ResolvedExpression
        | ResolvedLet of ResolvedBinding * bool * ResolvedExpression * ResolvedExpression
        | ResolvedLetRecursiveGroup of ResolvedRecursiveBinding list * ResolvedExpression
        | ResolvedFail of ResolvedExpression
        | ResolvedMatch of ResolvedExpression * ResolvedMatchCase list
        | ResolvedRange of ResolvedExpression * ResolvedExpression
        | ResolvedRecordUpdate of bool * ResolvedExpression * (string * ResolvedExpression) list
        | ResolvedIndexGet of ResolvedExpression * ResolvedExpression
        | ResolvedInterpolate of ResolvedInterpolationPart list
        | ResolvedMap of ResolvedMapEntry list
        | ResolvedForEach of ResolvedBinding * ResolvedExpression * ResolvedExpression
        | ResolvedTypeToken of Type

    and ResolvedRecursiveBinding =
        { Binding: ResolvedBinding
          Value: ResolvedExpression }

    and ResolvedInterpolationPart =
        | ResolvedTextPart of string
        | ResolvedValuePart of ResolvedExpression

    and ResolvedMapEntry =
        | ResolvedKeyValue of ResolvedExpression * ResolvedExpression
        | ResolvedSpread of ResolvedExpression

    and ResolvedPattern =
        { Type: Type
          Span: Span
          Node: ResolvedPatternNode }

    and ResolvedPatternNode =
        | ResolvedWildcard
        | ResolvedPatternBinding of ResolvedBinding
        | ResolvedLiteralPattern of ResolvedLiteral
        | ResolvedEmptyList
        | ResolvedConsPattern of ResolvedPattern * ResolvedPattern
        | ResolvedTuplePattern of ResolvedPattern list
        | ResolvedRecordPattern of (string * ResolvedPattern) list
        | ResolvedMapPattern of (ResolvedPattern * ResolvedPattern) list * ResolvedPattern option
        | ResolvedSomePattern of ResolvedPattern
        | ResolvedNonePattern
        | ResolvedUnionPattern of string * string * ResolvedPattern option
        | ResolvedTypePattern of Type

    and ResolvedMatchCase =
        { Pattern: ResolvedPattern
          Guard: ResolvedExpression option
          Body: ResolvedExpression
          Span: Span }

    type private LocalVariableTypeCapture =
        { Name: string
          Span: Span
          mutable Type: Type }
    type TypedStmt =
        | TSType of TypeDef
        | TSLet of string * Expr * Type * bool * bool * Span
        | TSLetPattern of Pattern * Expr * Map<string, Type> * bool * Span
        | TSLetRecGroup of (string * Expr * Type * Span) list * bool * Span
        | TSBackendImport of string * Type * BackendImport * Span
        | TSExpr of TypedExpr
    type TypedProgram = TypedStmt list

    type ResolvedBackendImport =
        { ModulePath: string
          MemberName: string
          Span: Span }

    type ResolvedTypeDeclaration =
        { Binding: ResolvedBinding
          IsRecursive: bool
          Definition: Type
          Fields: (string * Type) list
          Cases: (string * Type option) list
          Import: ResolvedBackendImport option }

    type ResolvedValueDeclaration =
        { Binding: ResolvedBinding
          Scheme: Scheme
          IsRecursive: bool
          Value: ResolvedExpression }

    type ResolvedPatternDeclaration =
        { Pattern: ResolvedPattern
          Value: ResolvedExpression
          Bindings: (ResolvedBinding * Scheme) list }

    type ResolvedImportedDeclaration =
        { Binding: ResolvedBinding
          Scheme: Scheme
          Import: ResolvedBackendImport }

    type ResolvedStatementNode =
        | ResolvedTypeDeclaration of ResolvedTypeDeclaration
        | ResolvedValueDeclaration of ResolvedValueDeclaration
        | ResolvedPatternDeclaration of ResolvedPatternDeclaration
        | ResolvedRecursiveDeclarations of ResolvedValueDeclaration list
        | ResolvedImportedDeclaration of ResolvedImportedDeclaration
        | ResolvedExpressionStatement of ResolvedExpression

    type ResolvedStatement =
        { Span: Span
          Attributes: Attribute list
          Export: ResolvedExport option
          Node: ResolvedStatementNode
          Patterns: ResolvedPattern list
          Expressions: ResolvedExpression list }

    and ResolvedExport =
        { Name: string
          Metadata: (Type * Value) option
          Span: Span }

    type ResolvedProgram =
        { Purity: PurityContracts
          TypedProgram: TypedProgram
          ResolvedStatements: ResolvedStatement list
          ExpressionTypes: ResolvedExpressionType list
          Symbols: ResolvedSymbol list
          SymbolReferences: ResolvedSymbolReference list }

    type private InferenceTelemetry =
        { ContextualIntegers: bool
          mutable ScopeStack: Set<string> list
          LocalVariableTypes: ResizeArray<LocalVariableTypeCapture>
          ExpressionTypes: ResizeArray<ResolvedExpressionType> }

    let private defaultIntegers (telemetry: InferenceTelemetry option) typ subst =
        if telemetry |> Option.exists _.ContextualIntegers then resolveIntegers typ subst
        else subst

    let private createTelemetry contextual =
        { ContextualIntegers = contextual
          ScopeStack = [ Set.empty ]
          LocalVariableTypes = ResizeArray()
          ExpressionTypes = ResizeArray() }

    let private capturedLocalVariableTypes (telemetry: InferenceTelemetry option) : LocalVariableTypeInfo list =
        match telemetry with
        | Some t ->
            t.LocalVariableTypes
            |> Seq.map (fun item ->
                ({ Name = item.Name
                   Span = item.Span
                   Type = item.Type }: LocalVariableTypeInfo))
            |> Seq.toList
        | None ->
            []

    let private withLocalBindings (telemetry: InferenceTelemetry option) (names: string list) (work: unit -> 'T) : 'T =
        match telemetry with
        | None -> work ()
        | Some t ->
            let current =
                match t.ScopeStack with
                | head :: _ -> head
                | [] -> Set.empty

            let pushed =
                names
                |> List.fold (fun acc name ->
                    if System.String.IsNullOrWhiteSpace(name) || name = "_" then acc
                    else Set.add name acc) current

            t.ScopeStack <- pushed :: t.ScopeStack
            try
                work ()
            finally
                match t.ScopeStack with
                | _ :: tail -> t.ScopeStack <- tail
                | [] -> ()

    let private recordLocalVariableUse (telemetry: InferenceTelemetry option) (name: string) (span: Span) (varType: Type) =
        match telemetry with
        | None -> ()
        | Some t ->
            let current =
                match t.ScopeStack with
                | head :: _ -> head
                | [] -> Set.empty

            if Set.contains name current then
                t.LocalVariableTypes.Add({ Name = name; Span = span; Type = varType })

    let private recordLocalVariableDeclaration (telemetry: InferenceTelemetry option) (name: string) (span: Span) (varType: Type) =
        if System.String.IsNullOrWhiteSpace(name) || name = "_" then
            ()
        else
            match telemetry with
            | None -> ()
            | Some t ->
                t.LocalVariableTypes.Add({ Name = name; Span = span; Type = varType })

    let private applySubstToCapturedLocals (telemetry: InferenceTelemetry option) (startIndex: int) (subst: Subst) =
        match telemetry with
        | None -> ()
        | Some t ->
            for i = startIndex to t.LocalVariableTypes.Count - 1 do
                let entry = t.LocalVariableTypes[i]
                entry.Type <- applyType subst entry.Type

    let private applySubstToCapturedExpressions (telemetry: InferenceTelemetry option) (startIndex: int) (subst: Subst) =
        match telemetry with
        | Some t ->
            for i = startIndex to t.ExpressionTypes.Count - 1 do
                let item = t.ExpressionTypes.[i]
                t.ExpressionTypes.[i] <- { item with Type = applyType subst item.Type }
        | None -> ()

    let private currentTelemetryCaptureCount (telemetry: InferenceTelemetry option) =
        match telemetry with
        | Some t -> t.LocalVariableTypes.Count
        | None -> 0

    type private ConstructorSig =
        { Result: Type
          Payload: Type option
          Parameters: int list }

    let private asTyped (telemetry: InferenceTelemetry option) expr t : InferredExpr =
        let span = Ast.spanOfExpr expr
        match telemetry with
        | Some capture ->
            capture.ExpressionTypes.Add
                { Expr = expr
                  Type = t
                  Span = span }
        | None -> ()
        { Typed = { Expr = expr; Type = t; Span = span }; Opaque = None }

    let private builtinType (name: string) : Type option =
        match name with
        | "unit" -> Some TUnit
        | "int" -> Some TInt
        | "float" -> Some TFloat
        | "bitwise" -> Some (Types.freshBitwise())
        | "numeric" -> Some (Types.freshNumeric())
        | "bool" -> Some TBool
        | "string" -> Some TString
        | _ -> None

    // Declarations inline public record fields, whereas an annotation resolves
    // each nested declared shape to its name. Compare those representations
    // without widening the required field set or expanding recursive references.
    let internal matchesDeclaredShape typeDefs (fields: Map<string, Type>) (shape: Map<string, Type>) =
        fields.Count = shape.Count &&
        shape |> Map.forall (fun name expected ->
            match Map.tryFind name fields, expected with
            | Some (TRecord _ as actual), TNamed _ -> actual = Types.expand typeDefs expected
            | Some actual, _ -> actual = expected
            | None, _ -> false)

    let private resolveNamedRecordByShape (typeDefs: Map<string, Type>) (shape: Map<string, Type>) (span: Span) : Type =
        let matches =
            typeDefs
            |> Map.toList
            |> List.choose (fun (name, t) ->
                match t with
                | TRecord fields when matchesDeclaredShape typeDefs fields shape -> Some name
                | _ -> None)

        match matches with
        | [ name ] -> TNamed name
        | [] ->
            let shapeText = Types.typeToString (TRecord shape)
            raise (TypeException { Message = $"No declared record type matches shape {shapeText}"; Span = span })
        | many ->
            let shapeText = Types.typeToString (TRecord shape)
            let names = String.concat ", " many
            raise (TypeException { Message = $"Ambiguous declared record type for shape {shapeText}: {names}"; Span = span })

    let private resolveNamedRecordByFieldSet (typeDefs: Map<string, Type>) (fields: Set<string>) (span: Span) : string =
        let matches =
            typeDefs
            |> Map.toList
            |> List.choose (fun (name, t) ->
                match Types.definitionBody t with
                | TRecord recordFields when (recordFields |> Map.keys |> Set.ofSeq) = fields -> Some name
                | _ -> None)

        match matches with
        | [ name ] -> name
        | [] ->
            let shapeText =
                fields
                |> Set.toList
                |> String.concat "; "
                |> fun f -> $"{{ {f} }}"
            raise (TypeException { Message = $"No declared record type matches fields {shapeText}"; Span = span })
        | many ->
            let shapeText =
                fields
                |> Set.toList
                |> String.concat "; "
                |> fun f -> $"{{ {f} }}"
            let names = String.concat ", " many
            raise (TypeException { Message = $"Ambiguous declared record type for fields {shapeText}: {names}"; Span = span })

    let private resolveReferencedTypeName (knownNames: seq<string>) (name: string) (span: Span) : string =
        let nameSet = knownNames |> Set.ofSeq
        if nameSet.Contains(name) then
            name
        elif name.Contains(".") then
            let shortName = name.Split('.') |> Array.last
            let matches =
                knownNames
                |> Seq.filter (fun candidate -> candidate = shortName || candidate.EndsWith("." + shortName, System.StringComparison.Ordinal))
                |> Seq.distinct
                |> Seq.toList
            match matches with
            | [ single ] -> single
            | [] -> name
            | many ->
                let options = String.concat ", " many
                raise (TypeException { Message = $"Ambiguous type reference '{name}'. Candidates: {options}"; Span = span })
        else
            name

    // Retain a name in the lookup table so qualified-name fallback cannot
    // silently bind an inaccessible type to a different file's declaration.
    let private inaccessibleType = TNamed ""

    let rec private resolveAnnotation (variables: string -> Type) (typeDefs: Map<string, Type>) (span: Span) (tref: TypeRef) : Type =
        match tref with
        | TRRange range -> TBounded range
        | TRVariable name -> variables name
        | TRApplied (name, arguments) ->
            let resolved = resolveReferencedTypeName typeDefs.Keys name span
            match typeDefs.TryFind resolved with
            | Some (TGenericDefinition (parameters, _)) when parameters.Length = arguments.Length ->
                TApplied (resolved, List.map (resolveAnnotation variables typeDefs span) arguments)
            | Some (TGenericDefinition (parameters, _)) ->
                raise (TypeException { Message = $"Type '{name}' expects {parameters.Length} type arguments"; Span = span })
            | _ -> raise (TypeException { Message = $"Unknown generic type '{name}'"; Span = span })
        | TRForall _ -> raise (TypeException { Message = "Type parameters must be declared on a function"; Span = span })
        | TRName "unit" -> TUnit
        | TRName "int" -> TInt
        | TRName "float" -> TFloat
        | TRName "bitwise" -> Types.freshBitwise()
        | TRName "numeric" -> Types.freshNumeric()
        | TRName "bool" -> TBool
        | TRName "string" -> TString
        | TRName name ->
            let resolvedName = resolveReferencedTypeName typeDefs.Keys name span
            match typeDefs.TryFind resolvedName with
            | Some (TGenericDefinition (parameters, _)) ->
                raise (TypeException { Message = $"Type '{name}' expects {parameters.Length} type arguments"; Span = span })
            | Some (TBounded _ as typ) -> typ
            | Some t when t = inaccessibleType -> raise (TypeException { Message = $"Type '{name}' is private"; Span = span })
            | _ -> TNamed resolvedName
        | TRTuple ts -> ts |> List.map (resolveAnnotation variables typeDefs span) |> TTuple
        | TRFun (a, b) -> TFun(resolveAnnotation variables typeDefs span a, resolveAnnotation variables typeDefs span b)
        | TRPostfix (inner, "list") -> TList (resolveAnnotation variables typeDefs span inner)
        | TRPostfix (inner, "task") -> TTask (resolveAnnotation variables typeDefs span inner)
        | TRPostfix (inner, "option") -> TOption (resolveAnnotation variables typeDefs span inner)
        | TRPostfix (inner, "map") -> TMap (TString, resolveAnnotation variables typeDefs span inner)
        | TRMap (keyType, valueType) ->
            let key = resolveAnnotation variables typeDefs span keyType
            let resolvedKey = match key with | TBitwise _ | TNumeric _ -> TInt | _ -> key
            TMap(resolvedKey, resolveAnnotation variables typeDefs span valueType)
        | TRPostfix (_, suffix) ->
            raise (TypeException { Message = $"Unknown type suffix '{suffix}'"; Span = span })
        | TRRecord fields ->
            let shape =
                fields
                |> List.map (fun (name, t) -> name, resolveAnnotation variables typeDefs span t)
                |> Map.ofList
            resolveNamedRecordByShape typeDefs shape span
        | TRStructuralRecord fields ->
            fields
            |> List.map (fun (name, t) -> name, resolveAnnotation variables typeDefs span t)
            |> Map.ofList
            |> fun fields ->
                match Types.freshVar() with
                | TVar id -> TRecordShape(id, fields, false)
                | _ -> failwith "Expected type variable"

    let private annotationTypeFromRef typeDefs span tref =
        resolveAnnotation (fun name -> raise (TypeException { Message = $"Unbound type parameter '{name}"; Span = span })) typeDefs span tref

    type private AnnotationScope = System.Collections.Generic.Dictionary<string, Type>

    let private bindingScope (parent: AnnotationScope) (annotation: TypeRef option) =
        let scope = AnnotationScope(parent)
        match annotation with
        | Some (TRForall (parameters, result)) ->
            let variables = parameters |> List.map (fun name ->
                let variable = Types.freshVar ()
                scope.[name] <- variable
                name, variable)
            scope, variables, result
        | _ -> scope, [], annotation

    let private scopedAnnotation (scope: AnnotationScope) typeDefs span tref =
        let lookup name =
            match scope.TryGetValue name with
            | true, typ -> typ
            | _ ->
                let typ = Types.freshVar ()
                scope.Add(name, typ)
                typ
        resolveAnnotation lookup typeDefs span tref

    let private applyAnnotationScope (scope: AnnotationScope) substitution =
        if not (Map.isEmpty substitution) && scope.Count > 0 then
            for name in scope.Keys |> Seq.toArray do
                scope.[name] <- applyType substitution scope.[name]

    let private generalizeBinding (outerScope: AnnotationScope) env substitution explicitParameters inferred span =
        if outerScope.Count = 0 && List.isEmpty explicitParameters then
            Types.generalize env inferred
        else
            // A captured type parameter belongs to the enclosing function.
            let captured = outerScope.Values |> Seq.fold (fun state variable ->
                Set.union state (Types.ftvType (applyType substitution variable))) (Types.ftvEnv env)
            let explicitIds, _ =
                explicitParameters |> List.fold (fun (ids, used) (name, variable) ->
                    match applyType substitution variable with
                    | TVar id when not (Set.contains id captured || Set.contains id used) -> id :: ids, Set.add id used
                    | _ ->
                        raise (TypeException { Message = $"Type parameter '{name}' must be unconstrained and distinct"; Span = span }))
                    ([], Set.empty)
            let ordered = List.rev explicitIds
            let inferredIds = Set.difference (Types.ftvType inferred) (Set.union captured (Set.ofList ordered))
            Forall (ordered @ Set.toList inferredIds, inferred)

    let rec private functionReturnType arity typ =
        match typ with
        | TFun (_, result) when arity > 0 -> functionReturnType (arity - 1) result
        | _ -> typ

    let rec private typeFromRef (hostTypes: Map<string, Type>) (variables: Map<string, Type>) (decls: Map<string, TypeDef>) (current: TypeDef) (tref: TypeRef) : Type =
        match tref with
        | TRRange range -> TBounded range
        | TRVariable name ->
            match variables.TryFind name with
            | Some typ -> typ
            | None -> raise (TypeException { Message = $"Unbound type parameter '{name}"; Span = current.Span })
        | TRApplied (name, arguments) ->
            let span = current.Span
            let resolved = resolveReferencedTypeName decls.Keys name span
            match decls.TryFind resolved with
            | Some def when not def.TypeParameters.IsEmpty && def.TypeParameters.Length = arguments.Length ->
                TApplied (resolved, List.map (typeFromRef hostTypes variables decls current) arguments)
            | Some def -> raise (TypeException { Message = $"Type '{name}' expects {def.TypeParameters.Length} type arguments"; Span = span })
            | None ->
                match hostTypes.TryFind resolved with
                | Some (TGenericDefinition (parameters, _)) when parameters.Length = arguments.Length ->
                    TApplied (resolved, List.map (typeFromRef hostTypes variables decls current) arguments)
                | Some (TGenericDefinition (parameters, _)) ->
                    raise (TypeException { Message = $"Type '{name}' expects {parameters.Length} type arguments"; Span = span })
                | _ -> raise (TypeException { Message = $"Unknown generic type '{name}'"; Span = span })
        | TRForall _ -> raise (TypeException { Message = "Unexpected function type parameters"; Span = current.Span })
        | TRName name ->
            match builtinType name with
            | Some t -> t
            | None ->
                let resolvedName = resolveReferencedTypeName decls.Keys name current.Span
                match decls.TryFind resolvedName with
                | Some def when not def.TypeParameters.IsEmpty ->
                    raise (TypeException { Message = $"Type '{name}' expects {def.TypeParameters.Length} type arguments"; Span = current.Span })
                | Some { Bounds = Some range } -> TBounded { range with Name = Some resolvedName }
                | Some def when def.Name = current.Name || def.RecursiveGroup.IsSome ||
                                def.IsPrivate || not def.PrivateFields.IsEmpty || not def.Cases.IsEmpty ->
                    TNamed resolvedName
                | Some def ->
                    def.Fields
                    |> List.map (fun (field, t) -> field, typeFromRef hostTypes Map.empty decls def t)
                    |> Map.ofList
                    |> TRecord
                | None -> TNamed resolvedName
        | TRTuple ts ->
            ts |> List.map (typeFromRef hostTypes variables decls current) |> TTuple
        | TRFun (a, b) ->
            TFun(typeFromRef hostTypes variables decls current a, typeFromRef hostTypes variables decls current b)
        | TRPostfix (inner, suffix) ->
            let resolved = typeFromRef hostTypes variables decls current inner
            match suffix with
            | "list" -> TList resolved
            | "task" -> TTask resolved
            | "option" -> TOption resolved
            | "map" -> TMap (TString, resolved)
            | _ -> raise (TypeException { Message = $"Unknown type suffix '{suffix}'"; Span = current.Span })
        | TRMap (keyType, valueType) ->
            let key = typeFromRef hostTypes variables decls current keyType
            let resolvedKey = match key with | TBitwise _ | TNumeric _ -> TInt | _ -> key
            TMap(resolvedKey, typeFromRef hostTypes variables decls current valueType)
        | TRRecord fields ->
            fields
            |> List.map (fun (name, t) -> name, typeFromRef hostTypes variables decls current t)
            |> Map.ofList
            |> TRecord
        | TRStructuralRecord fields ->
            fields
            |> List.map (fun (name, t) -> name, typeFromRef hostTypes variables decls current t)
            |> Map.ofList
            |> TRecord

    let private fieldKey (definition: TypeDef) name =
        if definition.PrivateFields.Contains name then RecordField.privateKey definition.Name name else name

    // Check declaration edges before expanding structural records. A cycle
    // can go through a union payload, a private field or a generic argument.
    let private validateTypeCycles (declarations: Map<string, TypeDef>) =
        let references (d: TypeDef) =
            let rec visit = function
                | TRName ("int" | "float" | "bool" | "string" | "unit" | "numeric" | "bitwise") -> []
                | TRName name -> [name, []]
                | TRApplied(name,args) -> (name,args) :: List.collect visit args
                | TRTuple items -> List.collect visit items
                | TRRecord fields | TRStructuralRecord fields -> List.collect (snd >> visit) fields
                | TRFun(a,b) | TRMap(a,b) -> visit a @ visit b
                | TRPostfix(t,_) -> visit t
                | TRRange _ | TRVariable _ | TRForall _ -> []
            let fields = List.map snd d.Fields
            let cases = List.choose snd d.Cases
            fields @ cases |> List.collect visit |> List.choose (fun (name,args) ->
                let target =
                    if name.Contains(".") && not (declarations.ContainsKey name) then
                        resolveReferencedTypeName declarations.Keys name d.Span
                    else name
                if declarations.ContainsKey target then Some(target,args) else None)
        let edges = declarations |> Map.map (fun _ d -> references d)
        // A reference is recursive exactly when both ends are in the same
        // strongly connected component. Walk each direction once, so ordinary
        // chains of non-recursive declarations do not need repeated searches.
        let order = ResizeArray<string>()
        let incoming = System.Collections.Generic.Dictionary<string,ResizeArray<string>>()
        for name in declarations.Keys do incoming[name] <- ResizeArray()
        let seen = System.Collections.Generic.HashSet<string>()
        let rec visit name =
            if seen.Add name then
                for target,_ in edges[name] do
                    incoming[target].Add name
                    visit target
                order.Add name
        for name in declarations.Keys do visit name
        let roots = System.Collections.Generic.Dictionary<string,string>()
        let rec assign root name =
            if not (roots.ContainsKey name) then
                roots[name] <- root
                for parent in incoming[name] do assign root parent
        for i = order.Count - 1 downto 0 do assign order[i] order[i]
        for KeyValue(name,d) in declarations do
            for target,args in edges[name] do
                if roots[target] = roots[name] then
                    if target = name && not d.IsRecursive then
                        raise (TypeException { Message = $"Recursive type '{name}' requires 'type rec'"; Span = d.Span })
                    if target <> name && (d.RecursiveGroup.IsNone || d.RecursiveGroup <> declarations[target].RecursiveGroup) then
                        raise (TypeException { Message = $"Declare mutually recursive types '{name}' and '{target}' together with 'type rec ... and ...'"; Span = d.Span })
                    if args <> List.map TRVariable d.TypeParameters then
                        raise (TypeException { Message = $"Recursive type '{name}' must use its declared type parameters in order"; Span = d.Span })

    let internal scriptTypeDefinitions hostTypes (declarations: Map<string, TypeDef>) =
        validateTypeCycles declarations
        let definitions =
            declarations
            |> Map.map (fun name definition ->
                let parameters =
                    definition.TypeParameters
                    |> List.mapi (fun index parameter -> parameter, TVar index)
                let variables = Map.ofList parameters
                let resolve = typeFromRef hostTypes variables declarations definition
                let body =
                    if definition.Bounds.IsSome then TBounded { definition.Bounds.Value with Name = Some name }
                    elif definition.Cases.IsEmpty then
                        definition.Fields |> List.map (fun (field, typ) -> fieldKey definition field, resolve typ) |> Map.ofList |> TRecord
                    else
                        let cases = definition.Cases |> List.map (fun (caseName, payload) -> caseName, Option.map resolve payload)
                        TUnion (name, Map.ofList cases)
                match parameters with
                | [] -> body
                | _ ->
                    let ids = parameters |> List.map (function _, TVar id -> id | _ -> failwith "Expected type parameter")
                    TGenericDefinition (ids, body))

        definitions

    let private ensureSupportedMapKeyType (typeDefs: Map<string, Type>) (span: Span) (t: Type) =
        match t with
        | TString | TInt | TIntegerLiteral _ | TBounded _ | TBool | TVar _ | TBitwise _ | TNumeric _ -> ()
        | TNamed _ | TApplied _ ->
            match Types.expand typeDefs t with
            | TUnion (_, cases) when cases |> Map.forall (fun _ payload -> payload.IsNone) -> ()
            | _ -> raise (TypeException { Message = $"Map key type must be string, int, bool, or a payload-free union, got {Types.typeToString t}"; Span = span })
        | _ -> raise (TypeException { Message = $"Map key type must be string, int, bool, or a payload-free union, got {Types.typeToString t}"; Span = span })

    let private constrainMapKeyTypes typeDefs span t =
        let mutable subst = emptySubst
        let rec loop visited current =
            match applyType subst current with
            | TMap (keyType, valueType) ->
                match keyType with
                | TBitwise _ | TNumeric _ -> subst <- compose (unify typeDefs keyType TInt span) subst
                | _ -> ensureSupportedMapKeyType typeDefs span keyType
                loop visited valueType
            | TList inner | TTask inner | TOption inner -> loop visited inner
            | TTuple items -> List.iter (loop visited) items
            | TRecord fields
            | TRecordShape (_, fields, _)
            | THostManaged (_, fields) -> fields |> Map.values |> Seq.iter (loop visited)
            | TFun (arg, result) -> loop visited arg; loop visited result
            | TApplied (name, arguments) as applied ->
                List.iter (loop visited) arguments
                if not (Set.contains name visited) then
                    let visited = Set.add name visited
                    match Types.expand typeDefs applied with
                    | TRecord fields -> fields |> Map.iter (fun _ -> loop visited)
                    | TUnion (_, cases) -> cases |> Map.iter (fun _ -> Option.iter (loop visited))
                    | _ -> ()
            | _ -> ()
        loop Set.empty t
        subst

    let rec private inferPattern (telemetry: InferenceTelemetry option) (typeDefs: Map<string, Type>) (constructors: Map<string, ConstructorSig>) (pat: Pattern) : Map<string, Type> * Type =
        match pat with
        | PWildcard _ -> Map.empty, Types.freshVar()
        | PVar (name, _) ->
            let tv = Types.freshVar()
            recordLocalVariableDeclaration telemetry name (Ast.spanOfPattern pat) tv
            Map.ofList [ name, tv ], tv
        | PFlagExpression(_, span) ->
            raise (TypeException { Span = span; Message = "Flag patterns require an imported [Flags] enum." })
        | PLiteral (lit, at) ->
            let t =
                match lit with
                | LInt n when telemetry |> Option.exists _.ContextualIntegers -> pendingInteger [n, at]
                | LEnum value -> TNamed value.TypeName
                | LInt _ -> TInt
                | LFloat _ -> TFloat
                | LBool _ -> TBool
                | LString _ -> TString
            Map.empty, t
        | PNil _ ->
            let tv = Types.freshVar()
            Map.empty, TList tv
        | PCons (p1, p2, span) ->
            let startIndex = currentTelemetryCaptureCount telemetry
            let env1, t1 = inferPattern telemetry typeDefs constructors p1
            let env2, t2 = inferPattern telemetry typeDefs constructors p2
            let s = unify Map.empty t2 (TList t1) span
            applySubstToCapturedLocals telemetry startIndex s
            let env = Map.fold (fun acc k v -> Map.add k v acc) env1 env2
            env |> Map.map (fun _ ty -> applyType s ty), applyType s (TList t1)
        | PTuple (ps, _) ->
            let env, types =
                ps
                |> List.fold (fun (envAcc, typesAcc) p ->
                    let envPart, tPart = inferPattern telemetry typeDefs constructors p
                    let merged = Map.fold (fun acc k v -> Map.add k v acc) envAcc envPart
                    merged, tPart :: typesAcc) (Map.empty, [])
            env, TTuple (List.rev types)
        | PRecord (fields, _) ->
            let env, fieldTypes =
                fields
                |> List.fold (fun (envAcc, fieldAcc) (name, p) ->
                    let envPart, tPart = inferPattern telemetry typeDefs constructors p
                    let merged = Map.fold (fun acc k v -> Map.add k v acc) envAcc envPart
                    merged, Map.add name tPart fieldAcc) (Map.empty, Map.empty)
            let shape =
                match Types.freshVar() with
                | TVar id -> TRecordShape(id, fieldTypes, false)
                | _ -> failwith "Expected type variable"
            env, shape
        | PMap (clauses, tailPattern, span) ->
            let startIndex = currentTelemetryCaptureCount telemetry
            let ensureSupportedMapKeyType = ensureSupportedMapKeyType typeDefs span

            let mapKeyType = Types.freshVar()
            let valueType = Types.freshVar()
            let mutable sAcc = emptySubst
            let mutable envAcc : Map<string, Type> = Map.empty

            for (keyPattern, valuePattern) in clauses do
                let keyEnv, keyTypePart = inferPattern telemetry typeDefs constructors keyPattern
                let valueEnv, currentValueType = inferPattern telemetry typeDefs constructors valuePattern

                let sKey = unify typeDefs (applyType sAcc keyTypePart) (applyType sAcc mapKeyType) span
                sAcc <- compose sKey sAcc
                ensureSupportedMapKeyType (applyType sAcc mapKeyType)

                let sValue = unify typeDefs (applyType sAcc currentValueType) (applyType sAcc valueType) span
                sAcc <- compose sValue sAcc

                let mergedClauseEnv =
                    keyEnv
                    |> Map.fold (fun acc k v -> Map.add k v acc) valueEnv
                    |> Map.map (fun _ t -> applyType sAcc t)

                envAcc <- mergedClauseEnv |> Map.fold (fun acc k v -> Map.add k v acc) envAcc

            match tailPattern with
            | Some tail ->
                let tailEnv, tailType = inferPattern telemetry typeDefs constructors tail
                let expectedTailType = TMap (applyType sAcc mapKeyType, applyType sAcc valueType)
                let sTail = unify typeDefs (applyType sAcc tailType) expectedTailType span
                sAcc <- compose sTail sAcc
                envAcc <- tailEnv |> Map.map (fun _ t -> applyType sAcc t) |> Map.fold (fun acc k v -> Map.add k v acc) envAcc
            | None -> ()

            ensureSupportedMapKeyType (applyType sAcc mapKeyType)
            applySubstToCapturedLocals telemetry startIndex sAcc
            envAcc |> Map.map (fun _ t -> applyType sAcc t), TMap (applyType sAcc mapKeyType, applyType sAcc valueType)
        | PSome (p, _) ->
            let env, t = inferPattern telemetry typeDefs constructors p
            env, TOption t
        | PNone _ ->
            let tv = Types.freshVar()
            Map.empty, TOption tv
        | PUnionCase (qualifier, caseName, payload, span) ->
            let constructorName =
                match qualifier with
                | Some typeName -> $"{typeName}.{caseName}"
                | None -> caseName
            match constructors.TryFind constructorName with
            | None ->
                raise (TypeException { Message = sprintf "Unknown union case '%s'" constructorName; Span = span })
            | Some sigInfo ->
                let substitution = sigInfo.Parameters |> List.map (fun id -> id, Types.freshVar ()) |> Map.ofList
                let unionType = instantiateWith substitution sigInfo.Result
                match Option.map (instantiateWith substitution) sigInfo.Payload, payload with
                | None, None -> Map.empty, unionType
                | Some expectedPayload, Some payloadPattern ->
                    let startIndex = currentTelemetryCaptureCount telemetry
                    let envP, tP = inferPattern telemetry typeDefs constructors payloadPattern
                    let s = unify typeDefs tP expectedPayload span
                    applySubstToCapturedLocals telemetry startIndex s
                    envP |> Map.map (fun _ t -> applyType s t), applyType s unionType
                | None, Some _ ->
                    raise (TypeException { Message = sprintf "Union case '%s' does not take a payload" constructorName; Span = span })
                | Some _, None ->
                    raise (TypeException { Message = sprintf "Union case '%s' requires a payload" constructorName; Span = span })
        | PTypeRef (tref, span) ->
            Map.empty, annotationTypeFromRef typeDefs span tref

    let private constrainBitwise typeDefs t span =
        let bitwise = Types.freshBitwise()
        let subst = unify typeDefs t bitwise span
        subst, applyType subst bitwise

    let private constrainNumeric (typeDefs: Map<string, Type>) (t: Type) (span: Span) =
        match t with
        | TInt | TBounded _ | TIntegerLiteral _ | TFloat | TNumeric _ -> emptySubst, t
        | _ ->
            let numeric = Types.freshNumeric()
            let subst = unify typeDefs t numeric span
            subst, applyType subst numeric

    let private validateMapKeyTypes (typeDefs: Map<string, Type>) (span: Span) (t: Type) : unit =
        let rec loop t =
            match t with
            | TMap (keyType, valueType) ->
                loop keyType
                loop valueType
                ensureSupportedMapKeyType typeDefs span keyType
            | TList inner -> loop inner
            | TTask inner -> loop inner
            | TTuple items -> items |> List.iter loop
            | TRecord fields
            | TRecordShape (_, fields, _)
            | THostManaged (_, fields) -> fields |> Map.values |> Seq.iter loop
            | TOption inner -> loop inner
            | TFun (a, b) -> loop a; loop b
            | _ -> ()
        loop t

    // A type variable in a generic receiver is a parameter, not part of
    // declaration identity. Keep concrete type arguments and nominal names.
    let private receiverKey typ =
        match typ with
        | TIntegerLiteral _ -> TInt
        | _ ->
            let variables = Types.ftvType typ |> Set.toList
            if variables.IsEmpty then typ
            else instantiateWith (variables |> List.mapi (fun i id -> id, TVar(-1-i)) |> Map.ofList) typ

    let private tryMember (env: InferenceEnv) receiver name =
        if env.Members.IsEmpty then None else
        match receiver with
        | TVar _ | TRecordShape _ | TBitwise _ | TNumeric _ -> None
        | _ ->
            let key = receiverKey receiver
            match env.Members.TryFind(key, name) with
            | Some found -> Some found
            | None ->
                // An open receiver can be instantiated by an ordinary call.
                match receiver with
                | Types.TypeApplication(head, arguments) ->
                    env.Members |> Map.tryPick (fun (typ, memberName) memberInfo ->
                        match typ with
                        | Types.TypeApplication(candidate, parameters)
                            when candidate = head && name = memberName &&
                                 parameters.Length = arguments.Length &&
                                 parameters |> List.forall (function TVar _ -> true | _ -> false) -> Some memberInfo
                        | _ -> None)
                | _ -> None

    let rec private inferExpr (telemetry: InferenceTelemetry option) (typeDefs: Map<string, Type>) (constructors: Map<string, ConstructorSig>) (scope: AnnotationScope) (env: InferenceEnv) (expr: Expr) : Subst * Type * InferredExpr =
        let expressionStart = match telemetry with Some t -> t.ExpressionTypes.Count | None -> 0
        let children=ResizeArray<OpaqueEffect>()
        env.Frames.Add children
        let result=
            try
                let subst,inferred,value=inferExprRaw telemetry typeDefs constructors scope env expr
                let keySubst=constrainMapKeyTypes typeDefs (Ast.spanOfExpr expr) (applyType subst inferred)
                let combined=compose keySubst subst
                let resolved=applyType combined inferred
                let call fn argument =
                    let promoted=fn.Latent |> Map.tryFind 1 |> Option.defaultValue Set.empty
                    let forwarded=
                        match fn.FactoryDelay with
                        | Some delay -> {argument with Latent=argument.Latent |> Map.toList |> List.map (fun (depth,variables) -> depth+delay,variables) |> Map.ofList}
                        | None ->
                            // Unknown higher-order code may invoke a supplied factory.
                            {argument with Live=Set.union argument.Live (argument.Latent |> Map.values |> Seq.fold Set.union Set.empty);Latent=Map.empty}
                    let combined=combineOpaqueEffects [forwarded;
                        { noOpaque with
                            Live=Set.union fn.Live promoted
                            Latent=fn.Latent |> Map.toList |> List.choose (fun (depth,variables) -> if depth>1 then Some(depth-1,variables) else None) |> Map.ofList }]
                    {combined with FactoryDelay=fn.FactoryDelay |> Option.bind (fun delay -> if delay>0 then Some(delay-1) else None)}
                let effect=
                    match value.Opaque with
                    | Some effect -> effect
                    | None ->
                        match value.Typed.Expr with
                        | EApply _ when children.Count=2 -> call children[0] children[1]
                        | EBinOp("|>",_,_,_) when children.Count=2 -> call children[1] children[0]
                        | EIf _ when children.Count=3 ->
                            let combined=combineOpaqueEffects children
                            match children[1].FactoryDelay,children[2].FactoryDelay with
                            | Some left,Some right -> {combined with FactoryDelay=Some(min left right)}
                            | _ -> combined
                        | _ -> combineOpaqueEffects children
                let effect=applyOpaqueEffect combined effect
                let effect = { effect with Live = Set.union effect.Live (opaqueVariables typeDefs resolved) }
                applyAnnotationScope scope combined
                applySubstToCapturedExpressions telemetry expressionStart combined
                combined,resolved,{Typed={Expr=expr;Type=resolved;Span=Ast.spanOfExpr expr};Opaque=Some effect}
            finally env.Frames.RemoveAt(env.Frames.Count-1)
        if env.Frames.Count>0 then env.Frames[env.Frames.Count-1].Add(effectOf (let _,_,value=result in value))
        result

    and private inferExprRaw (telemetry: InferenceTelemetry option) (typeDefs: Map<string, Type>) (constructors: Map<string, ConstructorSig>) (scope: AnnotationScope) (env: InferenceEnv) (expr: Expr) : Subst * Type * InferredExpr =
        let unify definitions = unifyWithShapes env.CanonicalDefinitions (Types.expand definitions)
        match expr with
        | EUnit _ ->
            emptySubst, TUnit, asTyped telemetry expr TUnit
        | ELiteral (lit, at) ->
            let t =
                match lit with
                | LInt n when telemetry |> Option.exists _.ContextualIntegers -> pendingInteger [n, at]
                | LEnum value -> TNamed value.TypeName
                | LInt _ -> TInt
                | LFloat _ -> TFloat
                | LBool _ -> TBool
                | LString _ -> TString
            emptySubst, t, asTyped telemetry expr t
        | EVar (name, span) ->
            match env.TryFind name with
            | Some scheme ->
                let t, effect = instantiateValue env name scheme
                recordLocalVariableUse telemetry name span t
                emptySubst, t, asTyped telemetry expr t |> withOpaqueEffect effect
            | None -> raise (TypeException { Message = sprintf "Unbound variable '%s'" name; Span = span })
        | EEvaluationType _ | EClosureSignature _ -> invalidOp "Evaluation annotations require a checked program."
        | ETypeApply (target, arguments, span) ->
            let rec qualified = function
                | EVar (name, _) -> Some name
                | EFieldGet (parent, name, _) -> qualified parent |> Option.map (fun prefix -> prefix + "." + name)
                | _ -> None
            match qualified target |> Option.bind env.TryFind with
            | Some _ when (qualified target = Some "Int.convert" || qualified target = Some "Int.tryConvert") ->
                let destination =
                    match List.map (scopedAnnotation scope typeDefs span) arguments with
                    | [ (TInt | TBounded _) as t ] -> t
                    | _ -> raise (TypeException { Message = "Expected one integer destination type"; Span = span })
                let result = if qualified target = Some "Int.convert" then destination else TOption destination
                let t = TFun(pendingInteger [], result)
                asTyped telemetry target t |> ignore
                emptySubst, t, asTyped telemetry expr t
            | Some (Forall (parameters, signature)) when not parameters.IsEmpty && parameters.Length = arguments.Length ->
                let values = List.map (scopedAnnotation scope typeDefs span) arguments
                let signature, decode = valueSignature env (qualified target |> Option.get) signature
                let substitution, packed = instantiateExplicit typeDefs span parameters values signature
                let t, effect = decode packed
                asTyped telemetry target t |> ignore
                substitution, t, asTyped telemetry expr t |> withOpaqueEffect effect
            | Some (Forall (parameters, _)) ->
                raise (TypeException { Message = $"Expected {parameters.Length} type arguments, got {arguments.Length}"; Span = span })
            | None ->
                raise (TypeException { Message = "Explicit type arguments require a named function or constructor"; Span = span })
        | ENamedArgument(_,_,span) when env.CallProbe.IsNone ->
            raise (TypeException { Span = span; Message = "Named arguments require a known function declaration" })
        | ENamedArgument(_,inner,_)
        | EParen (inner, _) ->
            let s, t, _ = inferExpr telemetry typeDefs constructors scope env inner
            s, t, asTyped telemetry expr t
        | ETypeOf (name, span) ->
            match typeDefs.TryFind name with
            | Some (TGenericDefinition _) ->
                raise (TypeException { Message = $"Type '{name}' requires type arguments"; Span = span })
            | Some t when t = inaccessibleType -> raise (TypeException { Message = $"Type '{name}' is private"; Span = span })
            | Some _ -> emptySubst, TTypeToken, asTyped telemetry expr TTypeToken
            | None -> raise (TypeException { Message = sprintf "Unknown type '%s'" name; Span = span })
        | ENameOf (name, span) ->
            if env.ContainsKey name then
                emptySubst, TString, asTyped telemetry expr TString
            else
                raise (TypeException { Message = sprintf "Unbound variable '%s'" name; Span = span })
        | EInterpolatedString (parts, span) ->
            let mutable sAcc = emptySubst
            for part in parts do
                match part with
                | IPText _ -> ()
                | IPExpr pexpr ->
                    let s1, _, _ = inferExpr telemetry typeDefs constructors scope (applyEnv sAcc env) pexpr
                    sAcc <- compose s1 sAcc
            sAcc, TString, asTyped telemetry expr TString
        | ELambda (param, body, _) ->
            let tv =
                match param.Annotation with
                | Some tref -> scopedAnnotation scope typeDefs param.Span tref
                | None -> Types.freshVar()
            recordLocalVariableDeclaration telemetry param.Name param.Span tv
            let env' = env.Add(param.Name, Forall([], tv))
            let s1, tBody, bodyValue =
                withLocalBindings telemetry [ param.Name ] (fun () ->
                    inferExpr telemetry typeDefs constructors scope env' body)
            let tArg = applyType s1 tv
            let tFun = TFun (tArg, tBody)
            let bodyEffect=effectOf bodyValue |> applyOpaqueEffect s1
            let captured =
                if bodyEffect.Live.IsEmpty then Set.empty
                else
                    seq {
                        let capturedEnv=applyEnv s1 env
                        for KeyValue(_,scheme) in capturedEnv.Schemes do
                            let (Forall(_,typ))=scheme
                            yield opaqueVariables typeDefs typ
                        for KeyValue(_,effect) in capturedEnv.OpaqueEffects do yield effect.Live
                    } |> Seq.fold Set.union Set.empty
            let live=Set.intersect captured bodyEffect.Live
            let created=Set.difference bodyEffect.Live captured
            let latent=bodyEffect.Latent |> Map.toList |> List.map (fun (depth,variables) -> depth+1,variables) |> Map.ofList
            // Substitution changes variable sets but preserves forwarding delays.
            let knownForwarders=env.OpaqueEffects |> Map.toList |> List.choose (fun (name,effect) -> effect.FactoryDelay |> Option.map (fun delay -> name,delay)) |> Map.ofList |> Map.remove param.Name
            let effect={Live=live;Latent=(if created.IsEmpty then latent else Map.add 1 created latent);FactoryDelay=factoryDelay knownForwarders body}
            s1,tFun,asTyped telemetry expr tFun |> withOpaqueEffect effect
        | EApply (fn, arg, span) ->
            let fnEnv =
                match fn, arg with
                | EFieldGet _, EUnit _ when not env.Members.IsEmpty -> { env with UnitCall = Some expr }
                | _ -> env
            let s1, t1, fnValue = inferExpr telemetry typeDefs constructors scope fnEnv fn
            if env.Rewrites.Count > 0 && env.Rewrites.ContainsKey expr then
                // The receiver-only invocation consumed these parentheses.
                s1, t1, fnValue
            else
                let env2 = applyEnv s1 env
                let s2, t2, _ = inferExpr telemetry typeDefs constructors scope env2 arg
                let tv = Types.freshVar()
                let s3 = checkApplication env typeDefs fn arg (applyType s2 t1) t2 tv span
                let combined = compose s3 (compose s2 s1)
                let keySubst = constrainMapKeyTypes typeDefs span (applyType combined (TFun(t2, tv)))
                let s = compose keySubst combined
                let tRes = applyType s tv
                s, tRes, asTyped telemetry expr tRes
        | EIf (cond, tExpr, fExpr, span) ->
            let s1, tCond, _ = inferExpr telemetry typeDefs constructors scope env cond
            let sBool = unify typeDefs tCond TBool span
            let env2 = applyEnv (compose sBool s1) env
            let s2, tThen, _ = inferExpr telemetry typeDefs constructors scope env2 tExpr
            let env3 = applyEnv (compose s2 (compose sBool s1)) env
            let s3, tElse, _ = inferExpr telemetry typeDefs constructors scope env3 fExpr
            let s4 = unify typeDefs (applyType s3 tThen) tElse span
            let s = compose s4 (compose s3 (compose s2 (compose sBool s1)))
            let tRes = applyType s tElse
            s, tRes, asTyped telemetry expr tRes
        | ERaise (value, span) ->
            let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env value
            let s2 = unify typeDefs (applyType s1 t1) TString span
            let s = compose s2 s1
            let tRes = Types.freshVar()
            s, tRes, asTyped telemetry expr tRes
        | EFor (name, source, body, span) ->
            let s1, tSource, sourceInfo = inferExpr telemetry typeDefs constructors scope env source
            let tv = Types.freshVar()
            let sList = unify typeDefs (applyType s1 tSource) (TList tv) span
            let sSource = compose sList s1
            let itemType = applyType sSource tv
            let envBody =
                applyEnv sSource env
                |> fun env -> env.AddValue(name, Forall([], itemType), effectOf sourceInfo |> applyOpaqueEffect sSource)
            let s2, tBody, _ =
                withLocalBindings telemetry [ name ] (fun () ->
                    inferExpr telemetry typeDefs constructors scope envBody body)
            let sBodyUnit = unify typeDefs (applyType s2 tBody) TUnit (Ast.spanOfExpr body)
            let s = compose sBodyUnit (compose s2 sSource)
            s, TUnit, asTyped telemetry expr TUnit
        | ELet (name, value, body, isRec, returnAnnotation, arity, span) ->
            let valueScope, explicitParameters, returnAnnotation = bindingScope scope returnAnnotation
            if isRec then
                let tv = Types.freshVar()
                let envRec = env.Add(name, Forall([], tv))
                let s1, t1, valueInfo =
                    withLocalBindings telemetry [ name ] (fun () ->
                        inferExpr telemetry typeDefs constructors valueScope envRec value)
                let s2 = unify typeDefs (applyType s1 tv) t1 span
                let sRet =
                    match returnAnnotation with
                    | Some tref ->
                        let expectedReturn = scopedAnnotation valueScope typeDefs span tref
                        let inferredReturn = functionReturnType arity (applyType s2 t1)
                        unify typeDefs inferredReturn expectedReturn span
                    | None -> emptySubst
                let sValue = compose sRet (compose s2 s1) |> defaultIntegers telemetry t1
                let env1 = applyEnv sValue env
                let scheme =
                    generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect sValue) (fun inferred -> generalizeBinding scope env1.OpenSchemes sValue explicitParameters inferred span) (applyType sValue t1)
                let env2 = env1.AddValue(name, scheme, effectOf valueInfo |> applyOpaqueEffect sValue)
                let s3, tBody, _ =
                    withLocalBindings telemetry [ name ] (fun () ->
                        inferExpr telemetry typeDefs constructors scope env2 body)
                let s = compose s3 sValue
                s, tBody, asTyped telemetry expr tBody
            else
                let s1, t1, valueInfo = inferExpr telemetry typeDefs constructors valueScope env value
                let sDiscard =
                    if name = "_" then
                        unify typeDefs (applyType s1 t1) TUnit (Ast.spanOfExpr value)
                    else
                        emptySubst
                let sRet =
                    match returnAnnotation with
                    | Some tref ->
                        let expectedReturn = scopedAnnotation valueScope typeDefs span tref
                        let inferredReturn = functionReturnType arity (applyType sDiscard t1)
                        unify typeDefs inferredReturn expectedReturn span
                    | None -> emptySubst
                let sValue = compose sRet (compose sDiscard s1) |> defaultIntegers telemetry t1
                let env1 = applyEnv sValue env
                let scheme =
                    generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect sValue) (fun inferred -> generalizeBinding scope env1.OpenSchemes sValue explicitParameters inferred span) (applyType sValue t1)
                let env2 = env1.AddBinding(name, scheme, effectOf valueInfo |> applyOpaqueEffect sValue,value)
                let s2, t2, _ =
                    withLocalBindings telemetry [ name ] (fun () ->
                        inferExpr telemetry typeDefs constructors scope env2 body)
                let s = compose s2 sValue
                s, t2, asTyped telemetry expr t2
        | ELetPattern (pat, value, body, span) ->
            let startIndex = currentTelemetryCaptureCount telemetry
            let s1, tValue, valueInfo = inferExpr telemetry typeDefs constructors scope env value
            let envPat, tPat = inferPattern telemetry typeDefs constructors pat
            let s2 = unify typeDefs (applyType s1 tValue) tPat span
            let sValue = compose s2 s1 |> defaultIntegers telemetry tValue
            applySubstToCapturedLocals telemetry startIndex sValue
            let env1 = applyEnv sValue env
            let envPatTyped = envPat |> Map.map (fun _ ty -> applyType sValue ty)
            let env2 =
                envPatTyped
                |> Map.fold (fun (state: InferenceEnv) name bindingType ->
                    let scheme = generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect sValue) (Types.generalize env1.OpenSchemes) bindingType
                    state.AddValue(name, scheme, effectOf valueInfo |> applyOpaqueEffect sValue)) env1
            let boundNames = envPatTyped |> Map.toList |> List.map fst
            let sBody, tBody, _ =
                withLocalBindings telemetry boundNames (fun () ->
                    inferExpr telemetry typeDefs constructors scope env2 body)
            let s = compose sBody sValue
            s, tBody, asTyped telemetry expr tBody
        | ELetRecGroup (bindings, body, span) ->
            let foldedBindings =
                bindings
                |> List.map (fun (name, args, returnAnnotation, valueExpr, bindingSpan) ->
                    if args.IsEmpty then
                        raise (TypeException { Message = "'let rec ... and ...' requires function arguments for each binding"; Span = bindingSpan })
                    let folded = Seq.foldBack (fun arg acc -> ELambda(arg, acc, bindingSpan)) args valueExpr
                    name, bindingScope scope returnAnnotation, folded, args.Length, bindingSpan)

            let freshByName =
                foldedBindings
                |> List.map (fun (name, _, _, _, _) -> name, Types.freshVar())
                |> Map.ofList

            let envRec =
                freshByName
                |> Map.fold (fun (acc: InferenceEnv) name tv -> acc.Add(name, Forall([], tv))) env

            let mutable sRec = emptySubst
            let groupEffects = ResizeArray<OpaqueEffect>()
            let recursiveNames = freshByName |> Map.toList |> List.map fst
            withLocalBindings telemetry recursiveNames (fun () ->
                for (name, (valueScope, _, _), exprVal, _, bindingSpan) in foldedBindings do
                    let envForBinding = applyEnv sRec envRec
                    let s1, t1, valueInfo = inferExpr telemetry typeDefs constructors valueScope envForBinding exprVal
                    groupEffects.Add(effectOf valueInfo)
                    let expected = applyType s1 (applyType sRec freshByName.[name])
                    let s2 = unify typeDefs expected t1 bindingSpan
                    sRec <- compose s2 (compose s1 sRec))

            for (name, (valueScope, _, returnAnnotation), _, arity, bindingSpan) in foldedBindings do
                match returnAnnotation with
                | Some tref ->
                    let expectedReturn = scopedAnnotation valueScope typeDefs bindingSpan tref
                    let inferredReturn = functionReturnType arity (applyType sRec freshByName.[name])
                    let sRet = unify typeDefs inferredReturn expectedReturn bindingSpan
                    sRec <- compose sRet sRec
                | None -> ()

            sRec <- defaultIntegers telemetry TUnit sRec
            let envGeneralize = applyEnv sRec env
            let groupEffect = recursiveOpaqueEffects groupEffects |> applyOpaqueEffect sRec
            let schemes =
                foldedBindings
                |> List.map (fun (name, (_, explicitParameters, _), _, _, bindingSpan) ->
                    let inferred = applyType sRec freshByName.[name]
                    name, generalizeValue typeDefs groupEffect (fun typ -> generalizeBinding scope envGeneralize.OpenSchemes sRec explicitParameters typ bindingSpan) inferred)

            let envBody =
                schemes
                |> List.fold (fun (acc: InferenceEnv) (name, scheme) -> acc.AddValue(name, scheme, groupEffect)) envGeneralize

            let sBody, tBody, _ =
                withLocalBindings telemetry recursiveNames (fun () ->
                    inferExpr telemetry typeDefs constructors scope envBody body)
            let s = compose sBody sRec
            s, tBody, asTyped telemetry expr tBody
        | EMatch (scrutinee, cases, span) ->
            let s1, tScrut, scrutineeInfo = inferExpr telemetry typeDefs constructors scope env scrutinee
            let mutable sAcc = s1
            let mutable resultTypeOpt : Type option = None
            for (pat, guard, body, caseSpan) in cases do
                let envPat, tPat = inferPattern telemetry typeDefs constructors pat
                let sPat = unify typeDefs (applyType sAcc tScrut) tPat caseSpan
                applyAnnotationScope scope sPat
                let envCase = applyEnv (compose sPat sAcc) env
                let envCase' = envPat |> Map.fold (fun (acc: InferenceEnv) k v -> acc.AddValue(k, Forall([], applyType sPat v), effectOf scrutineeInfo |> applyOpaqueEffect (compose sPat sAcc))) envCase
                let caseBoundNames = envPat |> Map.toList |> List.map fst
                let sBody, tBody, _ =
                    withLocalBindings telemetry caseBoundNames (fun () ->
                        let mutable envBodyCase = envCase'
                        match guard with
                        | Some guardExpr ->
                            let sGuard, tGuard, _ = inferExpr telemetry typeDefs constructors scope envBodyCase guardExpr
                            let sGuardBool = unify typeDefs (applyType sGuard tGuard) TBool caseSpan
                            sAcc <- compose sGuardBool (compose sGuard sAcc)
                            envBodyCase <- applyEnv (compose sGuardBool sGuard) envBodyCase
                        | None -> ()
                        inferExpr telemetry typeDefs constructors scope envBodyCase body)
                let tBody' = applyType sBody tBody
                resultTypeOpt <-
                    match resultTypeOpt with
                    | None -> Some tBody'
                    | Some tPrev ->
                        let sEq = unify typeDefs tPrev tBody' caseSpan
                        sAcc <- compose sEq sAcc
                        Some (applyType sEq tPrev)
                sAcc <- compose sBody (compose sPat sAcc)
            // A parameter match begins at its argument. Only underline that
            // argument when reporting a missing union case.
            let targetSpan = Ast.spanOfExpr scrutinee
            let coverageSpan = if targetSpan.Start = span.Start then targetSpan else span
            MatchCoverage.check typeDefs (applyType sAcc tScrut) cases coverageSpan
            let tRes = resultTypeOpt |> Option.defaultValue (Types.freshVar())
            sAcc, tRes, asTyped telemetry expr tRes
        | EList (items, span) ->
            let tv = Types.freshVar()
            let mutable sAcc = emptySubst
            for item in items do
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope (applyEnv sAcc env) item
                let itemSubst = compose s1 sAcc
                let s2 = unify typeDefs (applyType itemSubst tv) (applyType itemSubst t1) span
                sAcc <- compose s2 itemSubst
            let tRes = TList (applyType sAcc tv)
            sAcc, tRes, asTyped telemetry expr tRes
        | ERange (startExpr, endExpr, span) ->
            let s1, tStart, _ = inferExpr telemetry typeDefs constructors scope env startExpr
            let env2 = applyEnv s1 env
            let s2, tEnd, _ = inferExpr telemetry typeDefs constructors scope env2 endExpr
            let s3 = unify typeDefs (applyType s2 tStart) TInt span
            let s4 = unify typeDefs (applyType s3 (applyType s2 tEnd)) TInt span
            let s = compose s4 (compose s3 (compose s2 s1))
            let tRes = TList TInt
            s, tRes, asTyped telemetry expr tRes
        | ETuple (items, _) ->
            let mutable sAcc = emptySubst
            let mutable inferred : Type list = []
            for item in items do
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope (applyEnv sAcc env) item
                sAcc <- compose s1 sAcc
                inferred <- applyType sAcc t1 :: inferred
            let tRes = TTuple (List.rev inferred)
            sAcc, tRes, asTyped telemetry expr tRes
        | ERecord (fields, span) ->
            let mutable sAcc = emptySubst
            let mutable inferred : Map<string, Type> = Map.empty
            for (name, valueExpr) in fields do
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope (applyEnv sAcc env) valueExpr
                sAcc <- compose s1 sAcc
                inferred <- inferred.Add(name, applyType sAcc t1)
            let recordTypeName = resolveNamedRecordByFieldSet typeDefs (inferred |> Map.keys |> Set.ofSeq) span
            let expected = Types.applied recordTypeName typeDefs.[recordTypeName]
            let storage =
                match env.ProtectedRecords.TryFind recordTypeName with
                | Some d -> inferred |> Map.toList |> List.map (fun (k,v) -> fieldKey d k,v) |> Map.ofList
                | None -> inferred
            let sRecord = unify typeDefs (applyType sAcc (TRecord storage)) expected span
            let s = compose sRecord sAcc
            let tRes = applyType s expected
            s, tRes, asTyped telemetry expr tRes
        | EStructuralRecord (fields, _) ->
            let mutable sAcc = emptySubst
            let mutable inferred : Map<string, Type> = Map.empty
            for (name, valueExpr) in fields do
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope (applyEnv sAcc env) valueExpr
                sAcc <- compose s1 sAcc
                inferred <- inferred.Add(name, applyType sAcc t1)
            let tRes = TRecord inferred
            sAcc, tRes, asTyped telemetry expr tRes
        | EMap (entries, span) ->
            let ensureSupportedMapKeyType = ensureSupportedMapKeyType typeDefs span

            let keyType = Types.freshVar()
            let valueType = Types.freshVar()
            let mutable sAcc = emptySubst
            for entry in entries do
                match entry with
                | MEKeyValue (keyExpr, valueExpr) ->
                    let envForKey = applyEnv sAcc env
                    let sKey, tKey, _ = inferExpr telemetry typeDefs constructors scope envForKey keyExpr
                    let sKeyType = unify typeDefs (applyType sKey tKey) (applyType sKey (applyType sAcc keyType)) (Ast.spanOfExpr keyExpr)
                    let sAfterKey = compose sKeyType (compose sKey sAcc)
                    ensureSupportedMapKeyType (applyType sAfterKey keyType)

                    let envForValue = applyEnv sAfterKey env
                    let sValue, tValue, _ = inferExpr telemetry typeDefs constructors scope envForValue valueExpr
                    let expectedValueType = applyType sValue (applyType sAfterKey valueType)
                    let sValueType = unify typeDefs expectedValueType tValue (Ast.spanOfExpr valueExpr)

                    sAcc <- compose sValueType (compose sValue sAfterKey)
                | MESpread spreadExpr ->
                    let envForSpread = applyEnv sAcc env
                    let sSpread, tSpread, _ = inferExpr telemetry typeDefs constructors scope envForSpread spreadExpr
                    let expectedSpreadType = TMap (applyType sSpread (applyType sAcc keyType), applyType sSpread (applyType sAcc valueType))
                    let sSpreadMap = unify typeDefs (applyType sSpread tSpread) expectedSpreadType (Ast.spanOfExpr spreadExpr)
                    sAcc <- compose sSpreadMap (compose sSpread sAcc)

            ensureSupportedMapKeyType (applyType sAcc keyType)
            let tRes = TMap (applyType sAcc keyType, applyType sAcc valueType)
            sAcc, tRes, asTyped telemetry expr tRes
        | ERecordUpdate (baseExpr, updates, span) ->
            let sInitial, tBase, _ = inferExpr telemetry typeDefs constructors scope env baseExpr
            let sBase =
                match applyType sInitial tBase with
                | TRecordShape (id, fields, _) -> compose (Map.ofList [id, TRecordShape(id, fields, true)]) sInitial
                | _ -> sInitial
            let receiver = applyType sBase tBase
            match env.MemberProbe |> Option.bind (fun probe -> probe receiver expr) with
            | Some _ ->
                // The host will lower the update to ordinary typed calls. Visit
                // the RHS expressions now to discover any nested selections.
                let mutable subst = sBase
                for _, value in updates do
                    let next, _, _ = inferExpr telemetry typeDefs constructors scope (applyEnv subst env) value
                    subst <- compose next subst
                subst, receiver, asTyped telemetry expr receiver
            | None ->
                let baseFields =
                    match applyType sBase tBase |> Types.expand typeDefs with
                    | TRecord fields
                    | TRecordShape (_, fields, _) -> fields
                    | TNamed name ->
                        match typeDefs.TryFind name with
                        | Some (TRecord fields) -> fields
                        | Some (THostManaged _) -> raise (TypeException { Message = $"Host-managed type '{name}' cannot be updated"; Span = span })
                        | _ -> raise (TypeException { Message = "Record update requires a record value"; Span = span })
                    | _ -> raise (TypeException { Message = "Record update requires a record value"; Span = span })
                let mutable sAcc = sBase
                for (name, valueExpr) in updates do
                    let expectedFieldType =
                        match baseFields.TryFind name with
                        | Some t -> t
                        | None when RecordField.storageKey baseFields name <> name ->
                            raise (TypeException { Message = $"Field '{name}' is private"; Span = span })
                        | None -> raise (TypeException { Message = sprintf "Record field '%s' not found" name; Span = Ast.spanOfExpr valueExpr })
                    let envForField = applyEnv sAcc env
                    let sField, tField, _ = inferExpr telemetry typeDefs constructors scope envForField valueExpr
                    let expected = applyType sField (applyType sAcc expectedFieldType)
                    let sEq = unify typeDefs expected tField (Ast.spanOfExpr valueExpr)
                    sAcc <- compose sEq (compose sField sAcc)
                let resultFields = baseFields |> Map.map (fun _ t -> applyType sAcc t)
                let tRes =
                    match applyType sAcc tBase with
                    | TNamed n as named when env.ProtectedRecords.ContainsKey n -> named
                    | TApplied _ as applied -> applied
                    | _ -> TRecord resultFields
                sAcc, tRes, asTyped telemetry expr tRes
        | EStructuralRecordUpdate (baseExpr, updates, span) ->
            let sInitial, tBase, _ = inferExpr telemetry typeDefs constructors scope env baseExpr
            let sBase =
                match applyType sInitial tBase with
                | TRecordShape (id, fields, _) -> compose (Map.ofList [id, TRecordShape(id, fields, true)]) sInitial
                | _ -> sInitial
            let baseFields =
                match applyType sBase tBase |> Types.expand typeDefs with
                | TRecord fields
                | TRecordShape (_, fields, _) -> fields
                | TNamed name ->
                    match typeDefs.TryFind name with
                    | Some (TRecord fields) -> fields
                    | Some (THostManaged _) -> raise (TypeException { Message = $"Host-managed type '{name}' cannot be updated"; Span = span })
                    | _ -> raise (TypeException { Message = "Structural record update requires a record value"; Span = span })
                | _ -> raise (TypeException { Message = "Structural record update requires a record value"; Span = span })
            let mutable sAcc = sBase
            let mutable resultFields = baseFields
            for name, _ in updates do
                if RecordField.storageKey baseFields name <> name then
                    raise (TypeException { Message = $"Field '{name}' is private"; Span = span })
            for (name, valueExpr) in updates do
                let envForField = applyEnv sAcc env
                let sField, tField, _ = inferExpr telemetry typeDefs constructors scope envForField valueExpr
                let tFieldApplied = applyType sField tField
                let expected =
                    match resultFields.TryFind name with
                    | Some existingFieldType -> applyType sField (applyType sAcc existingFieldType)
                    | None -> tFieldApplied
                let sEq = unify typeDefs expected tFieldApplied (Ast.spanOfExpr valueExpr)
                sAcc <- compose sEq (compose sField sAcc)
                resultFields <- resultFields |> Map.add name (applyType sAcc tFieldApplied)
            let fields = resultFields |> Map.map (fun _ t -> applyType sAcc t)
            let tRes =
                match applyType sAcc tBase with
                | (TNamed n | TApplied(n,_)) as original when env.ProtectedRecords.ContainsKey n ->
                    if fields.Count = baseFields.Count then original
                    else
                        // A structural extension has no declared name. Retain the
                        // storage keys so returning it cannot expose private fields.
                        fields |> Map.toList |> List.map (fun (k,v) -> fieldKey env.ProtectedRecords.[n] k,v) |> Map.ofList |> TRecord
                | _ -> TRecord fields
            sAcc, tRes, asTyped telemetry expr tRes
        | EFieldGet (target, fieldName, span) ->
            let inferRecordField s1 tTarget =
                match applyType s1 tTarget |> Types.expand typeDefs with
                | TRecordShape (id, fields, constructible) ->
                    match fields.TryFind fieldName with
                    | Some tField -> s1, tField
                    | None ->
                        let tField = Types.freshVar()
                        let s = compose (Map.ofList [id, TRecordShape(id, fields.Add(fieldName, tField), constructible)]) s1
                        s, tField
                | TRecord fields
                | THostManaged (_, fields) ->
                    match fields.TryFind fieldName with
                    | Some tField -> s1, tField
                    | None when RecordField.storageKey fields fieldName <> fieldName ->
                        raise (TypeException { Message = $"Field '{fieldName}' is private"; Span = span })
                    | None -> raise (TypeException { Message = sprintf "Record field '%s' not found" fieldName; Span = span })
                | TNamed name ->
                    match typeDefs.TryFind name with
                    | Some (TRecord fields)
                    | Some (THostManaged (_, fields)) ->
                        match fields.TryFind fieldName with
                        | Some tField -> s1, tField
                        | None -> raise (TypeException { Message = sprintf "Record field '%s' not found" fieldName; Span = span })
                    | _ -> raise (TypeException { Message = "Field access requires a record value"; Span = span })
                | TVar _ as tv ->
                    let tField = Types.freshVar()
                    let shape =
                        match Types.freshVar() with
                        | TVar id -> TRecordShape(id, Map.ofList [fieldName, tField], false)
                        | _ -> failwith "Expected type variable"
                    let sField = unify typeDefs tv shape span
                    let s = compose sField s1
                    s, applyType s tField
                | _ -> raise (TypeException { Message = "Field access requires a record value"; Span = span })

            let inferMember () =
                let s1, tTarget, _ = inferExpr telemetry typeDefs constructors scope env target
                let receiver = applyType s1 tTarget
                match tryMember env receiver fieldName with
                | None ->
                    match env.CallProbe, env.MemberProbe, receiver with
                    | Some observe, Some _, TVar _ ->
                        let root,count = env.CallOrigin target
                        observe root count UnresolvedMember
                    | _ -> ()
                    match env.MemberProbe |> Option.bind (fun probe -> probe receiver expr) with
                    | Some scheme ->
                        let t = instantiate scheme
                        s1, t, asTyped telemetry expr t
                    | None ->
                        match env.CallProbe,receiver with
                        | Some observe,TFun _ ->
                            let root,count = env.CallOrigin target
                            observe root count (FunctionMember span)
                        | _ -> ()
                        let sField, tField = inferRecordField s1 tTarget
                        sField, tField, asTyped telemetry expr tField
                | Some memberInfo ->
                    match Types.expand typeDefs receiver with
                    | TRecord fields | THostManaged(_, fields) when fields.ContainsKey fieldName ->
                        let line = memberInfo.Declaration.Start.Line
                        raise (TypeException { Message = $"Ambiguous member '{fieldName}': both a field and an extension declared at line {line}"; Span = span })
                    | _ -> ()
                    let site =
                        match memberInfo.ReceiverOnly, env.UnitCall with
                        | false, _ -> expr
                        | true, Some (EApply(fn, _, _) as call) when obj.ReferenceEquals(fn, expr) -> call
                        | _ -> raise (TypeException { Message = $"Extension '{fieldName}' requires invocation. Use .{fieldName}()"; Span = span })
                    // The generated call spans the whole selection. Only the
                    // member token belongs to the implementation reference.
                    let start = { span.End with Column = span.End.Column - fieldName.Length }
                    let fn = EVar(memberInfo.Implementation, Span.mk start span.End)
                    let _, signature, _ = inferExpr telemetry typeDefs constructors scope (applyEnv s1 env) fn
                    // Inference visited the receiver first. Restore ordinary call
                    // order for opaque value tracking and the lowered expression.
                    env.Frames[env.Frames.Count - 1].Reverse()
                    let result = Types.freshVar()
                    let s2 = unifyCall env typeDefs signature receiver result span
                    let combined = compose s2 s1
                    let typ = applyType combined result
                    let application = EApply(fn, target, Ast.spanOfExpr site)
                    env.Rewrites[site] <- application
                    combined, typ, asTyped telemetry application typ
            let rec qualifiedTarget = function
                // Env combines runtime data with this reserved runtime operation.
                | EVar ("Env", _) when fieldName="setExitCode" -> Some "Env"
                | EVar (name, _) when not (env.ContainsKey name) -> Some name
                | EFieldGet (parent, name, _) -> qualifiedTarget parent |> Option.map (fun prefix -> prefix + "." + name)
                | _ -> None
            match qualifiedTarget target with
            | Some moduleName ->
                let qualifiedName = $"{moduleName}.{fieldName}"
                match env.TryFind qualifiedName with
                | Some _ when qualifiedName = "Int.convert" || qualifiedName = "Int.tryConvert" ->
                    raise (TypeException { Message = "Integer conversion requires an explicit destination type"; Span = span })
                | Some scheme ->
                    let t, effect = instantiateValue env qualifiedName scheme
                    emptySubst, t, asTyped telemetry expr t |> withOpaqueEffect effect
                | None -> inferMember ()
            | _ -> inferMember ()
        | EIndexGet (target, keyExpr, span) ->
            let s1, tTarget, _ = inferExpr telemetry typeDefs constructors scope env target
            let env2 = applyEnv s1 env
            let s2, tKey, _ = inferExpr telemetry typeDefs constructors scope env2 keyExpr
            let targetType = applyType s2 tTarget
            let keyType = applyType s2 tKey
            match env.CallProbe, env.MemberProbe, targetType with
            | Some observe, Some _, TVar _ ->
                let root,count = env.CallOrigin target
                observe root count UnresolvedMember
            | _ -> ()
            // Imported indexers become calls before final inference. Their
            // getters determine the result, including any nullable projection.
            match env.MemberProbe |> Option.bind (fun probe -> probe targetType expr) with
            | Some scheme ->
                let result = instantiate scheme
                compose s2 s1, result, asTyped telemetry expr result
            | None ->
                match targetType, keyType with
                | TList itemType, _ ->
                    let s3 = unify typeDefs keyType TInt span
                    let s = compose s3 (compose s2 s1)
                    let tRes = TOption (applyType s itemType)
                    s, tRes, asTyped telemetry expr tRes
                | TMap (mapKeyType, valueType), _ ->
                    let s3 = unify typeDefs keyType mapKeyType span
                    let s = compose s3 (compose s2 s1)
                    ensureSupportedMapKeyType typeDefs span (applyType s mapKeyType)
                    let tRes = TOption (applyType s valueType)
                    s, tRes, asTyped telemetry expr tRes
                | TVar _, TInt ->
                    let itemType = Types.freshVar()
                    let s3 = unify typeDefs targetType (TList itemType) span
                    let s = compose s3 (compose s2 s1)
                    let tRes = TOption (applyType s itemType)
                    s, tRes, asTyped telemetry expr tRes
                | TVar _, (TString | TBool | TNamed _) ->
                    let valueType = Types.freshVar()
                    ensureSupportedMapKeyType typeDefs span keyType
                    let s3 = unify typeDefs targetType (TMap (keyType, valueType)) span
                    let s = compose s3 (compose s2 s1)
                    let tRes = TOption (applyType s valueType)
                    s, tRes, asTyped telemetry expr tRes
                | TVar _, TVar _ ->
                    raise (TypeException { Message = "Ambiguous index access: annotate the list or map target"; Span = span })
                | _ ->
                    let expectedKind =
                        match keyType with
                        | TInt -> "list"
                        | TString -> "map"
                        | _ -> "list or map"

                    raise (TypeException { Message = $"Index access requires a {expectedKind} target with a compatible index type"; Span = span })
        | EComplement(item,span) ->
            let s,t,_ = inferExpr telemetry typeDefs constructors scope env item
            let constraintSubst,result = constrainBitwise typeDefs (applyType s t) span
            compose constraintSubst s, result, asTyped telemetry expr result
        | EBinOp (op, a, b, span) ->
            match op with
            | "|>" ->
                let s1, tLeft, _ = inferExpr telemetry typeDefs constructors scope env a
                let env2 = applyEnv s1 env
                let s2, tRight, _ = inferExpr telemetry typeDefs constructors scope env2 b
                let tv = Types.freshVar()
                let s3 = checkApplication env typeDefs b a (applyType s2 tRight) (applyType s2 tLeft) tv span
                let combined = compose s3 (compose s2 s1)
                let keySubst = constrainMapKeyTypes typeDefs span (applyType combined (TFun(tLeft, tv)))
                let s = compose keySubst combined
                let tRes = applyType s tv
                s, tRes, asTyped telemetry expr tRes
            | "::" ->
                let s1, tHead, _ = inferExpr telemetry typeDefs constructors scope env a
                let env2 = applyEnv s1 env
                let s2, tTail, _ = inferExpr telemetry typeDefs constructors scope env2 b
                let s3 = unify typeDefs (applyType s2 tTail) (TList tHead) span
                let s = compose s3 (compose s2 s1)
                let tRes = applyType s (TList tHead)
                s, tRes, asTyped telemetry expr tRes
            | "@" ->
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env a
                let env2 = applyEnv s1 env
                let s2, t2, _ = inferExpr telemetry typeDefs constructors scope env2 b
                let tv = Types.freshVar()
                let s3 = unify typeDefs (applyType s2 t1) (TList tv) span
                let s4 = unify typeDefs (applyType s3 (applyType s2 t2)) (TList (applyType s3 tv)) span
                let s = compose s4 (compose s3 (compose s2 s1))
                let tRes = TList (applyType s tv)
                s, tRes, asTyped telemetry expr tRes
            | _ ->
                let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env a
                let env2 = applyEnv s1 env
                let s2, t2, _ = inferExpr telemetry typeDefs constructors scope env2 b
                let s3 = unify typeDefs (applyType s2 t1) t2 span
                let t = applyType s3 t2
                let sOp, resultType =
                    match op with
                    | "+" | "-" | "*" | "/" ->
                        constrainNumeric typeDefs t span
                    | "%" ->
                        match t with
                        | TBounded _ | TIntegerLiteral _ -> emptySubst, t
                        | _ -> unify typeDefs t TInt span, TInt
                    | "=" ->
                        let rec containsNative seen = function
                            | TNamed n when not (Set.contains n seen) ->
                                (Types.isDotNetName n && not (Types.isEnumName n)) || (typeDefs.TryFind n |> Option.exists (containsNative (Set.add n seen)))
                            | THostManaged(n,_) -> (Types.isDotNetName n && not (Types.isEnumName n))
                            | TList t | TOption t | TMap(_,t) -> containsNative seen t
                            | TTuple items -> List.exists (containsNative seen) items
                            | TRecord fields -> fields |> Map.exists (fun _ -> containsNative seen)
                            | TUnion(_,cases) -> cases |> Map.exists (fun _ -> Option.exists (containsNative seen))
                            | _ -> false
                        if containsNative Set.empty t then
                            raise (TypeException { Message = "CLR objects do not support structural equality. Compare their properties explicitly."; Span = span })
                        emptySubst, TBool
                    | "<" | ">" | "<=" | ">=" ->
                        let constraintSubst, _ = constrainNumeric typeDefs t span
                        constraintSubst, TBool
                    | "&&&" | "|||" | "^^^" -> constrainBitwise typeDefs t span
                    | "&&" | "||" -> unify typeDefs t TBool span, TBool
                    | _ -> raise (TypeException { Message = sprintf "Unknown operator %s" op; Span = span })
                let s = compose sOp (compose s3 (compose s2 s1))
                s, resultType, asTyped telemetry expr resultType
        | ESome (value, _) ->
            let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env value
            s1, TOption t1, asTyped telemetry expr (TOption t1)
        | ENone _ ->
            let tv = Types.freshVar()
            emptySubst, TOption tv, asTyped telemetry expr (TOption tv)
        | ECons (head, tail, span) ->
            let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env head
            let env2 = applyEnv s1 env
            let s2, t2, _ = inferExpr telemetry typeDefs constructors scope env2 tail
            let s3 = unify typeDefs (applyType s2 t2) (TList t1) span
            let s = compose s3 (compose s2 s1)
            let tRes = applyType s (TList t1)
            s, tRes, asTyped telemetry expr tRes
        | EAppend (a, b, span) ->
            let s1, t1, _ = inferExpr telemetry typeDefs constructors scope env a
            let env2 = applyEnv s1 env
            let s2, t2, _ = inferExpr telemetry typeDefs constructors scope env2 b
            let tv = Types.freshVar()
            let s3 = unify typeDefs (applyType s2 t1) (TList tv) span
            let s4 = unify typeDefs (applyType s3 (applyType s2 t2)) (TList (applyType s3 tv)) span
            let s = compose s4 (compose s3 (compose s2 s1))
            let tRes = TList (applyType s tv)
            s, tRes, asTyped telemetry expr tRes

    let private envFromExterns (externs: ExternalFunction list) : Map<string, Scheme> =
        externs
        |> List.fold (fun acc ext -> acc.Add(ext.Name, ext.Scheme)) BuiltinSignatures.builtinSchemes

    let private patternBindingNames (pat: Pattern) : string list =
        let rec loop acc pattern =
            match pattern with
            | PWildcard _
            | PLiteral _
            | PNil _
            | PNone _
            | PFlagExpression _ | PTypeRef _ -> acc
            | PVar (name, _) -> name :: acc
            | PCons (head, tail, _) -> loop (loop acc head) tail
            | PTuple (items, _) -> items |> List.fold loop acc
            | PRecord (fields, _) -> fields |> List.fold (fun state (_, p) -> loop state p) acc
            | PMap (clauses, tailPattern, _) ->
                let withClauses =
                    clauses
                    |> List.fold (fun state (k, v) -> loop (loop state k) v) acc
                match tailPattern with
                | Some tail -> loop withClauses tail
                | None -> withClauses
            | PSome (inner, _) -> loop acc inner
            | PUnionCase (_, _, payload, _) ->
                match payload with
                | Some inner -> loop acc inner
                | None -> acc
        loop [] pat

    let rec private unwrapStatementAttributes statement =
        match statement with
        | SAttributed(attributes, inner, _) ->
            let nested, unwrapped = unwrapStatementAttributes inner
            attributes @ nested, unwrapped
        | value -> [], value

    let private unwrapProgramAttributes (program: Program) =
        program |> List.map unwrapStatementAttributes |> List.unzip

    let private topLevelBindingNames (program: Program) : string list =
        program
        |> List.collect (fun statement ->
            let attributes, inner = unwrapStatementAttributes statement
            let ordinary name args =
                if (Ast.extensionName attributes args).IsSome then None else Some name
            match inner with
            | SLet(name, args, _, _, _, _, _) -> ordinary name args |> Option.toList
            | SLetPattern(pat, _, _, _) -> patternBindingNames pat
            | SLetRecGroup(bindings, _, _) -> bindings |> List.choose (fun (name, args, _, _, _) -> ordinary name args)
            | _ -> [])

    /// Checks and materializes data syntax without invoking the evaluator or any host function.
    let resolveStaticMetadata (typeDefs: Map<string, Type>) span data : Type * Value =
        let mutable currentSpan = span
        let mutable substitution = emptySubst
        let constrain left right =
            substitution <- compose (unify typeDefs (applyType substitution left) (applyType substitution right) currentSpan) substitution
        let fail message = raise (TypeException { Message = message; Span = currentSpan })
        let rec resolve = function
            | SDLocated(data, location) ->
                let previous = currentSpan
                currentSpan <- location
                let result = resolve data
                currentSpan <- previous
                result
            | SDLiteral(LEnum _) -> invalidOp "Enum literals are not attribute data."
            | SDLiteral(LInt n) -> TInt, VInt n
            | SDLiteral(LFloat n) -> TFloat, VFloat n
            | SDLiteral(LString s) -> TString, VString s
            | SDLiteral(LBool b) -> TBool, VBool b
            | SDUnit -> TUnit, VUnit
            | SDList items ->
                let elementType = Types.freshVar()
                let values = items |> List.map (fun item ->
                    let typ, value = resolve item
                    constrain elementType typ
                    value)
                TList elementType, VList values
            | SDTuple items ->
                let types, values = items |> List.map resolve |> List.unzip
                TTuple types, VTuple values
            | SDRecord fields ->
                let resolved = fields |> List.map (fun (name, item) -> name, resolve item)
                TRecord(resolved |> List.map (fun (name, (typ, _)) -> name, typ) |> Map.ofList),
                VRecord(resolved |> List.map (fun (name, (_, value)) -> name, value) |> Map.ofList)
            | SDConstructor("None", None) -> TOption(Types.freshVar()), VOption None
            | SDConstructor("Some", Some payload) ->
                let typ, value = resolve payload
                TOption typ, VOption(Some value)
            | SDConstructor(name, payload) ->
                let candidates =
                    typeDefs |> Map.toList |> List.collect (fun (typeName, definition) ->
                        match Types.definitionBody definition with
                        | TUnion(_, cases) ->
                            cases |> Map.toList |> List.choose (fun (caseName, casePayload) ->
                                if name = caseName || name = typeName + "." + caseName then
                                    Some(typeName, definition, caseName, casePayload)
                                else None)
                        | _ -> [])
                match candidates with
                | [typeName, definition, caseName, expected] ->
                    let replacements, result =
                        match definition with
                        | TGenericDefinition(parameters, _) ->
                            let arguments = parameters |> List.map (fun _ -> Types.freshVar())
                            Map.ofList(List.zip parameters arguments), TApplied(typeName, arguments)
                        | _ -> Map.empty, TNamed typeName
                    match expected, payload with
                    | None, None -> result, VUnionCase(typeName, caseName, None)
                    | Some expected, Some payload ->
                        let typ, value = resolve payload
                        constrain typ (Types.substitute replacements expected)
                        result, VUnionCase(typeName, caseName, Some value)
                    | _ -> fail $"Invalid payload for metadata union case '{name}'"
                | [] -> fail $"Export metadata constructor '{name}' is not a union case"
                | _ -> fail $"Ambiguous metadata union case '{name}'; qualify it with its type name"
        let typ, value = resolve data
        applyType substitution typ, value

    let rec private localView = function
        | TGenericDefinition(ids, body) -> TGenericDefinition(ids, localView body)
        | TRecord fields -> fields |> Map.toList |> List.map (fun (k,v) -> RecordField.sourceName k,v) |> Map.ofList |> TRecord
        | other -> other

    // A module sees its own field labels. Outside it the storage labels cannot
    // satisfy source-level shape constraints or be forged by a record literal.
    let private moduleDefinitions (decls: Map<string, TypeDef>) definitions file =
        definitions |> Map.map (fun name typ ->
            match decls.TryFind name with
            | Some d when d.IsPrivate && d.Span.Start.File <> file -> inaccessibleType
            | Some d when d.Span.Start.File = file && not d.PrivateFields.IsEmpty -> localView typ
            | _ -> typ)

    let private checkSignature (decls: Map<string, TypeDef>) =
        let checkName (span: Span) allowLocal name =
            match decls.TryFind name with
            | Some d when d.IsPrivate && (not allowLocal || d.Span.Start.File <> span.Start.File) ->
                raise (TypeException { Message = $"Private type '{name}' cannot be used here"; Span = span })
            | _ -> ()
        let rec check span allowLocal typ =
            let visit = check span allowLocal
            match typ with
            | TNamed name -> checkName span allowLocal name
            | TBounded range -> Option.iter (checkName span allowLocal) range.Name
            | TApplied(name, args) -> checkName span allowLocal name; List.iter visit args
            | TTuple items -> List.iter visit items
            | TList item | TTask item | TOption item | TGenericDefinition(_,item) -> visit item
            | TFun(a,b) | TMap(a,b) -> visit a; visit b
            | TRecord fields | TRecordShape(_,fields,_) -> Map.iter (fun _ -> visit) fields
            | TUnion(name,_) -> checkName span allowLocal name
            | _ -> ()
        check

    let private checkVisibility decls (definitions: Map<string, Type>) (attributes: Attribute list list) (typed: ResizeArray<TypedStmt>) =
        let check = checkSignature decls
        for attrs, statement in Seq.zip attributes typed do
            let hidden = attrs |> List.exists (fun a -> a.Name = "private")
            match statement with
            | TSLet(_,_,typ,_,_,span) | TSBackendImport(_,typ,_,span) -> check span hidden typ
            | TSLetRecGroup(items,_,span) -> items |> List.iter (fun (_,_,typ,_) -> check span hidden typ)
            | TSLetPattern(_,_,bindings,_,span) -> bindings |> Map.iter (fun _ -> check span hidden)
            | TSType d ->
                match Types.definitionBody definitions.[d.Name] with
                | TRecord fields ->
                    for KeyValue(field, typ) in fields do
                        check d.Span (d.IsPrivate || RecordField.isPrivate field) typ
                | TUnion(_, cases) ->
                    for KeyValue(_, payload) in cases do Option.iter (check d.Span d.IsPrivate) payload
                | _ -> ()
            | TSExpr _ -> ()

    let private mapTypedExpressions annotate program =
        program |> List.map (function
            | TSLet(name, value, typ, recursive, exported, span) -> TSLet(name, annotate value, typ, recursive, exported, span)
            | TSLetPattern(pattern, value, bindings, exported, span) -> TSLetPattern(pattern, annotate value, bindings, exported, span)
            | TSLetRecGroup(bindings, exported, span) ->
                TSLetRecGroup(bindings |> List.map (fun (name, value, typ, at) -> name, annotate value, typ, at), exported, span)
            | TSExpr value -> TSExpr { value with Expr = annotate value.Expr }
            | statement -> statement)

    let private mapExpressionChildren = CallArguments.mapExpressionChildren

    // The compiler consumes the resolved tree. Keep interpreter evidence on its
    // copy of the AST so closures retain it across tasks and REPL submissions.
    let private annotateEvaluation (expressions: ResolvedExpressionType list) (program: TypedProgram) =
        let records = program |> List.choose (function TSType d when not d.PrivateFields.IsEmpty -> Some(d.Name,d) | _ -> None) |> Map.ofList
        let types = expressions |> List.map (fun item -> item.Expr, item.Type) |> Map.ofList
        let keyFor expr =
            match types.TryFind expr with
            | Some(TNamed name) | Some(TApplied(name,_)) ->
                records.TryFind name |> Option.map fieldKey |> Option.defaultValue id
            | _ -> id
        let rec annotate expr =
            let typ = Map.tryFind expr types
            let mapped =
                match expr with
                | ELambda(parameter, body, span) ->
                    let body = annotate body
                    let body =
                        match typ with
                        | Some signature when not (Types.ftvType signature).IsEmpty -> EClosureSignature(body, signature)
                        | _ -> body
                    ELambda(parameter, body, span)
                | ETypeApply _ -> expr
                | ELetRecGroup(bindings, body, span) ->
                    let bindings =
                        bindings |> List.map (fun (name, parameters, result, value, at) ->
                            let lambda = List.foldBack (fun parameter inner -> ELambda(parameter, inner, at)) parameters value
                            name, [], result, annotate lambda, at)
                    ELetRecGroup(bindings, annotate body, span)
                | EFieldGet(value, field, span) ->
                    // Keep qualified lookup paths intact.
                    let rec qualified = function EVar _ -> true | EFieldGet(parent, _, _) -> qualified parent | _ -> false
                    EFieldGet((if qualified value then value else annotate value), field, span)
                | _ -> mapExpressionChildren keyFor annotate expr
            match mapped, typ with
            | ELiteral(LInt _, _), Some (TBounded _ as t) -> EEvaluationType(mapped, t)
            | ELambda _, _ -> mapped
            | _, Some (TFun _ as signature) -> EEvaluationType(mapped, signature)
            | _ -> mapped
        mapTypedExpressions annotate program

    // Each file owns its own member table. The ordinary environment only
    // stores unspellable implementation names, even for public members.
    type private MemberScope() =
        let mutable tables : Map<string option, Map<Type * string, ExtensionMember>> = Map.empty
        let mutable origins = Map.empty
        let mutable nextId = 0
        let table file = tables |> Map.tryFind file |> Option.defaultValue Map.empty
        let add file key implementation = tables <- tables.Add(file, (table file).Add(key, implementation))
        member _.ForFile file = table file

        member _.Prepare (definitions: Map<string, Type>) (constructors: Map<string, ConstructorSig>) (attrs: Attribute list) stmt =
            let pending = ResizeArray<_>()
            let prepare name (args: Param list) body (span: Span) =
                match Ast.extensionName attrs args with
                | None -> name
                | Some memberName ->
                    let first = args.Head
                    let receiver =
                        match first.Annotation, body with
                        | Some tref, _ -> scopedAnnotation (AnnotationScope()) definitions first.Span tref
                        | None, EMatch(_, [PUnionCase(qualifier, caseName, _, _), _, _, _], _) ->
                            let key = match qualifier with Some q -> q + "." + caseName | None -> caseName
                            match constructors.TryFind key with
                            | Some signature -> signature.Result
                            | None -> raise (TypeException { Message = $"Unknown union case '{key}'"; Span = first.Span })
                        | _ -> raise (TypeException { Message = "Expected an explicitly typed receiver or a union parameter"; Span = first.Span })
                    match receiver with
                    | TVar _ | TBitwise _ | TNumeric _ ->
                        raise (TypeException { Message = "An extension requires a concrete receiver type"; Span = first.Span })
                    | _ -> ()
                    let key = receiverKey receiver, memberName
                    let owner = span.Start.File
                    let display = Types.typeToString receiver + "." + memberName
                    nextId <- nextId + 1
                    let info =
                        { Implementation = $"#this#{nextId}#{memberName}"
                          ReceiverOnly = args.Length = 1
                          Declaration = span }
                    pending.Add(fun () ->
                        match (table owner).TryFind key with
                        | Some previous when previous.Declaration.Start.File = owner ->
                            raise (TypeException { Message = $"Duplicate extension '{display}' (first declared at line {previous.Declaration.Start.Line})"; Span = span })
                        | _ -> add owner key info
                        if not (attrs |> List.exists (fun a -> a.Name = "private")) then
                            for edge in attrs do
                                if edge.Name = Ast.importedByAttribute then
                                    let importer = edge.Span.Start.File
                                    match (table importer).TryFind key with
                                    | Some previous when previous.Implementation = info.Implementation -> ()
                                    | Some _ ->
                                        let original = Map.find (importer, key) origins
                                        let earlier, later = min original edge.Span, max original edge.Span
                                        raise (TypeException { Message = $"Conflicting imports for extension '{display}' (first imported at line {earlier.Start.Line})"; Span = later })
                                    | None ->
                                        origins <- Map.add (importer, key) edge.Span origins
                                        add importer key info)
                    info.Implementation
            let rewritten, recursive =
                match stmt with
                | SLet(name, args, result, body, recursive, exported, span) ->
                    let binding = prepare name args body span
                    SLet(binding, args, result, body, recursive, exported && binding = name, span), recursive
                | SLetRecGroup(bindings, exported, span) ->
                    let items = bindings |> List.map (fun (n, ps, t, e, at) -> prepare n ps e at, ps, t, e, at)
                    SLetRecGroup(items, exported && pending.Count = 0, span), true
                | _ -> stmt, false
            let publish () = for commit in pending do commit()
            if recursive then publish()
            rewritten, (fun () -> if not recursive then publish())

    let private rewriteApplications (rewrites: System.Collections.Generic.Dictionary<Expr, Expr>) typed (expressions: ResolvedExpressionType list) =
        if rewrites.Count = 0 then typed, expressions
        else
            // Share the rewritten nodes with expression telemetry used by HIR.
            let cache = System.Collections.Generic.Dictionary<Expr, Expr>(HashIdentity.Reference)
            let rec rewrite expr =
                match cache.TryGetValue expr with
                | true, result -> result
                | _ ->
                    let node = match rewrites.TryGetValue expr with true, replacement -> replacement | _ -> expr
                    let result = mapExpressionChildren (fun _ -> id) rewrite node
                    cache[expr] <- result
                    result
            mapTypedExpressions rewrite typed, expressions |> List.map (fun item -> { item with Expr = rewrite item.Expr })

    let private inferProgramWithExternsRawAndLocals memberProbe callProbe (captureTelemetry: bool) (registration: ExtensionRegistration) (program: Program) : TypedProgram * LocalVariableTypeInfo list * ResolvedExpressionType list =
        let program = if Option.isSome callProbe then program else CallArguments.lower program
        let attributes, program = unwrapProgramAttributes program
        let externs = registration.Functions
        let hostDefinitions =
            try HostInterop.typeDefinitions registration (program |> List.choose (function SType d -> Some d.Name | _ -> None))
            with EvalException error -> raise (TypeException { Message = error.Message; Span = error.Span })
        let decls =
            (BuiltinTypes.typeDefs |> List.map (fun d -> d.Name, d))
            @ (program |> List.choose (function | SType d -> Some (d.Name, d) | _ -> None))
            |> Map.ofList
        let uniqueNames =
            program |> List.choose (function SType d when d.Bounds.IsSome || d.RecursiveGroup.IsSome -> Some d.Name | _ -> None) |> Set.ofList
        if not uniqueNames.IsEmpty then
            let mutable seen = Set.empty
            for statement in program do
                match statement with
                | SType d when uniqueNames.Contains d.Name ->
                    if Set.contains d.Name seen then
                        raise (TypeException { Message = $"Duplicate type declaration '{d.Name}'"; Span = d.Span })
                    seen <- Set.add d.Name seen
                | _ -> ()
        let scriptDefinitions = scriptTypeDefinitions hostDefinitions decls
        let typeDefs =
            Map.fold (fun acc name typ -> Map.add name typ acc) scriptDefinitions hostDefinitions

        let protectedRecords = decls |> Map.filter (fun _ d -> d.IsPrivate || not d.PrivateFields.IsEmpty)
        let restricted = not protectedRecords.IsEmpty
        let isPrivateBinding (attrs: Attribute list) = attrs |> List.exists (fun a -> a.Name = "private")
        let scopeImports = restricted || List.exists isPrivateBinding attributes
        let definitionsFor file = if restricted then moduleDefinitions decls typeDefs file else typeDefs
        for attribute in List.concat attributes do
            attribute.Metadata |> Option.iter (fun data ->
                let typ, _ = resolveStaticMetadata (definitionsFor attribute.Span.Start.File) attribute.Span data
                if restricted then checkSignature decls attribute.Span false typ)

        let constructors =
            Map.toList hostDefinitions @ Map.toList scriptDefinitions
            |> List.collect (fun (typeName, definition) ->
                let parameters, result =
                    match definition with
                    | TGenericDefinition (parameters, _) ->
                        parameters, TApplied (typeName, List.map TVar parameters)
                    | _ -> [], TNamed typeName
                match Types.definitionBody definition with
                | TUnion (_, cases) ->
                    cases |> Map.toList |> List.collect (fun (caseName, payload) ->
                        let info = { Result = result; Payload = payload; Parameters = parameters }
                        [ if not (decls.TryFind typeName |> Option.exists _.QualifiedCasesOnly) then caseName, info
                          $"{typeName}.{caseName}", info ])
                | _ -> [])
            |> Map.ofList

        let constructorSchemes =
            constructors
            |> Map.toList
            |> List.map (fun (caseName, signature) ->
                let typ = signature.Payload |> Option.map (fun payload -> TFun (payload, signature.Result)) |> Option.defaultValue signature.Result
                caseName, Forall (signature.Parameters, typ))

        let initialSchemes =
            (envFromExterns externs, constructorSchemes)
            ||> List.fold (fun acc (name, scheme) -> acc.Add(name, scheme))
        // Union constructors wrap their payload without invoking a factory it
        // contains. Store the proof on the binding so ordinary shadowing removes
        // it through InferenceEnv.Add, just like other forwarding functions.
        let constructorEffects =
            constructors
            |> Map.toList
            |> List.choose (fun (name, signature) ->
                signature.Payload |> Option.map (fun _ -> name, { noOpaque with FactoryDelay = Some 0 }))
            |> Map.ofList
        // A host can manufacture a value whose type is fixed only by a later
        // use. Keep those result variables weak once the call has executed.
        // The function itself remains polymorphic across independent calls.
        let hostEffects =
            externs |> List.fold (fun effects ext ->
                let (Forall(variables, signature)) = ext.Scheme
                let rec resultVariables arity typ =
                    match arity, typ with
                    | 0, _ -> Types.ftvType typ
                    | n, TFun(arg, rest) -> Set.difference (resultVariables (n-1) rest) (Types.ftvType arg)
                    | _ -> Set.empty
                if variables.IsEmpty || ext.Name = JsonDeserialization.name then effects
                else
                    let produced = resultVariables ext.Arity signature
                    if produced.IsEmpty then effects
                    else
                        let effect =
                            if ext.Arity = 0 then { noOpaque with Live = produced }
                            else { noOpaque with Latent = Map.ofList [ext.Arity, produced] }
                        Map.add ext.Name effect effects) constructorEffects
        let members = MemberScope()
        let rewrites = System.Collections.Generic.Dictionary<Expr, Expr>(HashIdentity.Reference)
        let mutable env =
            { Members = Map.empty
              MemberProbe = memberProbe
              CallProbe = callProbe
              CallOrigins = Map.empty
              Rewrites = rewrites
              UnitCall = None
              CanonicalDefinitions = typeDefs
              ProtectedRecords = protectedRecords
              Schemes = initialSchemes
              OpenSchemes = Map.filter (fun _ -> needsSubstitution) initialSchemes
              OpaqueEffects = hostEffects
              Frames = ResizeArray() }

        // REPL submissions and host signatures can carry ranges without a
        // declaration in the current syntax tree.
        let contextual =
            Ast.usesIntegerRanges program
            || hostDefinitions |> Map.exists (fun _ -> Types.containsRange)
            || externs |> List.exists (fun ext -> let (Forall(_,t)) = ext.Scheme in Types.containsRange t)
        let telemetry =
            if captureTelemetry || contextual then Some(createTelemetry contextual)
            else None

        let typed = ResizeArray<TypedStmt>()
        // Subsequent top-level uses can constrain weak type variables of earlier
        // values. Preserve those resolutions in the typed program used by backends.
        let mutable weakVariables = Types.ftvEnv env.OpenSchemes
        let mutable laterSubstitutions = emptySubst
        let remember scheme =
            weakVariables <- Set.union weakVariables (Types.ftvScheme scheme)
            scheme
        let retainSubstitution substitution =
            let relevant =
                weakVariables |> Seq.choose (fun id ->
                    if Map.containsKey id substitution then Some (id, applyType substitution (TVar id))
                    else None)
                |> Map.ofSeq
            if not relevant.IsEmpty then
                weakVariables <- relevant |> Map.fold (fun variables id typ ->
                    Set.union (Set.remove id variables) (Types.ftvType typ)) weakVariables
                laterSubstitutions <- compose relevant laterSubstitutions
        try
            let mutable currentFile = None
            let mutable privateNames = Set.empty
            let mutable scopedDefinitions = typeDefs
            let mutable scopedConstructors = constructors
            for i, (attrs, stmt) in List.zip attributes program |> List.indexed do
                let file = (Ast.spanOfStmt stmt).Start.File
                if scopeImports && currentFile <> Some file then
                    currentFile <- Some file
                    scopedDefinitions <- definitionsFor file
                    let visibleCase _ (signature: ConstructorSig) =
                        match signature.Result with
                        | TNamed n | TApplied(n,_) -> scopedDefinitions.TryFind n <> Some inaccessibleType
                        | _ -> true
                    scopedConstructors <- constructors |> Map.filter visibleCase
                    let hidden = constructors |> Map.fold (fun names name _ ->
                        if scopedConstructors.ContainsKey name then names else Set.add name names) privateNames
                    let withoutHidden map = Set.fold (fun state name -> Map.remove name state) map hidden
                    env <- { env with Schemes = withoutHidden env.Schemes
                                      OpenSchemes = withoutHidden env.OpenSchemes
                                      OpaqueEffects = withoutHidden env.OpaqueEffects }
                    for name, scheme in constructorSchemes do
                        if scopedConstructors.ContainsKey name && not (env.ContainsKey name) then env <- env.Add(name, scheme)
                    privateNames <- Set.empty
                let stmt, publish =
                    if attrs |> List.exists (fun a -> a.Name = Ast.receiverAttribute) then
                        members.Prepare scopedDefinitions scopedConstructors attrs stmt
                    else stmt, ignore
                env <- { env with Members = members.ForFile file }
                if isPrivateBinding attrs then
                    match stmt with
                    | SBackendImport(name,_,_,_) -> privateNames <- Set.add name privateNames
                    | _ -> privateNames <- Set.union privateNames (Set.ofList (topLevelBindingNames [stmt]))
                let unify definitions = unifyWithShapes env.CanonicalDefinitions (Types.expand definitions)
                let typeDefs = scopedDefinitions
                let constructors = scopedConstructors
                let returnType valueScope span tref =
                    let result = scopedAnnotation valueScope typeDefs span tref
                    if restricted then checkSignature decls span (isPrivateBinding attrs) result
                    result
                let scope = AnnotationScope()
                let expressionStartIndex =
                    match telemetry with
                    | Some t -> t.ExpressionTypes.Count
                    | None -> 0
                match stmt with
                | SType def ->
                    typed.Add(TSType def)
                | SNuGetImport (_, _, span)
                | SDotNetImport (_, _, span) ->
                    raise (TypeException { Message = "This host does not enable direct .NET imports."; Span = span })
                | SImport (_, _, span) ->
                    raise (TypeException { Message = "'import' must be resolved before type inference"; Span = span })
                | SAttributed(_, _, span) ->
                    raise (TypeException { Message = "Attributed statements must be normalized before type inference"; Span = span })
                | SBackendImport(name, signature, import, span) ->
                    let importedType = annotationTypeFromRef typeDefs span signature
                    match importedType with
                    | TFun _ ->
                        env <- env.Add(name, remember (Forall([], importedType)))
                        typed.Add(TSBackendImport(name, importedType, import, span))
                    | _ -> raise (TypeException { Message = "Backend imports require a complete function signature"; Span = span })
                | SLet(name, args, returnAnnotation, expr, isRec, isExported, span) ->
                    let valueScope, explicitParameters, returnAnnotation = bindingScope scope returnAnnotation
                    let exprVal = Seq.foldBack (fun arg acc -> ELambda(arg, acc, span)) args expr
                    let startIndex =
                        match telemetry with
                        | Some t -> t.LocalVariableTypes.Count
                        | None -> 0

                    if isRec then
                        let tv = Types.freshVar()
                        let envRec = env.Add(name, Forall([], tv))
                        let s1, t1, valueInfo = inferExpr telemetry typeDefs constructors valueScope envRec exprVal
                        let s2 = unify typeDefs (applyType s1 tv) t1 span
                        let sRet =
                            match returnAnnotation with
                            | Some tref ->
                                let expectedReturn = returnType valueScope span tref
                                let inferredReturn = functionReturnType args.Length (applyType s2 t1)
                                unify typeDefs inferredReturn expectedReturn span
                            | None -> emptySubst
                        let s = compose sRet (compose s2 s1) |> defaultIntegers telemetry t1
                        applySubstToCapturedLocals telemetry startIndex s
                        applySubstToCapturedExpressions telemetry expressionStartIndex s
                        retainSubstitution s
                        let env' = applyEnv s env
                        let inferred = applyType s t1
                        validateMapKeyTypes typeDefs span inferred
                        let scheme =
                            generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect s) (fun typ -> generalizeBinding scope env'.OpenSchemes s explicitParameters typ span) inferred
                        env <- env'.AddValue(name, remember scheme, effectOf valueInfo |> applyOpaqueEffect s)
                        typed.Add(TSLet(name, exprVal, inferred, true, isExported, span))
                    else
                        let s1, t1, valueInfo = inferExpr telemetry typeDefs constructors valueScope env exprVal
                        let sRet =
                            match returnAnnotation with
                            | Some tref ->
                                let expectedReturn = returnType valueScope span tref
                                let inferredReturn = functionReturnType args.Length (applyType s1 t1)
                                unify typeDefs inferredReturn expectedReturn span
                            | None -> emptySubst
                        let s = compose sRet s1 |> defaultIntegers telemetry t1
                        applySubstToCapturedLocals telemetry startIndex s
                        applySubstToCapturedExpressions telemetry expressionStartIndex s
                        retainSubstitution s
                        let env' = applyEnv s env
                        let inferred = applyType s t1
                        validateMapKeyTypes typeDefs span inferred
                        let scheme =
                            generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect s) (fun typ -> generalizeBinding scope env'.OpenSchemes s explicitParameters typ span) inferred
                        env <- env'.AddBinding(name, remember scheme, effectOf valueInfo |> applyOpaqueEffect s,exprVal)
                        typed.Add(TSLet(name, exprVal, inferred, false, isExported, span))
                | SLetPattern(pattern, expr, isExported, span) ->
                    let startIndex =
                        match telemetry with
                        | Some t -> t.LocalVariableTypes.Count
                        | None -> 0

                    let s1, tValue, valueInfo = inferExpr telemetry typeDefs constructors scope env expr
                    let envPat, tPat = inferPattern telemetry typeDefs constructors pattern
                    let s2 = unify typeDefs (applyType s1 tValue) tPat span
                    let s = compose s2 s1 |> defaultIntegers telemetry tValue
                    applySubstToCapturedLocals telemetry startIndex s
                    applySubstToCapturedExpressions telemetry expressionStartIndex s
                    retainSubstitution s
                    let envBase = applyEnv s env
                    let typedBindings = envPat |> Map.map (fun _ ty -> applyType s ty)
                    typedBindings
                    |> Map.iter (fun _ ty -> validateMapKeyTypes typeDefs span ty)
                    env <-
                        typedBindings
                        |> Map.fold (fun (state: InferenceEnv) name bindingType ->
                            let scheme = generalizeValue typeDefs (effectOf valueInfo |> applyOpaqueEffect s) (Types.generalize envBase.OpenSchemes) bindingType
                            state.AddValue(name, remember scheme, effectOf valueInfo |> applyOpaqueEffect s)) envBase
                    typed.Add(TSLetPattern(pattern, expr, typedBindings, isExported, span))
                | SLetRecGroup(bindings, isExported, span) ->
                    let startIndex =
                        match telemetry with
                        | Some t -> t.LocalVariableTypes.Count
                        | None -> 0

                    let foldedBindings =
                        bindings
                        |> List.map (fun (name, args, returnAnnotation, valueExpr, bindingSpan) ->
                            if args.IsEmpty then
                                raise (TypeException { Message = "'let rec ... and ...' requires function arguments for each binding"; Span = bindingSpan })
                            let folded = Seq.foldBack (fun arg acc -> ELambda(arg, acc, bindingSpan)) args valueExpr
                            name, bindingScope scope returnAnnotation, folded, args.Length, bindingSpan)

                    let freshByName =
                        foldedBindings
                        |> List.map (fun (name, _, _, _, _) -> name, Types.freshVar())
                        |> Map.ofList

                    let envRec =
                        freshByName
                        |> Map.fold (fun (acc: InferenceEnv) name tv -> acc.Add(name, Forall([], tv))) env

                    let mutable sRec = emptySubst
                    let groupEffects = ResizeArray<OpaqueEffect>()
                    for (name, (valueScope, _, _), exprVal, _, bindingSpan) in foldedBindings do
                        let envForBinding = applyEnv sRec envRec
                        let s1, t1, valueInfo = inferExpr telemetry typeDefs constructors valueScope envForBinding exprVal
                        groupEffects.Add(effectOf valueInfo)
                        let expected = applyType s1 (applyType sRec freshByName.[name])
                        let s2 = unify typeDefs expected t1 bindingSpan
                        sRec <- compose s2 (compose s1 sRec)

                    for (name, (valueScope, _, returnAnnotation), _, arity, bindingSpan) in foldedBindings do
                        match returnAnnotation with
                        | Some tref ->
                            let expectedReturn = returnType valueScope bindingSpan tref
                            let inferredReturn = functionReturnType arity (applyType sRec freshByName.[name])
                            let sRet = unify typeDefs inferredReturn expectedReturn bindingSpan
                            sRec <- compose sRet sRec
                        | None -> ()

                    sRec <- defaultIntegers telemetry TUnit sRec
                    applySubstToCapturedLocals telemetry startIndex sRec
                    applySubstToCapturedExpressions telemetry expressionStartIndex sRec

                    retainSubstitution sRec
                    let envGeneralize = applyEnv sRec env
                    let groupEffect = recursiveOpaqueEffects groupEffects |> applyOpaqueEffect sRec
                    let schemes =
                        foldedBindings
                        |> List.map (fun (name, (_, explicitParameters, _), _, _, bindingSpan) ->
                            let inferred = applyType sRec freshByName.[name]
                            validateMapKeyTypes typeDefs span inferred
                            name, generalizeValue typeDefs groupEffect (fun typ -> generalizeBinding scope envGeneralize.OpenSchemes sRec explicitParameters typ bindingSpan) inferred)

                    let typedBindings =
                        foldedBindings
                        |> List.map (fun (name, _, exprVal, _, bindingSpan) ->
                            name, exprVal, applyType sRec freshByName.[name], bindingSpan)

                    env <-
                        schemes
                        |> List.fold (fun (acc: InferenceEnv) (name, scheme) -> acc.AddValue(name, remember scheme, groupEffect)) envGeneralize
                    typed.Add(TSLetRecGroup(typedBindings, isExported, span))
                | SExpr expr ->
                    let startIndex =
                        match telemetry with
                        | Some t -> t.LocalVariableTypes.Count
                        | None -> 0

                    let s1, t1, typedExpr = inferExpr telemetry typeDefs constructors scope env expr
                    let sDiscard =
                        if i < (program.Length - 1) then
                            unify typeDefs (applyType s1 t1) TUnit (Ast.spanOfExpr expr)
                        else
                            emptySubst
                    let s = compose sDiscard s1 |> defaultIntegers telemetry t1
                    applySubstToCapturedLocals telemetry startIndex s
                    applySubstToCapturedExpressions telemetry expressionStartIndex s
                    validateMapKeyTypes typeDefs (Ast.spanOfExpr expr) (applyType s t1)
                    retainSubstitution s
                    env <- applyEnv s env
                    typed.Add(TSExpr { typedExpr.Typed with Type = applyType s t1 })

                publish()

            if not laterSubstitutions.IsEmpty then
                applySubstToCapturedLocals telemetry 0 laterSubstitutions
                applySubstToCapturedExpressions telemetry 0 laterSubstitutions
                let resolve = applyType laterSubstitutions
                for i = 0 to typed.Count - 1 do
                    typed.[i] <-
                        match typed.[i] with
                        | TSLet(name, expr, typ, recursive, exported, span) -> TSLet(name, expr, resolve typ, recursive, exported, span)
                        | TSLetPattern(pattern, expr, bindings, exported, span) -> TSLetPattern(pattern, expr, Map.map (fun _ -> resolve) bindings, exported, span)
                        | TSLetRecGroup(bindings, exported, span) ->
                            TSLetRecGroup(bindings |> List.map (fun (name, expr, typ, bound) -> name, expr, resolve typ, bound), exported, span)
                        | TSExpr expr -> TSExpr { expr with Type = resolve expr.Type }
                        | statement -> statement
            if restricted then checkVisibility decls scriptDefinitions attributes typed
            let expressionTypes =
                match telemetry with
                | Some value when contextual ->
                    for local in value.LocalVariableTypes do local.Type <- finishLiterals local.Type
                    value.ExpressionTypes |> Seq.map (fun entry -> { entry with Type = finishLiterals entry.Type }) |> Seq.toList
                | Some value -> value.ExpressionTypes |> Seq.toList
                | None -> []
            let lowered, types = rewriteApplications rewrites (Seq.toList typed) expressionTypes
            lowered, capturedLocalVariableTypes telemetry, types
        with _ ->
            reraise ()

    type MemberReplacement =
        | MemberExpression of Expr
        | FlagExtension of receiver: Expr * enumName: string * op: FlagOperation

    /// Discover members on statically known receivers after extension lookup.
    /// This pass never supplies executable evidence. The returned source must be
    /// checked again with the concrete external signatures.
    let prepareMemberCallsWithReceiverHints registration program discover observer receiverHint =
        let replacements = System.Collections.Generic.Dictionary<Expr, MemberReplacement>(HashIdentity.Reference)
        let arities = System.Collections.Generic.Dictionary<Expr,Expr list>(HashIdentity.Reference)
        let mapProgram = CallArguments.mapProgram
        let rec count supplied expr =
            match expr with
            | EApply(fn,arg,_) -> count (arg::supplied) fn |> ignore; count [] arg |> ignore
            | EParen(e,_) -> count supplied e |> ignore
            | _ ->
                if not supplied.IsEmpty then arities[expr] <- supplied
                mapExpressionChildren (fun _ -> id) (count []) expr |> ignore
            expr
        program |> List.iter (mapProgram (count []) >> ignore)
        let deferred = ResizeArray<Expr * Expr>()
        let select receiver expr =
            let supplied = match arities.TryGetValue expr with true,n -> n | _ -> []
            discover receiver expr supplied |> Option.map (fun (replacement,scheme) ->
                replacements[expr] <- replacement
                scheme)
        // The argument to a callback such as List.map may only become known
        // after its body. Delay structural record constraints for this probe.
        let probe receiver expr =
            match receiver, expr with
            | TVar _, (EFieldGet(target,_,_) | ERecordUpdate(target,_,_) | EIndexGet(target,_,_)) ->
                deferred.Add(target,expr)
                Some(Forall([],Types.freshVar()))
            | _ -> select receiver expr
        let observe callback root index observation =
            // A discovered instance member has an implicit receiver in its
            // lowered signature. Use its lowered argument indices on every pass.
            match replacements.TryGetValue root with
            | true,MemberExpression(EApply(EVar _ as fn,_,_)) -> callback fn (index+1) observation
            | _ -> callback root index observation
        let _,_,observed = inferProgramWithExternsRawAndLocals (Some probe) (Option.map observe observer) true registration program
        let mutable resolvedLater = false
        if deferred.Count > 0 then
            let evidence = observed |> List.map (fun entry -> Ast.spanOfExpr entry.Expr,entry.Type) |> Map.ofList
            for target,expr in deferred do
                match evidence.TryFind(Ast.spanOfExpr target) with
                | Some t ->
                    match expr,receiverHint t expr with
                    | EFieldGet(_,field,span),Some annotation ->
                        // Retry normal extension lookup with the receiver type
                        // inferred from the enclosing call. The typed let keeps
                        // the receiver single-evaluation and is checked again.
                        let at = Ast.spanOfExpr target
                        let typed = ELet("#receiver",target,EVar("#receiver",at),false,Some annotation,0,at)
                        replacements[expr] <- MemberExpression(EFieldGet(typed,field,span))
                        resolvedLater <- true
                    | _ -> if (select t expr).IsSome then resolvedLater <- true
                | None -> ()
        let flagExpression op target mask span =
            match op with
            | Combine -> EBinOp("|||",target,mask,span)
            | Toggle -> EBinOp("^^^",target,mask,span)
            | Remove -> EBinOp("&&&",target,EComplement(mask,span),span)
            | Has ->
                // The mask participates twice in the test. Evaluate both
                // expressions exactly once, in source order.
                let bits = EBinOp("&&&",EVar("#bits",span),EVar("#mask",span),span)
                let test = EBinOp("=",bits,EVar("#mask",span),span)
                let body = ELet("#mask",mask,test,false,None,0,span)
                ELet("#bits",target,body,false,None,0,span)
        let rec rewrite expr =
            let children = mapExpressionChildren (fun _ -> id) rewrite
            match expr with
            | EApply(fn,arg,span) ->
                match replacements.TryGetValue fn with
                | true,FlagExtension(target,_,op) -> flagExpression op (rewrite target) (rewrite arg) span
                | _ -> children expr
            | _ ->
                match replacements.TryGetValue expr with
                | true,MemberExpression node -> children node
                | true,FlagExtension(target,name,op) ->
                    // A partial application captures the receiver once, at binding time.
                    let span = Ast.spanOfExpr expr
                    let other = { Name = "#other"; Annotation = Some(TRName name); Default = None; Span = span }
                    let body = flagExpression op (EVar("#flags",span)) (EVar(other.Name,span)) span
                    ELet("#flags",rewrite target,ELambda(other,body,span),false,None,0,span)
                | _ -> children expr
        program |> List.map (mapProgram rewrite), resolvedLater

    let prepareMemberCallsWithObserver registration program discover observer =
        prepareMemberCallsWithReceiverHints registration program discover observer (fun _ _ -> None)

    let prepareMemberCalls registration program discover =
        prepareMemberCallsWithObserver registration program (fun t e args -> discover t e args.Length) None

    let private requiresEvaluationEvidence registration =
        registration.Functions |> List.exists (fun ext -> ext.Name = JsonDeserialization.name)

    let private evaluationProgram registration typed (expressions: ResolvedExpressionType list) =
        let needsRange = expressions |> List.exists (fun info ->
            match info.Type, info.Expr with
            | _, ETypeApply(EFieldGet(EVar("Int", _), ("convert" | "tryConvert"), _), _, _) -> true
            // Named types can hide bounded fields until the evaluator resolves them.
            | t, _ -> Types.containsRangeWith (fun _ -> true) t)
        let hasPrivateFields = typed |> List.exists (function TSType d -> not d.PrivateFields.IsEmpty | _ -> false)
        if hasPrivateFields || needsRange || requiresEvaluationEvidence registration then annotateEvaluation expressions typed else typed

    let private inferForEvaluation registration program =
        let capture = requiresEvaluationEvidence registration || (program |> List.exists (unwrapStatementAttributes >> snd >> function SType d -> not d.PrivateFields.IsEmpty | _ -> false))
        let typed, _, expressions = inferProgramWithExternsRawAndLocals None None capture registration program
        evaluationProgram registration typed expressions

    let internal specializeEvaluationType typeDefs span template instance =
        // Visibility has already been checked at the call site. Reconstruct the
        // source labels when specializing a closure over an owner's private field.
        unifyWithShapes typeDefs (Types.expand typeDefs >> localView) template instance span

    // Specialize the whole descriptor, including parameters supplied before
    // partial application, without capturing the caller's type variables.
    let internal specializeHostCall typeDefs span scheme appliedCount instance =
        let signature = instantiate scheme
        let rec remaining count typ =
            match typ with
            | TFun(_, rest) when count > 0 -> remaining (count - 1) rest
            | _ -> typ
        let subst = unify typeDefs (remaining appliedCount signature) instance span
        let specialized = applyType subst signature
        Forall(Types.ftvType specialized |> Set.toList, specialized)

    let inferProgramWithExternsRaw (externs: ExternalFunction list) (program: Program) : TypedProgram =
        inferForEvaluation (HostInterop.ofExterns externs) program

    let private validateProgramBindings (externs: ExternalFunction list) (program: Program) =
        let reserved = BuiltinSignatures.builtinReservedNames

        externs
        |> List.tryFind (fun ext -> Set.contains ext.Name reserved)
        |> Option.iter (fun ext ->
            raise (TypeException { Message = $"Host extern '{ext.Name}' collides with reserved stdlib symbol"; Span = unknownSpan }))

        topLevelBindingNames program
        |> List.tryFind (fun name -> Set.contains name reserved)
        |> Option.iter (fun name ->
            raise (TypeException { Message = $"Top-level binding '{name}' collides with reserved stdlib symbol"; Span = unknownSpan }))

    let inferProgramWithExternsAndLocalVariableTypes (externs: ExternalFunction list) (program: Program) : TypedProgram * LocalVariableTypeInfo list =
        validateProgramBindings externs program
        let registration = HostInterop.ofExterns externs
        let typed, locals, expressions = inferProgramWithExternsRawAndLocals None None true registration program
        evaluationProgram registration typed expressions, locals

    let inferResolvedProgramWithRegistration (registration: ExtensionRegistration) (program: Program) : ResolvedProgram =
        let externs = registration.Functions
        validateProgramBindings externs program
        let program = CallArguments.lower program
        let statementAttributes, _ = unwrapProgramAttributes program
        let typed, _, expressions = inferProgramWithExternsRawAndLocals None None true registration program
        let expressionTypes = expressions |> List.fold (fun state item -> Map.add item.Expr item.Type state) Map.empty
        let mutable nextSymbol = 0
        let symbols = ResizeArray<ResolvedSymbol>()
        // Preserve the first matching occurrence when callers supply overlapping spans.
        let symbolsByLocation = System.Collections.Generic.Dictionary<ResolvedSymbolKind * string * Span, ResolvedSymbol>()
        let references = ResizeArray<ResolvedSymbolReference>()
        let patternBindingIds = ResizeArray<Span * int>()
        let normalizeScheme (Forall(variables, schemeType)) =
            let mapping = variables |> List.mapi (fun index variable -> variable, index) |> Map.ofList
            let rec normalize = function
                | TVar variable -> TVar(mapping |> Map.tryFind variable |> Option.defaultValue variable)
                | TBitwise variable | TNumeric variable -> TVar(mapping |> Map.tryFind variable |> Option.defaultValue variable)
                | TRecordShape(id, fields, constructible) -> TRecordShape(mapping |> Map.tryFind id |> Option.defaultValue id, Map.map (fun _ -> normalize) fields, constructible)
                | TApplied (name, items) -> TApplied (name, List.map normalize items)
                | TList item -> TList(normalize item) | TTask item -> TTask(normalize item) | TOption item -> TOption(normalize item)
                | TTuple items -> TTuple(List.map normalize items)
                | TRecord fields -> TRecord(Map.map (fun _ value -> normalize value) fields)
                | TMap(key, value) -> TMap(normalize key, normalize value)
                | TFun(argument, result) -> TFun(normalize argument, normalize result)
                | TUnion(name, cases) -> TUnion(name, Map.map (fun _ payload -> Option.map normalize payload) cases)
                | value -> value
            Forall([ 0 .. variables.Length - 1 ], normalize schemeType)
        let normalizeTypeVariables value =
            let mutable next = 0
            let mutable mapping = Map.empty
            let rec normalize = function
                | TVar variable | TBitwise variable | TNumeric variable ->
                    match Map.tryFind variable mapping with
                    | Some normalized -> TVar normalized
                    | None ->
                        let normalized = next
                        next <- next + 1
                        mapping <- Map.add variable normalized mapping
                        TVar normalized
                | TRecordShape(id, fields, constructible) ->
                    let witness = match normalize (TVar id) with TVar value -> value | _ -> id
                    TRecordShape(witness, Map.map (fun _ -> normalize) fields, constructible)
                | TApplied (name, items) -> TApplied (name, List.map normalize items)
                | TList item -> TList(normalize item) | TTask item -> TTask(normalize item) | TOption item -> TOption(normalize item)
                | TTuple items -> TTuple(List.map normalize items)
                | TRecord fields -> TRecord(Map.map (fun _ item -> normalize item) fields)
                | TMap(key, item) -> TMap(normalize key, normalize item)
                | TFun(argument, result) -> TFun(normalize argument, normalize result)
                | TUnion(name, cases) -> TUnion(name, Map.map (fun _ payload -> Option.map normalize payload) cases)
                | item -> item
            normalize value
        let allocate name kind span scheme =
            let id = nextSymbol
            nextSymbol <- nextSymbol + 1
            let symbol = { SymbolId = id; Name = name; Kind = kind; Span = span; Scheme = Option.map normalizeScheme scheme }
            symbols.Add symbol
            let key = kind, name, span
            if not (symbolsByLocation.ContainsKey key) then symbolsByLocation.Add(key, symbol)
            id
        let syntheticSpan = Span.mk (Span.pos 0 0) (Span.pos 0 0)
        let mutable globalEnvironment = Map.empty
        for name, scheme in BuiltinSignatures.builtinSchemes |> Map.toList |> List.sortBy fst do
            globalEnvironment <- Map.add name (allocate name BuiltinSymbol syntheticSpan (Some scheme)) globalEnvironment
        for external in externs |> List.sortBy _.Name do
            globalEnvironment <- Map.add external.Name (allocate external.Name ExternSymbol syntheticSpan (Some external.Scheme)) globalEnvironment
        for definition in BuiltinTypes.typeDefs do
            globalEnvironment <- Map.add definition.Name (allocate definition.Name TypeSymbol definition.Span None) globalEnvironment
            for caseName, _ in definition.Cases do
                let id = allocate $"{definition.Name}.{caseName}" UnionCaseSymbol definition.Span None
                globalEnvironment <- globalEnvironment |> Map.add caseName id |> Map.add $"{definition.Name}.{caseName}" id
        let hostDefinitions = HostInterop.typeDefinitions registration []
        for name, definition in hostDefinitions |> Map.toList do
            globalEnvironment <- Map.add name (allocate name TypeSymbol syntheticSpan None) globalEnvironment
            match definition with
            | TUnion(_, cases) ->
                for caseName, _ in cases |> Map.toList do
                    let id = allocate $"{name}.{caseName}" UnionCaseSymbol syntheticSpan None
                    globalEnvironment <- globalEnvironment |> Map.add caseName id |> Map.add $"{name}.{caseName}" id
            | _ -> ()
        let builtinEnvironment = globalEnvironment
        for statement in typed do
            match statement with
            | TSType definition ->
                globalEnvironment <- Map.add definition.Name (allocate definition.Name TypeSymbol definition.Span None) globalEnvironment
                for caseName, _ in definition.Cases do
                    let id = allocate $"{definition.Name}.{caseName}" UnionCaseSymbol definition.Span None
                    if not definition.QualifiedCasesOnly then globalEnvironment <- Map.add caseName id globalEnvironment
                    globalEnvironment <- Map.add $"{definition.Name}.{caseName}" id globalEnvironment
            | TSLet(name, _, inferred, _, _, span) ->
                globalEnvironment <- Map.add name (allocate name DeclarationSymbol span (Some(Types.generalize Map.empty inferred))) globalEnvironment
            | TSLetPattern(_, _, bindings, _, span) ->
                for name, inferred in bindings |> Map.toList do
                    globalEnvironment <- Map.add name (allocate name DeclarationSymbol span (Some(Types.generalize Map.empty inferred))) globalEnvironment
            | TSLetRecGroup(bindings, _, _) ->
                for name, _, inferred, span in bindings do
                    globalEnvironment <- Map.add name (allocate name DeclarationSymbol span (Some(Types.generalize Map.empty inferred))) globalEnvironment
            | TSBackendImport(name, importedType, _, span) ->
                globalEnvironment <- Map.add name (allocate name DeclarationSymbol span (Some(Forall([], importedType)))) globalEnvironment
            | TSExpr _ -> ()
        let recordReference environment name expression span =
            environment |> Map.tryFind name |> Option.iter (fun id ->
                let symbol = symbols[id]
                references.Add
                    { SymbolId = id
                      Name = name
                      Kind = symbol.Kind
                      Type = expressionTypes |> Map.tryFind expression |> Option.defaultValue TUnit |> normalizeTypeVariables
                      Span = span })
        let bindPattern kind environment pattern =
            let rec bind bindings current pattern =
                match pattern with
                | PVar(name, span) ->
                    match Map.tryFind name bindings with
                    | Some id ->
                        patternBindingIds.Add(span, id)
                        bindings, Map.add name id current
                    | None ->
                        let id = allocate name kind span None
                        patternBindingIds.Add(span, id)
                        Map.add name id bindings, Map.add name id current
                | PCons(head, tail, _) ->
                    let bindings, current = bind bindings current head
                    bind bindings current tail
                | PTuple(items, _) -> items |> List.fold (fun (bindings, current) item -> bind bindings current item) (bindings, current)
                | PRecord(fields, _) -> fields |> List.fold (fun (bindings, current) (_, item) -> bind bindings current item) (bindings, current)
                | PMap(clauses, tail, _) ->
                    let bindings, current =
                        clauses
                        |> List.fold (fun (bindings, current) (key, value) ->
                            let bindings, current = bind bindings current key
                            bind bindings current value) (bindings, current)
                    tail |> Option.map (bind bindings current) |> Option.defaultValue (bindings, current)
                | PSome(item, _) -> bind bindings current item
                | PUnionCase(_, _, payload, _) -> payload |> Option.map (bind bindings current) |> Option.defaultValue (bindings, current)
                | _ -> bindings, current
            bind Map.empty environment pattern |> snd
        let rec visit environment expression =
            let visitSame item = visit environment item
            match expression with
            | EVar(name, span) -> recordReference environment name expression span
            | EEvaluationType(target, _) | EClosureSignature(target, _) | ETypeApply(target, _, _) -> visitSame target
            | ENameOf(name, span) -> recordReference environment name expression span
            | ETypeOf(name, span) -> recordReference environment name expression span
            | ELambda(parameter, body, _) ->
                let id = allocate parameter.Name ParameterSymbol parameter.Span None
                visit (Map.add parameter.Name id environment) body
            | EApply(fn, argument, _) | EBinOp(_, fn, argument, _) | EAppend(fn, argument, _) | ECons(fn, argument, _) | EIndexGet(fn, argument, _) -> visitSame fn; visitSame argument
            | EIf(condition, whenTrue, whenFalse, _) -> visitSame condition; visitSame whenTrue; visitSame whenFalse
            | ELet(name, binding, body, recursive, _, _, span) ->
                let id = allocate name LocalSymbol span None
                visit (if recursive then Map.add name id environment else environment) binding
                visit (Map.add name id environment) body
            | ELetPattern(pattern, binding, body, _) -> visitSame binding; visit (bindPattern PatternBindingSymbol environment pattern) body
            | ELetRecGroup(bindings, body, _) ->
                let recursiveEnvironment = bindings |> List.fold (fun env (name, _, _, _, span) -> Map.add name (allocate name LocalSymbol span None) env) environment
                for _, parameters, _, value, span in bindings do
                    let folded = Seq.foldBack (fun parameter inner -> ELambda(parameter, inner, span)) parameters value
                    visit recursiveEnvironment folded
                visit recursiveEnvironment body
            | EMatch(target, cases, _) ->
                visitSame target
                for pattern, guard, body, _ in cases do
                    let caseEnvironment = bindPattern PatternBindingSymbol environment pattern
                    Option.iter (visit caseEnvironment) guard
                    visit caseEnvironment body
            | EFor(name, source, body, span) ->
                visitSame source
                let id = allocate name LocalSymbol span None
                visit (Map.add name id environment) body
            | EList(items, _) | ETuple(items, _) -> List.iter visitSame items
            | ERecord(fields, _) | EStructuralRecord(fields, _) -> fields |> List.iter (snd >> visitSame)
            | EMap(entries, _) -> entries |> List.iter (function MEKeyValue(key, value) -> visitSame key; visitSame value | MESpread value -> visitSame value)
            | ERecordUpdate(target, fields, _) | EStructuralRecordUpdate(target, fields, _) -> visitSame target; fields |> List.iter (snd >> visitSame)
            | EFieldGet(EVar(moduleName, _), fieldName, span) when Map.containsKey $"{moduleName}.{fieldName}" environment -> recordReference environment $"{moduleName}.{fieldName}" expression span
            | EFieldGet(target, _, _) -> visitSame target
            | EComplement(item, _) | ESome(item, _) | ENamedArgument(_,item,_) | EParen(item, _) | ERaise(item, _) -> visitSame item
            | ERange(first, last, _) -> visitSame first; visitSame last
            | EInterpolatedString(parts, _) -> parts |> List.iter (function IPText _ -> () | IPExpr item -> visitSame item)
            | EUnit _ | ELiteral _ | ENone _ -> ()
        let allocated kind name span =
            symbolsByLocation[(kind, name, span)].SymbolId
        let mutable resolutionEnvironment = builtinEnvironment
        for statement in typed do
            match statement with
            | TSType definition ->
                resolutionEnvironment <- Map.add definition.Name (allocated TypeSymbol definition.Name definition.Span) resolutionEnvironment
                for caseName, _ in definition.Cases do
                    let id = allocated UnionCaseSymbol $"{definition.Name}.{caseName}" definition.Span
                    if not definition.QualifiedCasesOnly then resolutionEnvironment <- Map.add caseName id resolutionEnvironment
                    resolutionEnvironment <- Map.add $"{definition.Name}.{caseName}" id resolutionEnvironment
            | TSLet(name, expression, _, recursive, _, span) ->
                let id = allocated DeclarationSymbol name span
                visit (if recursive then Map.add name id resolutionEnvironment else resolutionEnvironment) expression
                resolutionEnvironment <- Map.add name id resolutionEnvironment
            | TSLetPattern(pattern, expression, bindings, _, span) ->
                visit resolutionEnvironment expression
                bindPattern PatternBindingSymbol resolutionEnvironment pattern |> ignore
                for name, _ in bindings |> Map.toList do
                    resolutionEnvironment <- Map.add name (allocated DeclarationSymbol name span) resolutionEnvironment
            | TSLetRecGroup(bindings, _, _) ->
                let recursiveEnvironment =
                    bindings
                    |> List.fold (fun environment (name, _, _, span) ->
                        Map.add name (allocated DeclarationSymbol name span) environment) resolutionEnvironment
                bindings |> List.iter (fun (_, expression, _, _) -> visit recursiveEnvironment expression)
                resolutionEnvironment <- recursiveEnvironment
            | TSExpr expression -> visit resolutionEnvironment expression.Expr
            | TSBackendImport(name, _, _, span) ->
                resolutionEnvironment <- Map.add name (allocated DeclarationSymbol name span) resolutionEnvironment
        let resolvedReferences = references |> Seq.toList
        let referenceOccurrences = System.Collections.Generic.Dictionary<Span, ResizeArray<ResolvedSymbolReference>>()
        for reference in resolvedReferences do
            match referenceOccurrences.TryGetValue reference.Span with
            | true, occurrences -> occurrences.Add reference
            | _ -> referenceOccurrences.Add(reference.Span, ResizeArray([ reference ]))
        let finalType expression = expressionTypes |> Map.tryFind expression |> Option.defaultValue TUnit |> normalizeTypeVariables
        let declarations =
            (BuiltinTypes.typeDefs |> List.map (fun definition -> definition.Name, definition))
            @ (typed |> List.choose (function TSType definition -> Some(definition.Name, definition) | _ -> None))
            |> Map.ofList
        let resolvedTypeDefinitions =
            Map.fold (fun state name definition -> Map.add name definition state) (scriptTypeDefinitions hostDefinitions declarations) hostDefinitions
        let resolvedKey typ name =
            match typ with
            | TNamed n | TApplied(n,_) ->
                match declarations.TryFind n with
                | Some d -> fieldKey d name
                | None -> name
            | TRecord fields -> RecordField.storageKey fields name
            | _ -> name
        let resolvedLiteral = function
            | LEnum value -> ResolvedEnum value
            | LInt value -> ResolvedInt value
            | LFloat value -> ResolvedFloat value
            | LBool value -> ResolvedBool value
            | LString value -> ResolvedString value
        let symbolAt kind name span =
            symbolsByLocation[(kind, name, span)]
        let bindingAt kind name span bindingType =
            let id =
                if kind = PatternBindingSymbol then
                    patternBindingIds
                    |> Seq.tryFind (fst >> (=) span)
                    |> Option.map snd
                    |> Option.defaultWith (fun () -> (symbolAt kind name span).SymbolId)
                else
                    (symbolAt kind name span).SymbolId
            { SymbolId = id; Name = name; Type = bindingType; Span = span }
        let referenceAt expression =
            let span = Ast.spanOfExpr expression
            let expectedName =
                match expression with
                | EVar(name, _) | ENameOf(name, _) | ETypeOf(name, _) -> Some name
                | EFieldGet(EVar(moduleName, _), fieldName, _) -> Some $"{moduleName}.{fieldName}"
                | _ -> None
            match referenceOccurrences.TryGetValue span with
            | true, occurrences ->
                let mutable index = 0
                while index < occurrences.Count && not (expectedName |> Option.forall ((=) occurrences[index].Name)) do
                    index <- index + 1
                if index = occurrences.Count then None
                else
                    let reference = occurrences[index]
                    occurrences.RemoveAt index
                    Some reference
            | _ -> None
        let rec resolvePattern (expected: Type) (pattern: Pattern) : ResolvedPattern =
            let span = Ast.spanOfPattern pattern
            let make node : ResolvedPattern = { Type = expected; Span = span; Node = node }
            match pattern with
            | PWildcard _ -> make ResolvedWildcard
            | PVar(name, _) -> make (ResolvedPatternBinding(bindingAt PatternBindingSymbol name span expected))
            | PFlagExpression(_, at) ->
                raise (TypeException { Span = at; Message = "Flag patterns require an imported [Flags] enum." })
            | PLiteral(value, _) -> make (ResolvedLiteralPattern(resolvedLiteral value))
            | PNil _ -> make ResolvedEmptyList
            | PCons(head, tail, _) ->
                let itemType = match expected with TList item -> item | _ -> Types.freshVar()
                make (ResolvedConsPattern(resolvePattern itemType head, resolvePattern expected tail))
            | PTuple(items, _) ->
                let itemTypes = match expected with TTuple types when types.Length = items.Length -> types | _ -> List.replicate items.Length (Types.freshVar())
                make (ResolvedTuplePattern(List.map2 resolvePattern itemTypes items))
            | PRecord(fields, _) ->
                let fieldTypes =
                    match Types.expand resolvedTypeDefinitions expected with
                    | TRecord values | THostManaged(_,values) -> values
                    | TNamed name -> match Map.tryFind name resolvedTypeDefinitions with Some(TRecord values) | Some(THostManaged(_,values)) -> values | _ -> Map.empty
                    | _ -> Map.empty
                fields
                |> List.map (fun (name, item) -> let name = resolvedKey expected name in name, resolvePattern (fieldTypes |> Map.tryFind name |> Option.defaultValue (Types.freshVar())) item)
                |> ResolvedRecordPattern
                |> make
            | PMap(clauses, tail, _) ->
                let keyType, valueType = match expected with TMap(key, value) -> key, value | _ -> Types.freshVar(), Types.freshVar()
                let resolvedClauses = clauses |> List.map (fun (key, value) -> resolvePattern keyType key, resolvePattern valueType value)
                make (ResolvedMapPattern(resolvedClauses, Option.map (resolvePattern expected) tail))
            | PSome(item, _) ->
                let itemType = match expected with TOption value -> value | _ -> Types.freshVar()
                make (ResolvedSomePattern(resolvePattern itemType item))
            | PNone _ -> make ResolvedNonePattern
            | PUnionCase(qualifier, caseName, payload, _) ->
                let unionName, payloadType =
                    match Types.expand resolvedTypeDefinitions expected with
                    | TNamed name ->
                        match Map.tryFind name resolvedTypeDefinitions with
                        | Some(TUnion(_, cases)) -> name, cases |> Map.tryFind caseName |> Option.flatten
                        | _ -> qualifier |> Option.defaultValue name, None
                    | TUnion(name, cases) -> name, cases |> Map.tryFind caseName |> Option.flatten
                    | _ ->
                        resolvedTypeDefinitions
                        |> Map.toSeq
                        |> Seq.tryPick (fun (name, definition) ->
                            match definition with
                            | TUnion(_, cases) when Map.containsKey caseName cases -> Some(name, cases.[caseName])
                            | _ -> None)
                        |> Option.defaultValue (qualifier |> Option.defaultValue "", None)
                make (ResolvedUnionPattern(unionName, caseName, Option.map (resolvePattern (payloadType |> Option.defaultValue (Types.freshVar()))) payload))
            | PTypeRef(typeRef, _) -> make (ResolvedTypePattern(annotationTypeFromRef resolvedTypeDefinitions span typeRef))
        let rec resolveExpression (expression: Expr) : ResolvedExpression =
            let expressionType = finalType expression
            let reference =
                match expression with
                | ETypeApply (target, _, _) -> referenceAt target
                | EVar _ | ENameOf _ | ETypeOf _ | EFieldGet _ -> referenceAt expression
                | _ -> None
            let primitive =
                match expression with
                | EBinOp(op, left, _, _) ->
                    match op, expressionType with
                    | "+", TFloat -> Some FloatingAddition | "+", TInt -> Some IntegerAddition | "+", _ -> Some NumericAddition
                    | "-", TFloat -> Some FloatingSubtraction | "-", TInt -> Some IntegerSubtraction | "-", _ -> Some NumericSubtraction
                    | "*", TFloat -> Some FloatingMultiplication | "*", TInt -> Some IntegerMultiplication | "*", _ -> Some NumericMultiplication
                    | "/", TFloat -> Some FloatingDivision | "/", TInt -> Some IntegerDivision | "/", _ -> Some NumericDivision
                    | "%", (TInt | TBounded _) -> Some IntegerRemainder | "=", _ -> Some StructuralEquality
                    | ("<" | ">" | "<=" | ">="), _ -> Some(NumericComparison op)
                    | ("&&" | "||"), _ -> Some(BooleanOperation op)
                    | _ -> BitwiseOperator.TryParse op |> Option.map Bitwise
                | EComplement _ -> Some Complement
                | _ -> None
            let node : ResolvedExpressionNode =
                match expression with
                | EUnit _ -> ResolvedConstant ResolvedUnit
                | ELiteral(value, _) -> ResolvedConstant(resolvedLiteral value)
                | EVar _ | ETypeApply _ -> ResolvedReference(Option.get reference)
                | EEvaluationType(inner, _) | EClosureSignature(inner, _) | ENamedArgument(_,inner,_) | EParen(inner, _) -> (resolveExpression inner).Node
                | ELambda(parameter, body, _) ->
                    let parameterType = match expressionType with TFun(argument, _) -> argument | _ -> Types.freshVar()
                    ResolvedLambda(bindingAt ParameterSymbol parameter.Name parameter.Span parameterType, resolveExpression body)
                | EApply(fn, argument, _) -> ResolvedApply(resolveExpression fn, resolveExpression argument)
                | EIf(condition, whenTrue, whenFalse, _) -> ResolvedIf(resolveExpression condition, resolveExpression whenTrue, resolveExpression whenFalse)
                | EBinOp("|>", left, right, _) -> ResolvedPipe(resolveExpression left, resolveExpression right)
                | EBinOp("::", head, tail, _) -> ResolvedCons(resolveExpression head, resolveExpression tail)
                | EBinOp("@", left, right, _) | EAppend(left, right, _) -> ResolvedAppend(resolveExpression left, resolveExpression right)
                | EComplement(item,_) -> ResolvedPrimitive(Complement, [resolveExpression item])
                | EBinOp(_, left, right, _) -> ResolvedPrimitive(Option.get primitive, [ resolveExpression left; resolveExpression right ])
                | ECons(head, tail, _) -> ResolvedCons(resolveExpression head, resolveExpression tail)
                | ETuple(items, _) -> ResolvedTuple(List.map resolveExpression items)
                | EList(items, _) -> ResolvedList(List.map resolveExpression items)
                | ERecord(fields, _) | EStructuralRecord(fields, _) -> ResolvedRecord(fields |> List.map (fun (name, value) -> resolvedKey expressionType name, resolveExpression value))
                | EFieldGet(_, _, _) when reference.IsSome -> ResolvedReference(Option.get reference)
                | EFieldGet(target, name, _) -> ResolvedFieldGet(resolveExpression target, resolvedKey (finalType target) name)
                | ESome(item, _) -> ResolvedSome(resolveExpression item)
                | ENone _ -> ResolvedNone
                | ELet(name, value, body, recursive, _, _, span) ->
                    let valueType = finalType value
                    ResolvedLet(bindingAt LocalSymbol name span valueType, recursive, resolveExpression value, resolveExpression body)
                | ELetPattern(pattern, value, body, _) ->
                    let resolvedValue = resolveExpression value
                    ResolvedMatch(resolvedValue, [ { Pattern = resolvePattern resolvedValue.Type pattern; Guard = None; Body = resolveExpression body; Span = Ast.spanOfPattern pattern } ])
                | ELetRecGroup(bindings, body, _) ->
                    let values =
                        bindings |> List.map (fun (name, parameters, _, value, span) ->
                            let folded = Seq.foldBack (fun parameter inner -> ELambda(parameter, inner, span)) parameters value
                            let resolvedValue = resolveExpression folded
                            { Binding = bindingAt LocalSymbol name span resolvedValue.Type; Value = resolvedValue })
                    ResolvedLetRecursiveGroup(values, resolveExpression body)
                | ERaise(value, _) -> ResolvedFail(resolveExpression value)
                | EFor(name, source, body, span) ->
                    let resolvedSource = resolveExpression source
                    let itemType = match resolvedSource.Type with TList item -> item | _ -> Types.freshVar()
                    ResolvedForEach(bindingAt LocalSymbol name span itemType, resolvedSource, resolveExpression body)
                | EMatch(target, cases, _) ->
                    let resolvedTarget = resolveExpression target
                    let resolvedCases =
                        cases |> List.map (fun (pattern, guard, body, caseSpan) ->
                            { Pattern = resolvePattern resolvedTarget.Type pattern
                              Guard = Option.map resolveExpression guard
                              Body = resolveExpression body
                              Span = caseSpan })
                    ResolvedMatch(resolvedTarget, resolvedCases)
                | ERange(first, last, _) -> ResolvedRange(resolveExpression first, resolveExpression last)
                | ERecordUpdate(target, fields, _) ->
                    ResolvedRecordUpdate(true, resolveExpression target, fields |> List.map (fun (name, value) -> resolvedKey (finalType target) name, resolveExpression value))
                | EStructuralRecordUpdate(target, fields, _) ->
                    ResolvedRecordUpdate(false, resolveExpression target, fields |> List.map (fun (name, value) -> resolvedKey (finalType target) name, resolveExpression value))
                | EIndexGet(target, index, _) -> ResolvedIndexGet(resolveExpression target, resolveExpression index)
                | ENameOf(name, _) -> ResolvedConstant(ResolvedString name)
                | ETypeOf(name, _) -> ResolvedTypeToken(Map.find name resolvedTypeDefinitions)
                | EInterpolatedString(parts, _) ->
                    parts
                    |> List.map (function IPText text -> ResolvedTextPart text | IPExpr item -> ResolvedValuePart(resolveExpression item))
                    |> ResolvedInterpolate
                | EMap(entries, _) ->
                    entries
                    |> List.map (function MEKeyValue(key, value) -> ResolvedKeyValue(resolveExpression key, resolveExpression value) | MESpread value -> ResolvedSpread(resolveExpression value))
                    |> ResolvedMap
            let children =
                match node with
                | ResolvedLambda(_, body) | ResolvedSome body | ResolvedFail body -> [ body ]
                | ResolvedApply(left, right) | ResolvedPipe(left, right) | ResolvedCons(left, right) | ResolvedAppend(left, right)
                | ResolvedRange(left, right) | ResolvedIndexGet(left, right) -> [ left; right ]
                | ResolvedIf(condition, whenTrue, whenFalse) -> [ condition; whenTrue; whenFalse ]
                | ResolvedPrimitive(_, values) | ResolvedTuple values | ResolvedList values -> values
                | ResolvedRecord fields -> List.map snd fields
                | ResolvedFieldGet(target, _) -> [ target ]
                | ResolvedLet(_, _, value, body) -> [ value; body ]
                | ResolvedLetRecursiveGroup(bindings, body) -> (bindings |> List.map _.Value) @ [ body ]
                | ResolvedMatch(target, cases) -> target :: (cases |> List.collect (fun case -> Option.toList case.Guard @ [ case.Body ]))
                | ResolvedRecordUpdate(_, target, fields) -> target :: List.map snd fields
                | ResolvedInterpolate parts -> parts |> List.choose (function ResolvedTextPart _ -> None | ResolvedValuePart value -> Some value)
                | ResolvedMap entries -> entries |> List.collect (function ResolvedKeyValue(key, value) -> [ key; value ] | ResolvedSpread value -> [ value ])
                | ResolvedForEach(_, source, body) -> [ source; body ]
                | ResolvedConstant _ | ResolvedReference _ | ResolvedNone | ResolvedTypeToken _ -> []
            let coercion =
                let recordShape typ =
                    match Types.expand resolvedTypeDefinitions typ with
                    | TRecord fields -> Some fields
                    | _ -> None
                let conversion targetType sourceType =
                    match recordShape targetType, recordShape sourceType with
                    | Some targetFields, Some sourceFields
                        when targetType <> sourceType
                             && targetFields
                                |> Map.forall (fun name targetField ->
                                    sourceFields |> Map.tryFind name |> Option.exists ((=) targetField)) ->
                        Some
                            { SourceType = sourceType
                              TargetType = targetType
                              TargetName = match targetType with TNamed name -> Some name | _ -> None }
                    | _ -> None
                let callParameter (fn: ResolvedExpression) =
                    let inferred = match fn.Type with TFun(argument, _) -> Some argument | _ -> None
                    match fn.Node with
                    | ResolvedReference reference ->
                        symbols[reference.SymbolId].Scheme
                        |> Option.bind (fun (Forall(_, signature)) ->
                            match signature with TFun(TRecord fields, _) -> Some(TRecord fields) | _ -> None)
                        |> Option.orElse inferred
                    | _ -> inferred
                match node with
                | ResolvedApply(fn, argument) ->
                    callParameter fn |> Option.bind (fun targetType -> conversion targetType argument.Type)
                | ResolvedPipe(argument, fn) ->
                    callParameter fn |> Option.bind (fun targetType -> conversion targetType argument.Type)
                | _ -> None
            { Type = expressionType; Span = Ast.spanOfExpr expression; Reference = reference
              Primitive = primitive; RecordCoercion = coercion; Node = node; Children = children }
        let resolvedStatements =
            (statementAttributes, typed) ||> List.map2 (fun declaredAttributes statement ->
                let roots =
                    match statement with
                    | TSLet(_, expression, _, _, _, _) | TSLetPattern(_, expression, _, _, _) -> [ expression ]
                    | TSLetRecGroup(bindings, _, _) -> bindings |> List.map (fun (_, expression, _, _) -> expression)
                    | TSExpr expression -> [ expression.Expr ]
                    | TSBackendImport _ | TSType _ -> []
                let metadata =
                    declaredAttributes |> List.tryPick (fun attribute ->
                        attribute.Metadata |> Option.map (resolveStaticMetadata resolvedTypeDefinitions attribute.Span))
                let export =
                    match statement with
                    | TSLet(name, _, _, _, true, span) -> Some { Name = name; Metadata = metadata; Span = span }
                    | TSLetPattern(_, _, _, true, span) -> Some { Name = "<pattern>"; Metadata = metadata; Span = span }
                    | TSLetRecGroup(bindings, true, span) -> Some { Name = CallArguments.sourceBindings bindings |> List.map (fun (name, _, _, _) -> name) |> String.concat ","; Metadata = metadata; Span = span }
                    | _ -> None
                let attributes =
                    match statement with
                    | TSLet(_, _, _, _, true, span) | TSLetPattern(_, _, _, true, span) | TSLetRecGroup(_, true, span) ->
                        if declaredAttributes |> List.exists (fun attribute -> attribute.Name = "export") then []
                        else [ { Name = "export"; Arguments = []; Metadata = None; Span = span } ]
                    | TSBackendImport(_, _, import, _) ->
                        [ { Name = "Import"; Arguments = [ import.ModulePath; import.MemberName ]; Metadata = None; Span = import.Span } ]
                    | TSType definition ->
                        definition.Import
                        |> Option.map (fun import -> [ { Name = "Import"; Arguments = [ import.ModulePath; import.MemberName ]; Metadata = None; Span = import.Span } ])
                        |> Option.defaultValue []
                    | _ -> []
                let patterns =
                    match statement with
                    | TSLetPattern(pattern, expression, _, _, _) -> [ resolvePattern (finalType expression) pattern ]
                    | _ -> []
                let resolvedRoots = List.map resolveExpression roots
                let declarationBinding name span bindingType = bindingAt DeclarationSymbol name span bindingType
                let declarationScheme name span fallback =
                    (symbolAt DeclarationSymbol name span).Scheme |> Option.defaultValue fallback
                let importMetadata (import: BackendImport) : ResolvedBackendImport =
                    { ModulePath = import.ModulePath; MemberName = import.MemberName; Span = import.Span }
                let node =
                    match statement with
                    | TSType definition ->
                        let typ = resolvedTypeDefinitions.[definition.Name]
                        let fields, cases =
                            match Types.definitionBody typ with
                            | TRecord fields -> definition.Fields |> List.map (fun (name, _) -> let key = fieldKey definition name in key, fields.[key]), []
                            | TUnion (_, cases) -> [], definition.Cases |> List.map (fun (name, _) -> name, cases.[name])
                            | _ -> [], []
                        ResolvedTypeDeclaration
                            { Binding = bindingAt TypeSymbol definition.Name definition.Span (TNamed definition.Name)
                              IsRecursive = definition.IsRecursive
                              Definition = typ
                              Fields = fields
                              Cases = cases
                              Import = Option.map importMetadata definition.Import }
                    | TSLet(name, _, inferred, recursive, _, span) ->
                        ResolvedValueDeclaration
                            { Binding = declarationBinding name span (normalizeTypeVariables inferred)
                              Scheme = declarationScheme name span (Types.generalize Map.empty inferred)
                              IsRecursive = recursive
                              Value = List.exactlyOne resolvedRoots }
                    | TSLetPattern(_, _, bindings, _, span) ->
                        let resolvedBindings =
                            bindings
                            |> Map.toList
                            |> List.map (fun (name, bindingType) ->
                                let normalized = normalizeTypeVariables bindingType
                                declarationBinding name span normalized,
                                declarationScheme name span (Types.generalize Map.empty normalized))
                        ResolvedPatternDeclaration
                            { Pattern = List.exactlyOne patterns
                              Value = List.exactlyOne resolvedRoots
                              Bindings = resolvedBindings }
                    | TSLetRecGroup(bindings, _, _) ->
                        List.zip bindings resolvedRoots
                        |> List.map (fun ((name, _, inferred, span), value) ->
                            { Binding = declarationBinding name span (normalizeTypeVariables inferred)
                              Scheme = declarationScheme name span (Types.generalize Map.empty inferred)
                              IsRecursive = true
                              Value = value })
                        |> ResolvedRecursiveDeclarations
                    | TSBackendImport(name, importedType, import, span) ->
                        let normalized = normalizeTypeVariables importedType
                        ResolvedImportedDeclaration
                            { Binding = declarationBinding name span normalized
                              Scheme = declarationScheme name span (Forall([], normalized))
                              Import = importMetadata import }
                    | TSExpr _ -> ResolvedExpressionStatement(List.exactlyOne resolvedRoots)
                { Span =
                    match statement with
                    | TSType definition -> definition.Span
                    | TSLet(_, _, _, _, _, span) | TSLetPattern(_, _, _, _, span)
                    | TSLetRecGroup(_, _, span) | TSBackendImport(_, _, _, span) -> span
                    | TSExpr expression -> expression.Span
                  Attributes =
                    (declaredAttributes |> List.filter (fun a -> a.Name <> Ast.importedByAttribute)) @ attributes
                    |> List.sortBy (fun attribute -> attribute.Span.Start.Line, attribute.Span.Start.Column)
                  Export = export
                  Node = node
                  Patterns = patterns
                  Expressions = resolvedRoots })
        let hostStatements =
            hostDefinitions |> Map.toList |> List.map (fun (name, definition) ->
                { Span = syntheticSpan; Attributes = []; Export = None; Patterns = []; Expressions = []
                  Node = ResolvedTypeDeclaration
                    { Binding = bindingAt TypeSymbol name syntheticSpan (Types.applied name definition)
                      IsRecursive = false; Definition = definition
                      Fields = match definition with TRecord fields | THostManaged(_, fields) -> Map.toList fields | _ -> []
                      Cases = match definition with TUnion(_, cases) -> Map.toList cases | _ -> []
                      Import = None } })
        { Purity = PurityContracts.empty
          TypedProgram = evaluationProgram registration typed expressions
          ResolvedStatements = hostStatements @ resolvedStatements
          ExpressionTypes = expressions
          Symbols = symbols |> Seq.toList
          SymbolReferences = resolvedReferences }

    /// Host metadata does not change inference or execute provider code.
    let inferResolvedProgramWithRegistrationAndPurity registration purity program =
        { inferResolvedProgramWithRegistration registration program with Purity = purity }

    let inferResolvedProgramWithExterns externs program =
        inferResolvedProgramWithRegistration (HostInterop.ofExterns externs) program

    let inferResolvedProgram (program: Program) : ResolvedProgram =
        inferResolvedProgramWithExterns [] program

    /// The legacy typed-program API is a projection of the semantic resolved
    /// result, so both compiler consumers and existing evaluators observe the
    /// same inference pass and substitutions.
    let inferProgramWithExterns (externs: ExternalFunction list) (program: Program) : TypedProgram =
        validateProgramBindings externs program
        inferProgramWithExternsRaw externs program

    let inferProgramWithLocalVariableTypes (program: Program) : TypedProgram * LocalVariableTypeInfo list =
        inferProgramWithExternsAndLocalVariableTypes [] program

    let inferProgram (program: Program) : TypedProgram =
        inferProgramWithExterns [] program

    let inferProgramWithRegistration (registration: ExtensionRegistration) program =
        // Preserve the existing reserved-name checks before the registration-aware inference pass.
        let reserved = BuiltinSignatures.builtinReservedNames
        if registration.Functions |> List.exists (fun ext -> Set.contains ext.Name reserved) then
            raise (TypeException { Message = "Host extern collides with reserved stdlib symbol"; Span = unknownSpan })
        if topLevelBindingNames program |> List.exists (fun name -> Set.contains name reserved) then
            raise (TypeException { Message = "Top-level binding collides with reserved stdlib symbol"; Span = unknownSpan })
        inferForEvaluation registration program

    let inferProgramWithRegistrationAndTypesObserved (registration: ExtensionRegistration) program observer =
        let reserved = BuiltinSignatures.builtinReservedNames
        if registration.Functions |> List.exists (fun ext -> Set.contains ext.Name reserved) then
            raise (TypeException { Message = "Host extern collides with reserved stdlib symbol"; Span = unknownSpan })
        if topLevelBindingNames program |> List.exists (fun name -> Set.contains name reserved) then
            raise (TypeException { Message = "Top-level binding collides with reserved stdlib symbol"; Span = unknownSpan })
        let typed, locals, expressions = inferProgramWithExternsRawAndLocals None observer true registration program
        evaluationProgram registration typed expressions, locals, expressions

    let inferProgramWithRegistrationAndTypes registration program =
        inferProgramWithRegistrationAndTypesObserved registration program None

    let inferProgramWithRegistrationAndLocalVariableTypes registration program =
        let typed, locals, _ = inferProgramWithRegistrationAndTypes registration program
        typed, locals
