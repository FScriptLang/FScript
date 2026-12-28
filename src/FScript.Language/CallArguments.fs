namespace FScript.Language

/// Call syntax is erased before ordinary function inference and evaluation.
module CallArguments =
    let mapExpressionChildren (keyFor: Expr -> string -> string) annotate expr =
        let fields = List.map (fun (name, value) -> name, annotate value)
        match expr with
        | ELambda(parameter, body, span) -> ELambda(parameter, annotate body, span)
        | ETypeApply(value, args, span) -> ETypeApply(annotate value, args, span)
        | ENamedArgument(n,value,s) -> ENamedArgument(n,annotate value,s)
        | EParen(value, span) -> EParen(annotate value, span)
        | EApply(fn, value, span) -> EApply(annotate fn, annotate value, span)
        | EIf(condition, yes, no, span) -> EIf(annotate condition, annotate yes, annotate no, span)
        | ERaise(value, span) -> ERaise(annotate value, span)
        | EFor(name, source, body, span) -> EFor(name, annotate source, annotate body, span)
        | EMatch(value, cases, span) ->
            EMatch(annotate value, cases |> List.map (fun (pattern, guard, body, at) -> pattern, Option.map annotate guard, annotate body, at), span)
        | ELet(name, value, body, recursive, result, count, span) ->
            ELet(name, annotate value, annotate body, recursive, result, count, span)
        | ELetPattern(pattern, value, body, span) -> ELetPattern(pattern, annotate value, annotate body, span)
        | ELetRecGroup(bindings, body, span) ->
            ELetRecGroup(bindings |> List.map (fun (n, ps, t, e, at) -> n, ps, t, annotate e, at), annotate body, span)
        | EList(items, span) -> EList(List.map annotate items, span)
        | ERange(first, last, span) -> ERange(annotate first, annotate last, span)
        | ETuple(items, span) -> ETuple(List.map annotate items, span)
        | ERecord(items, span) ->
            let key = keyFor expr
            ERecord(items |> List.map (fun (n,v) -> key n, annotate v), span)
        | EStructuralRecord(items, span) -> EStructuralRecord(fields items, span)
        | EMap(entries, span) ->
            EMap(entries |> List.map (function
                | MEKeyValue(key, value) -> MEKeyValue(annotate key, annotate value)
                | MESpread value -> MESpread(annotate value)), span)
        | ERecordUpdate(value, items, span) -> ERecordUpdate(annotate value, fields items, span)
        | EStructuralRecordUpdate(value, items, span) ->
            let key = keyFor value
            EStructuralRecordUpdate(annotate value, items |> List.map (fun (n,v) -> key n, annotate v), span)
        | EFieldGet(value, field, span) -> EFieldGet(annotate value, field, span)
        | EIndexGet(value, key, span) -> EIndexGet(annotate value, annotate key, span)
        | ECons(head, tail, span) -> ECons(annotate head, annotate tail, span)
        | EAppend(left, right, span) -> EAppend(annotate left, annotate right, span)
        | EComplement(item,span) -> EComplement(annotate item,span)
        | EBinOp(op, left, right, span) -> EBinOp(op, annotate left, annotate right, span)
        | ESome(value, span) -> ESome(annotate value, span)
        | EInterpolatedString(parts, span) ->
            EInterpolatedString(parts |> List.map (function IPExpr value -> IPExpr(annotate value) | text -> text), span)
        | _ -> expr

    let rec mapProgram visit = function
        | SLet(n,p,t,e,r,x,s) -> SLet(n,p,t,visit e,r,x,s)
        | SLetPattern(p,e,x,s) -> SLetPattern(p,visit e,x,s)
        | SLetRecGroup(bs,x,s) -> SLetRecGroup(bs |> List.map (fun (n,p,t,e,b) -> n,p,t,visit e,b),x,s)
        | SAttributed(a,stmt,s) -> SAttributed(a,mapProgram visit stmt,s)
        | SExpr e -> SExpr(visit e)
        | stmt -> stmt

    let private fail span message = raise (TypeException { Span = span; Message = message })

    let label = function ENamedArgument(n,_,_) -> Some n | _ -> None
    let value = function ENamedArgument(_,v,_) -> v | e -> e

    /// Return input positions in source order. Names are case sensitive.
    let positions (parameters: (string * bool) list) arguments =
        let rec loop used named index = function
            | [] -> Ok(List.rev used)
            | arg::tail ->
                let error message = Error(Ast.spanOfExpr arg,message)
                match label arg with
                | None when named -> error "Positional arguments must precede named arguments"
                | None ->
                    match List.tryItem index parameters with
                    | Some(name,true) -> error $"Optional parameter '{name}' must be supplied by name"
                    | Some _ -> loop (index::used) false (index+1) tail
                    | None -> error "Too many positional arguments"
                | Some name ->
                    match parameters |> List.indexed |> List.choose (fun (i,(n,_)) -> if n = name then Some i else None) with
                    | [] -> error $"Unknown parameter '{name}'"
                    | [i] when List.contains i used -> error $"Parameter '{name}' is supplied more than once"
                    | [i] -> loop (i::used) true index tail
                    | _ -> error $"Ambiguous parameter name '{name}'"
        loop [] false 0 arguments

    let private lambda ps body =
        List.foldBack (fun p e -> ELambda(p,e,Span.merge p.Span (Ast.spanOfExpr e))) ps body

    let private apply fn args =
        List.fold (fun f a -> EApply(f,a,Ast.spanOfExpr fn)) fn args

    type private Function =
        { Target: string
          Parameters: Param list
          Required: Param list
          Defaults: Expr list }

    let private implementationPrefix = "#defaults."
    let internal isSourceName (name: string) = not (name.StartsWith(implementationPrefix,System.StringComparison.Ordinal))

    let internal sourceBindings bindings =
        bindings |> List.filter (fun (name,_,_,_) -> isSourceName name)

    let private declaration name ps =
        let required,optional = ps |> List.partition (fun (p: Param) -> p.Default.IsNone)
        let defaults =
            optional |> List.map (fun p ->
                match p.Default.Value with
                | (ELiteral _ | ENone _ | EUnit _) as v -> v
                | v -> fail (Ast.spanOfExpr v) "Expected a constant default value")
        { Target = if defaults.IsEmpty then name else implementationPrefix + name
          Parameters = ps; Required = required; Defaults = defaults }

    // Only the required arguments are visible in the ordinary function type.
    // The full implementation is also used to check defaults on unused declarations.
    let private wrapper recursive fn span =
        let ps =
            if fn.Required.IsEmpty then
                let name = if recursive then "#recursiveUnit" else "()"
                [{ Name = name; Annotation = Some(TRName "unit"); Default = None; Span = span }]
            elif recursive then fn.Required |> List.mapi (fun i p -> { p with Name = $"#recursive{i}" })
            else fn.Required
        let args =
            if fn.Required.IsEmpty then []
            else ps |> List.map (fun p -> if p.Name = "()" then EUnit p.Span else EVar(p.Name,p.Span))
        ps, apply (EVar(fn.Target,span)) (args @ fn.Defaults)

    let private call fn args span =
        let parameters = fn.Parameters |> List.map (fun p -> p.Name,p.Default.IsSome)
        match positions parameters args with
        | Error(at,message) -> fail at message
        | Ok indices ->
            let values = args |> List.map value
            let temporaries =
                List.map2 (fun i arg -> i,($"#input{i}",arg)) indices values
            let ordered =
                fn.Parameters |> List.mapi (fun i p ->
                    match List.tryFind (fst >> (=) i) temporaries, p.Default with
                    | Some(_, (name,v)),_ -> EVar(name,Ast.spanOfExpr v)
                    | None,Some v -> v
                    | _ -> fail span $"Missing required parameter '{p.Name}'")
            let body = apply (EVar(fn.Target,span)) ordered
            // Evaluate supplied expressions once, in source order, even after reordering.
            List.foldBack (fun (_, (name,v)) e -> ELet(name,v,e,false,None,0,span)) temporaries body

    let private bind name fn env =
        if fn.Parameters.IsEmpty then Map.remove name env else Map.add name fn env
    let private shadow ps env = List.fold (fun scope (p: Param) -> Map.remove p.Name scope) env ps
    let private patternScope pattern env = Set.fold (fun scope n -> Map.remove n scope) env (IncludeResolver.collectPatternBindings pattern)
    // Keep source parameter names and locations on the public wrapper. Give the
    // implementation distinct binding locations for resolved symbol identity.
    let private plain ps =
        if ps |> List.exists (fun (p: Param) -> p.Default.IsSome) then
            ps |> List.map (fun p -> { p with Default = None; Span = { p.Span with End = p.Span.Start } })
        else ps

    let private lowerCalls program =
        let rec rewrite (env: Map<string,Function>) expr =
            let visit = rewrite env
            match expr with
            | EApply _ ->
                let rec flatten args = function
                    | EApply(f,a,_) -> flatten (a::args) f
                    | f -> f,args
                let head,args = flatten [] expr
                match head with
                | EVar(n,_) when env.ContainsKey n && List.exists (label >> Option.isSome) args ->
                    call env[n] (List.map visit args) (Ast.spanOfExpr expr)
                | _ -> mapExpressionChildren (fun _ -> id) visit expr
            | ELambda(p,e,s) -> ELambda(p,rewrite (Map.remove p.Name env) e,s)
            | EFor(n,v,e,s) -> EFor(n,visit v,rewrite (Map.remove n env) e,s)
            | ELetPattern(p,v,e,s) -> ELetPattern(p,visit v,rewrite (patternScope p env) e,s)
            | EMatch(v,cases,s) ->
                EMatch(visit v,cases |> List.map (fun (p,g,b,at) ->
                    let inner = rewrite (patternScope p env)
                    p,Option.map inner g,inner b,at),s)
            | ELet(n,v,b,r,t,count,s) ->
                let rec split k = function
                    | ELambda(p,e,_) when k > 0 ->
                        let ps,body = split (k-1) e
                        p::ps,body
                    | body -> [],body
                let ps,body = split count v
                let fn = declaration n ps
                let scope = bind n fn env
                let value = rewriteBody (if r then scope else env) n fn r body s
                let rest = rewrite scope b
                let rest =
                    if fn.Defaults.IsEmpty then rest
                    else
                        let args,inner = wrapper false fn s
                        ELet(n,lambda args inner,rest,false,None,args.Length,s)
                ELet(fn.Target,lambda (plain ps) value,rest,r,t,count,s)
            | ELetRecGroup(bs,b,s) ->
                let scope,bindings = group env bs
                ELetRecGroup(bindings,rewrite scope b,s)
            | _ -> mapExpressionChildren (fun _ -> id) visit expr
        and rewriteBody env name fn recursive body span =
            let result = rewrite (shadow fn.Parameters env) body
            if recursive && not fn.Defaults.IsEmpty then
                let ps,v = wrapper true fn span
                ELet(name,lambda ps v,result,false,None,ps.Length,span)
            else result
        and group env bs =
            let scope = List.fold (fun env (n,ps,_,_,_) -> bind n (declaration n ps) env) env bs
            let bindings = bs |> List.collect (fun (n,ps,t,e,s) ->
                let fn = scope[n]
                let body = rewrite (shadow ps scope) e
                [ yield fn.Target,plain ps,t,body,s
                  if not fn.Defaults.IsEmpty then
                    let args,v = wrapper false fn s
                    yield n,args,None,v,s ])
            scope,bindings
        let mutable env = Map.empty
        let rec statement attributes stmt =
            let attrs inner =
                if List.isEmpty attributes then inner else SAttributed(attributes,inner,Ast.spanOfStmt stmt)
            match stmt with
            | SAttributed(a,inner,_) -> statement (attributes @ a) inner
            | SLet(n,ps,t,e,r,x,s) ->
                let fn = declaration n ps
                let scope = bind n fn env
                let body = rewriteBody (if r then scope else env) n fn r e s
                env <- scope
                if fn.Defaults.IsEmpty then [attrs (SLet(n,ps,t,body,r,x,s))]
                else
                    let args,v = wrapper false fn s
                    let implementation = SLet(fn.Target,plain ps,t,body,r,false,s)
                    let visibility = attributes |> List.filter (fun a -> a.Name = "private")
                    [ if visibility.IsEmpty then implementation else SAttributed(visibility,implementation,s)
                      attrs (SLet(n,args,None,v,false,x,s)) ]
            | SLetRecGroup(bs,x,s) ->
                let scope,bindings = group env bs
                env <- scope
                [attrs (SLetRecGroup(bindings,x,s))]
            | SLetPattern(p,v,x,s) ->
                let value = rewrite env v
                env <- patternScope p env
                [attrs (SLetPattern(p,value,x,s))]
            | stmt -> [attrs (mapProgram (rewrite env) stmt)]
        List.collect (statement []) program

    let lower program = if Ast.usesCallSyntax program then lowerCalls program else program
