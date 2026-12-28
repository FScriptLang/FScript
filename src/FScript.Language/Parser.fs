namespace FScript.Language

module Parser =
    type private TokenStream(tokens: Token array) =
        let mutable index = 0
        member _.Peek() = tokens.[index]
        member _.PeekAt(offset: int) = tokens.[index + offset]
        member _.TokenAt(i: int) = tokens.[i]
        member _.Index = index
        member _.Mark() = index
        member _.Restore(mark: int) = index <- mark
        member _.Next() =
            let t = tokens.[index]
            index <- index + 1
            t
        member _.Match(kind) =
            if tokens.[index].Kind = kind then
                index <- index + 1
                true
            else
                false
        member _.Expect(kind, message) =
            let t = tokens.[index]
            if t.Kind = kind then
                index <- index + 1
                t
            else
                raise (ParseException { Message = message; Span = t.Span })
        member _.ExpectIdent(message) =
            let t = tokens.[index]
            match t.Kind with
            | Ident _ ->
                index <- index + 1
                t
            | _ -> raise (ParseException { Message = message; Span = t.Span })
        member _.AtEnd = tokens.[index].Kind = EOF
        member _.SkipNewlines() =
            while tokens.[index].Kind = Newline do index <- index + 1

    let private mkSpanFrom a b = Span.merge a b

    // A dotted field is shorthand for nested shapes or patterns. Merge siblings
    // before lowering so a shared prefix is checked just once.
    let private expandFields context nest (fields: ((string * Span) list * 'a) list) =
        let rec expand prefix entries =
            entries
            |> List.groupBy (fun (path,_) -> fst (List.head path))
            |> List.map (fun (name, group) ->
                let path, value = List.head group
                let fullName = prefix + name
                let leaf = List.isEmpty path.Tail
                for other,_ in group.Tail do
                    if leaf || List.isEmpty other.Tail then
                        let issue = if leaf && List.isEmpty other.Tail then "Duplicate" else "Overlapping"
                        raise (ParseException { Message = $"{issue} field '{fullName}' in {context}"; Span = snd other.Head })
                if leaf then name, value
                else
                    let children = group |> List.map (fun (parts,v) -> parts.Tail,v)
                    name, nest (snd path.Head) (expand (fullName + ".") children))
        expand "" fields

    type private UnionParameter =
        { CaseName: string
          Binding: string
          BindingSpan: Span
          PatternSpan: Span }

    // Keep the lambda chain intact for arity and return annotations. Match the
    // arguments at body entry, in source order, preserving later shadowing.
    let private bindParameters (parameters: ResizeArray<Param * UnionParameter option>) body =
        let args = ResizeArray<Param>(parameters.Count)
        for parameter, _ in parameters do args.Add parameter
        let mutable result = body
        for i = parameters.Count - 1 downto 0 do
            let parameter, pattern = parameters.[i]
            match pattern with
            | None -> ()
            | Some p ->
                let mutable shadowed = false
                for j = i + 1 to parameters.Count - 1 do
                    let later, _ = parameters.[j]
                    if later.Name = p.Binding then shadowed <- true
                    if later.Name = parameter.Name then
                        args.[i] <- { parameter with Name = $"{parameter.Name} #{i + 1}" }
                let payload = if shadowed then PWildcard p.BindingSpan else PVar(p.Binding, p.BindingSpan)
                let pattern = PUnionCase(None, p.CaseName, Some payload, p.PatternSpan)
                let target = EVar(args.[i].Name, parameter.Span)
                result <- EMatch(target, [pattern, None, result, p.PatternSpan], Span.merge parameter.Span (Ast.spanOfExpr result))
        args, result

    let private isStartAtom (k: TokenKind) =
        match k with
        | Ident _ | IntLit _ | FloatLit _ | StringLit _ | InterpString _ | BoolLit _ | LParen | LBracket | LBrace | Let | Fun | If | Raise | For | Match | Typeof | Nameof | Tilde -> true
        | _ -> false

    let private isUpperIdent (name: string) =
        not (System.String.IsNullOrEmpty name) && System.Char.IsUpper(name.[0])

    let private isStartPatternAtom (k: TokenKind) =
        match k with
        | Ident _ | IntLit _ | FloatLit _ | StringLit _ | BoolLit _ | LBracket | LParen | LBrace | Tilde -> true
        | _ -> false

    // Scalar operators share precedence with expressions. Collection operators
    // and pipelines cannot produce literal patterns. Cons has its own grammar.
    let private constantPrecedence = function
        | Star | Slash | Percent -> 10
        | Plus | Minus -> 9
        | BitAnd -> 8
        | BitXor -> 7
        | BitOr -> 6
        | Equals | Less | Greater | LessEqual | GreaterEqual -> 3
        | AndAnd -> 2
        | OrOr -> 1
        | _ -> -1

    let private flagOperand = function
        | PUnionCase(Some qualifier, name, None, span) -> FlagMember(qualifier, name, span)
        | PFlagExpression(expr, _) -> expr
        | other ->
            raise (ParseException { Message = "Expected an integer literal or a qualified flag enum constant"; Span = Ast.spanOfPattern other })

    // Fold before inference so bounded integer checks and exhaustiveness see
    // the same literal as if it had been written directly. Never evaluate code.
    let private constantPattern (op: Token) left right span =
        let literal value = PLiteral(value, span)
        let invalid message = raise (ParseException { Message = message; Span = op.Span })
        let compareNumbers a b =
            match op.Kind with
            | Less -> literal (LBool(a < b))
            | Greater -> literal (LBool(a > b))
            | LessEqual -> literal (LBool(a <= b))
            | GreaterEqual -> literal (LBool(a >= b))
            | _ -> invalid "Invalid operator for numeric pattern constants"
        match op.Kind, left, right with
        | (BitAnd | BitOr | BitXor), _, _ ->
            let operation = match op.Kind with BitAnd -> AndBits | BitXor -> XorBits | _ -> OrBits
            match left, right with
            | PLiteral(LInt a,_), PLiteral(LInt b,_) -> literal (LInt(operation.Apply(a,b)))
            | _ -> PFlagExpression(FlagBinary(operation, flagOperand left, flagOperand right), span)
        | Equals, PLiteral(a,_), PLiteral(b,_) ->
            match a,b with
            | LInt _,LInt _ | LFloat _,LFloat _ | LString _,LString _ | LBool _,LBool _ -> literal (LBool(a = b))
            | _ -> invalid "Equality in a constant pattern requires literals of the same type"
        | AndAnd, PLiteral(LBool a,_), PLiteral(LBool b,_) -> literal (LBool(a && b))
        | OrOr, PLiteral(LBool a,_), PLiteral(LBool b,_) -> literal (LBool(a || b))
        | kind, PLiteral(LInt a,_), PLiteral(LInt b,_) ->
            match kind with
            | Plus -> literal (LInt(a + b))
            | Minus -> literal (LInt(a - b))
            | Star -> literal (LInt(a * b))
            | Slash | Percent when b = 0L -> invalid "Division by zero in constant pattern"
            | Slash | Percent when a = System.Int64.MinValue && b = -1L -> invalid "Integer division overflow in constant pattern"
            | Slash -> literal (LInt(a / b))
            | Percent -> literal (LInt(a % b))
            | _ -> compareNumbers a b
        | kind, PLiteral(LFloat a,_), PLiteral(LFloat b,_) ->
            let number n =
                if System.Double.IsInfinity n || System.Double.IsNaN n then invalid "Expected a finite float in constant pattern"
                literal (LFloat n)
            match kind with
            | Plus -> number (a + b)
            | Minus -> number (a - b)
            | Star -> number (a * b)
            | Slash when b = 0.0 -> invalid "Division by zero in constant pattern"
            | Slash -> number (a / b)
            | _ -> compareNumbers a b
        | _ -> invalid "Pattern operators require compatible literal constants. Use a guard for runtime values."

    let private parseLiteral (t: Token) =
        match t.Kind with
        | IntLit v -> LInt v
        | FloatLit v -> LFloat v
        | StringLit v -> LString v
        | BoolLit v -> LBool v
        | _ -> raise (ParseException { Message = "Expected literal"; Span = t.Span })

    let rec private parseProgramWithSourceNameAndOrigin (captureFieldLabels: (Span -> Token list -> unit) option) (sourceName: string option) (startLine: int) (startColumn: int) (src: string) : Program =
        let tokens = Lexer.tokenizeArrayWithSourceNameAndOrigin sourceName startLine startColumn src
        let stream = TokenStream(tokens)

        // Keep "use" available as an identifier outside binding heads.
        let useBinding () =
            match stream.PeekAt(1).Kind with
            | Ident _ -> stream.PeekAt(2).Kind = Equals || stream.PeekAt(2).Kind = Colon
            | _ -> false

        // Save the result before cleanup. Names introduced by the body
        // cannot shadow the resource in the cleanup call.
        let disposeAfter name span body =
            let result = "#useResult"
            // Multiple file-level resources share the same final expression.
            // Include the acquisition site so each generated local is distinct.
            let at = mkSpanFrom span (Ast.spanOfExpr body)
            let dispose = EFieldGet(EVar(name,span), Ast.disposeMember, span)
            let cleanup = EApply(dispose, EUnit span, span)
            let finish = ELet("_", cleanup, EVar(result,at), false, None, 0, at)
            ELet(result, body, finish, false, None, 0, at)

        let fieldPath message =
            let rec loop acc =
                let token = stream.ExpectIdent message
                let name = match token.Kind with Ident n -> n | _ -> failwith "Expected identifier"
                let path = (name,token.Span)::acc
                if stream.Match Dot then loop path else List.rev path
            loop []

        // Lower a dotted update to ordinary copies. Each intermediate receiver
        // is evaluated once. Thread the updated root through the assignments
        // in source order, even when sibling paths are interleaved.
        let recordUpdate structural target updates span =
            let make structural target fields at =
                if structural then EStructuralRecordUpdate(target,fields,at)
                else ERecordUpdate(target,fields,at)
            if updates |> List.forall (fun (path,_) -> List.length path = 1) then
                make structural target (updates |> List.map (fun (path,value) -> fst path.Head,value)) span
            else
                let mutable previous = []
                for path,_ in updates do
                    let names = List.map fst path
                    let rec overlaps left right =
                        match left,right with
                        | [],_ | _,[] -> true
                        | a::xs,b::ys -> a = b && overlaps xs ys
                    if previous |> List.exists (overlaps names) then
                        let label = String.concat "." names
                        raise (ParseException { Message = $"Overlapping record update path '{label}'"; Span = snd path.Head })
                    previous <- names::previous
                let rec set depth receiver path value =
                    match path with
                    | [] -> value
                    | [name,at] -> make (structural && depth = 0) receiver [name,value] at
                    | (name,at)::rest ->
                        let local = $"#update{at.Start.Line}_{at.Start.Column}"
                        let current = EVar(local,at)
                        let child = EFieldGet(current,name,at)
                        let copy = make (structural && depth = 0) current [name,set (depth+1) child rest value] at
                        ELet(local,receiver,copy,false,None,0,span)
                updates |> List.fold (fun current (path,value) -> set 0 current path value) target

        let fieldLabels () = captureFieldLabels |> Option.map (fun _ -> ResizeArray<Token>())
        let addFieldLabel labels token =
            labels |> Option.iter (fun (items: ResizeArray<Token>) -> items.Add token)
        let recordFieldLabels span labels =
            match captureFieldLabels, labels with
            | Some capture, Some (items: ResizeArray<Token>) -> capture span (List.ofSeq items)
            | _ -> ()

        let parseSingleExpression (originLine: int) (originColumn: int) (exprText: string) =
            let parsed = parseProgramWithSourceNameAndOrigin captureFieldLabels sourceName originLine originColumn exprText
            match parsed with
            | [ SExpr expr ] -> expr
            | _ ->
                raise (ParseException { Message = "Interpolation placeholders must contain a single expression"; Span = stream.Peek().Span })

        let parseInterpolatedString (raw: string) (span: Span) : Expr =
            let parts = ResizeArray<InterpolatedPart>()
            let text = System.Text.StringBuilder()

            let flushText () =
                if text.Length > 0 then
                    parts.Add(IPText (text.ToString()))
                    text.Clear() |> ignore

            let rec readPlaceholder (s: string) (start: int) =
                let mutable i = start
                let mutable depth = 1
                let mutable inString = false
                let mutable escaped = false

                while i < s.Length && depth > 0 do
                    let ch = s.[i]
                    if inString then
                        if escaped then
                            escaped <- false
                            i <- i + 1
                        else
                            match ch with
                            | '\\' -> escaped <- true; i <- i + 1
                            | '"' -> inString <- false; i <- i + 1
                            | _ -> i <- i + 1
                    else
                        match ch with
                        | '"' -> inString <- true; i <- i + 1
                        | '{' -> depth <- depth + 1; i <- i + 1
                        | '}' -> depth <- depth - 1; i <- i + 1
                        | _ -> i <- i + 1

                if depth <> 0 then
                    raise (ParseException { Message = "Unterminated interpolation placeholder"; Span = span })

                let exprText = s.Substring(start, i - start - 1)
                if System.String.IsNullOrWhiteSpace(exprText) then
                    raise (ParseException { Message = "Interpolation placeholder cannot be empty"; Span = span })
                let mutable originLine = span.Start.Line
                let mutable originColumn = span.Start.Column + 2
                for offset = 0 to start - 1 do
                    if s.[offset] = '\n' then
                        originLine <- originLine + 1
                        originColumn <- 1
                    else
                        originColumn <- originColumn + 1
                let expr = parseSingleExpression originLine originColumn exprText
                expr, i

            let mutable i = 0
            while i < raw.Length do
                match raw.[i] with
                | '{' when i + 1 < raw.Length && raw.[i + 1] = '{' ->
                    text.Append('{') |> ignore
                    i <- i + 2
                | '}' when i + 1 < raw.Length && raw.[i + 1] = '}' ->
                    text.Append('}') |> ignore
                    i <- i + 2
                | '{' ->
                    flushText ()
                    let expr, nextIdx = readPlaceholder raw (i + 1)
                    parts.Add(IPExpr expr)
                    i <- nextIdx
                | '}' ->
                    raise (ParseException { Message = "Unescaped '}' in interpolated string"; Span = span })
                | '\\' when i + 1 < raw.Length ->
                    let next = raw.[i + 1]
                    match next with
                    | 'n' -> text.Append('\n') |> ignore
                    | 't' -> text.Append('\t') |> ignore
                    | '"' -> text.Append('"') |> ignore
                    | '\\' -> text.Append('\\') |> ignore
                    | _ -> text.Append(next) |> ignore
                    i <- i + 2
                | ch ->
                    text.Append(ch) |> ignore
                    i <- i + 1

            flushText ()
            let finalParts =
                if parts.Count = 0 then [ IPText "" ] else parts |> Seq.toList
            EInterpolatedString(finalParts, span)

        let consumeLayoutSeparators () =
            let mutable consumed = false
            let mutable progress = true
            while progress do
                progress <- false
                while stream.Match(Newline) do
                    consumed <- true
                    progress <- true
                while stream.Match(Indent) do
                    consumed <- true
                    progress <- true
                while stream.Match(Dedent) do
                    consumed <- true
                    progress <- true
            consumed

        let hasNonLayoutTokenBeforeOnSameLine (tokenIndex: int) (line: int) =
            let mutable i = tokenIndex - 1
            let mutable keepSearching = true
            let mutable foundSameLine = false
            while keepSearching && i >= 0 do
                let tok = stream.TokenAt(i)
                match tok.Kind with
                | Newline ->
                    keepSearching <- false
                | Indent
                | Dedent ->
                    i <- i - 1
                | _ ->
                    foundSameLine <- tok.Span.Start.Line = line
                    keepSearching <- false
            foundSameLine

        let hasNonLayoutTokenAfterOnSameLine (tokenIndex: int) (line: int) =
            let mutable i = tokenIndex + 1
            let mutable keepSearching = true
            let mutable foundSameLine = false
            while keepSearching && i < tokens.Length do
                let tok = stream.TokenAt(i)
                match tok.Kind with
                | Newline
                | Indent
                | Dedent ->
                    i <- i + 1
                | _ ->
                    foundSameLine <- tok.Span.Start.Line = line
                    keepSearching <- false
            foundSameLine

        let mutable allowIndentedApplication = true
        let mutable allowBinaryNewlineSkipping = true

        let parseQualifiedTypeName () : string =
            let first = stream.ExpectIdent("Expected type name")
            let firstName =
                match first.Kind with
                | Ident n -> n
                | _ -> ""
            let parts = ResizeArray<string>()
            parts.Add(firstName)
            let mutable keepGoing = true
            while keepGoing && stream.Match(Dot) do
                let next = stream.ExpectIdent("Expected identifier after '.' in qualified type name")
                match next.Kind with
                | Ident n -> parts.Add(n)
                | _ -> ()
                keepGoing <- true
            String.concat "." parts

        let builtInTypeNames =
            set [ "unit"; "int"; "float"; "numeric"; "bitwise"; "bool"; "string"; "type"
                  "list"; "List"; "option"; "Option"; "task"; "Task"; "map"; "Map" ]

        let parseTypeParameters () =
            if stream.Match(Less) then
                let seen = System.Collections.Generic.HashSet<string>()
                let parameter () =
                    let token = stream.Peek()
                    match token.Kind with
                    | TypeVariable name when seen.Add name ->
                        stream.Next() |> ignore
                        name
                    | TypeVariable name ->
                        raise (ParseException { Message = $"Duplicate type parameter '{name}"; Span = token.Span })
                    | _ ->
                        raise (ParseException { Message = "Expected a type parameter such as 'a"; Span = token.Span })
                let parameters = ResizeArray([ parameter () ])
                while stream.Match(Comma) do parameters.Add(parameter ())
                stream.Expect(Greater, "Expected '>' after type parameters") |> ignore
                List.ofSeq parameters
            else
                []

        let quantify parameters result =
            if List.isEmpty parameters then result else Some (TRForall(parameters, result))

        let signedInteger () =
            let start = stream.Peek().Span
            let negative = stream.Match(Minus)
            let token = stream.Next()
            let span = mkSpanFrom start token.Span
            match token.Kind with
            | IntLit n -> (if negative then -n else n), span
            | MinIntMagnitude when negative -> System.Int64.MinValue, span
            | MinIntMagnitude -> raise (ParseException { Message = "Integer outside signed 64-bit bounds"; Span = span })
            | _ -> raise (ParseException { Message = "Expected a signed integer literal"; Span = span })

        let integerRange () =
            let lower, start = signedInteger ()
            stream.Expect(RangeDots, "Expected '..' between integer bounds") |> ignore
            let upper, finish = signedInteger ()
            let span = mkSpanFrom start finish
            if lower > upper then
                raise (ParseException { Message = "Lower bound exceeds upper bound"; Span = span })
            { Name = None; Lower = lower; Upper = upper }, span

        let rec parseTypeRefAtom () : TypeRef =
            stream.SkipNewlines()
            match stream.Peek().Kind with
            | IntLit _ | Minus | MinIntMagnitude -> TRRange(fst (integerRange ()))
            | Ident _ ->
                let nameToken = stream.Peek()
                let qualified = parseQualifiedTypeName()
                if stream.Match(Less) then
                    if builtInTypeNames.Contains qualified then
                        raise (ParseException { Message = $"Built-in type '{qualified}' uses its existing type syntax"; Span = nameToken.Span })
                    let arguments, _ = parseTypeArguments ()
                    TRApplied(qualified, arguments)
                else
                    TRName qualified
            | TypeVariable name ->
                stream.Next() |> ignore
                TRVariable name
            | LBrace ->
                stream.Next() |> ignore
                let isStructural = stream.Match(Bar)
                let fields = parseInlineFields isStructural false "inline record type"
                if isStructural then
                    stream.Expect(Bar, "Expected '|' in structural record type") |> ignore
                stream.Expect(RBrace, "Expected '}' in inline record type") |> ignore
                if isStructural then
                    TRStructuralRecord fields
                else
                    TRRecord fields
            | LParen ->
                stream.Next() |> ignore
                let first = parseTypeRef()
                if stream.Match(Star) then
                    let items = ResizeArray<TypeRef>()
                    items.Add(first)
                    items.Add(parseTypeRef())
                    while stream.Match(Star) do
                        items.Add(parseTypeRef())
                    stream.Expect(RParen, "Expected ')' in tuple type") |> ignore
                    TRTuple (items |> Seq.toList)
                else
                    stream.Expect(RParen, "Expected ')' in type expression") |> ignore
                    first
            | _ -> raise (ParseException { Message = "Expected type expression"; Span = stream.Peek().Span })

        and parseTypeArguments () =
            let arguments = ResizeArray([ parseTypeRef () ])
            while stream.Match(Comma) do arguments.Add(parseTypeRef ())
            let closing = stream.Expect(Greater, "Expected '>' after type arguments")
            List.ofSeq arguments, closing

        and parseTypeRefPostfix () : TypeRef =
            let mutable t = parseTypeRefAtom()
            let mutable loop = true
            while loop do
                match stream.Peek().Kind with
                | Ident "list" ->
                    stream.Next() |> ignore
                    t <- TRPostfix(t, "list")
                | Ident "option" ->
                    stream.Next() |> ignore
                    t <- TRPostfix(t, "option")
                | Ident "map" ->
                    stream.Next() |> ignore
                    if stream.Match(LBracket) then
                        let keyType = parseTypeRef()
                        stream.Expect(RBracket, "Expected ']' after map key type") |> ignore
                        t <- TRMap(keyType, t)
                    else
                        t <- TRPostfix(t, "map")
                | Ident "task" ->
                    stream.Next() |> ignore
                    t <- TRPostfix(t, "task")
                | _ -> loop <- false
            t

        and parseTypeRef () : TypeRef =
            let left = parseTypeRefPostfix()
            if stream.Match(Arrow) then
                let right = parseTypeRef()
                TRFun(left, right)
            else
                left

        and parseInlineFields structural allowLayout context =
            let closing = if structural then Bar else RBrace
            if stream.Peek().Kind = closing then
                raise (ParseException { Message = "Inline record type must define at least one field"; Span = stream.Peek().Span })
            let parseField () =
                if allowLayout then stream.SkipNewlines()
                let path = fieldPath $"Expected field name in {context}"
                if allowLayout then stream.SkipNewlines()
                stream.Expect(Colon, $"Expected ':' after {context} field name") |> ignore
                path, parseTypeRef()
            let fields = ResizeArray<_>()
            fields.Add(parseField())
            while stream.Match(Semicolon) do
                if stream.Peek().Kind <> closing then fields.Add(parseField())
            let record = if structural then TRStructuralRecord else TRRecord
            expandFields context (fun _ -> record) (List.ofSeq fields)

        and parseParam (receiver: (Span -> unit) option) : Param * UnionParameter option =
            stream.SkipNewlines()
            match stream.Peek().Kind with
            | Ident n ->
                let tok = stream.Next()
                { Name = n; Annotation = None; Default = None; Span = tok.Span }, None
            | LParen ->
                let lp = stream.Next()
                stream.SkipNewlines()
                if stream.Match(RParen) then
                    let rp = stream.TokenAt(stream.Index - 1)
                    { Name = "()"; Annotation = Some (TRName "unit"); Default = None; Span = mkSpanFrom lp.Span rp.Span }, None
                else
                    // Contextual: (this: T) still binds an ordinary parameter named this.
                    if stream.Peek().Kind = Ident "this" then
                        let mark = stream.Mark()
                        let marker = stream.Next()
                        stream.SkipNewlines()
                        match stream.Peek().Kind, receiver with
                        | Ident _, Some register -> register marker.Span
                        | Ident _, None ->
                            raise (ParseException { Message = "'this' requires the first parameter of a top-level function"; Span = marker.Span })
                        | _ -> stream.Restore mark
                    let nameTok = stream.ExpectIdent("Expected parameter name in annotated parameter")
                    let name =
                        match nameTok.Kind with
                        | Ident n -> n
                        | _ -> ""
                    stream.SkipNewlines()
                    match stream.Peek().Kind with
                    | Ident binding when isUpperIdent name && not (isUpperIdent binding) && binding <> "_" ->
                        let payload = stream.Next()
                        stream.SkipNewlines()
                        let rp = stream.Expect(RParen, "Expected ')' after union parameter")
                        let span = mkSpanFrom lp.Span rp.Span
                        // Parentheses cannot occur in identifiers. Keep the source spelling
                        // for signature help and debugger parameter display.
                        let parameter = { Name = $"({name} {binding})"; Annotation = None; Default = None; Span = span }
                        parameter, Some { CaseName = name; Binding = binding; BindingSpan = payload.Span
                                          PatternSpan = mkSpanFrom nameTok.Span payload.Span }
                    | _ ->
                        stream.Expect(Colon, "Expected ':' in annotated parameter") |> ignore
                        let anno = parseTypeRef()
                        let fallback = if stream.Match(Equals) then Some(parseExpr()) else None
                        let rp = stream.Expect(RParen, "Expected ')' after annotated parameter")
                        { Name = name; Annotation = Some anno; Default = fallback; Span = mkSpanFrom lp.Span rp.Span }, None
            | _ -> raise (ParseException { Message = "Expected parameter"; Span = stream.Peek().Span })

        and parseParamsAligned receiver : ResizeArray<Param * UnionParameter option> =
            let args = ResizeArray<Param * UnionParameter option>()
            let mutable argsDone = false
            let mutable firstParamColumn: int option = None
            while not argsDone do
                let mutable sawNewline = false
                while stream.Match(Newline) do
                    sawNewline <- true
                while stream.Match(Indent) do ()
                while stream.Match(Dedent) do ()
                match stream.Peek().Kind with
                | Ident _
                | LParen ->
                    let param, pattern = parseParam (if args.Count = 0 then receiver else None)
                    if param.Default.IsNone && args.Count > 0 && (fst args[args.Count - 1]).Default.IsSome then
                        raise (ParseException { Message = "Required parameters must precede optional parameters"; Span = param.Span })
                    match firstParamColumn with
                    | None -> firstParamColumn <- Some param.Span.Start.Column
                    | Some firstCol ->
                        if sawNewline && param.Span.Start.Column <> firstCol then
                            raise (ParseException { Message = "Multiline let parameter columns must align"; Span = param.Span })
                    args.Add(param, pattern)
                | _ ->
                    argsDone <- true
            args

        and parseTypeDecl (backendImport: Attribute option) : Stmt =
            let typeTok = stream.Expect(Type, "Expected 'type'")
            let isRec = stream.Match(Rec)
            let isPrivate = stream.Match(Private)
            let privateFields = ResizeArray<string>()
            let nameTok = stream.ExpectIdent("Expected identifier after 'type'")
            let name =
                match nameTok.Kind with
                | Ident n -> n
                | _ -> ""
            let typeParameters = parseTypeParameters ()
            if not typeParameters.IsEmpty && builtInTypeNames.Contains name then
                raise (ParseException { Message = $"Built-in type name '{name}' is reserved"; Span = nameTok.Span })
            if not typeParameters.IsEmpty && backendImport.IsSome then
                raise (ParseException { Message = "Imported type definitions require a concrete representation"; Span = nameTok.Span })
            stream.SkipNewlines()
            stream.Expect(Equals, "Expected '=' in type declaration") |> ignore
            let mutable hasOuterIndent = false
            if stream.Match(Newline) then
                while stream.Match(Newline) do ()
                if stream.Match(Indent) then
                    hasOuterIndent <- true

            let labels = fieldLabels ()
            let parseRecordDecl () =
                let lbIndex = stream.Index
                let lb = stream.Expect(LBrace, "Expected '{' in record type declaration")
                if not (hasNonLayoutTokenAfterOnSameLine lbIndex lb.Span.Start.Line) then
                    raise (ParseException { Message = "Opening '{' cannot be on its own line; keep it with the first field"; Span = lb.Span })
                let fields = ResizeArray<string * TypeRef>()
                let parseField () =
                    stream.SkipNewlines()
                    let start = stream.Peek()
                    let hidden = stream.Match(Private)
                    let fieldTok = stream.ExpectIdent("Expected field name in type declaration")
                    let fieldName =
                        match fieldTok.Kind with
                        | Ident n -> n
                        | _ -> ""
                    stream.SkipNewlines()
                    stream.Expect(Colon, "Expected ':' after field name") |> ignore
                    let fieldType = parseTypeRef()
                    addFieldLabel labels fieldTok
                    fields.Add(fieldName, fieldType)
                    if hidden then privateFields.Add fieldName
                    start.Span.Start.Column
                let firstFieldColumn = parseField()
                let mutable doneFields = false
                while not doneFields do
                    if stream.Match(Semicolon) then
                        if stream.Peek().Kind <> RBrace then
                            parseField() |> ignore
                        else
                            doneFields <- true
                    else
                        let mutable sawNewline = false
                        while stream.Match(Newline) do
                            sawNewline <- true
                        while stream.Match(Indent) do ()
                        while stream.Match(Dedent) do ()
                        if sawNewline then
                            match stream.Peek().Kind with
                            | RBrace -> doneFields <- true
                            | Private | Ident _ ->
                                let fieldColumn = parseField()
                                if fieldColumn <> firstFieldColumn then
                                    raise (ParseException { Message = "Type declaration fields must align"; Span = stream.Peek().Span })
                            | _ ->
                                raise (ParseException { Message = "Expected field or '}' in record type declaration"; Span = stream.Peek().Span })
                        else
                            doneFields <- true
                let rbIndex = stream.Index
                let rb = stream.Expect(RBrace, "Expected '}' in record type declaration")
                if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                    raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last field"; Span = rb.Span })
                fields |> Seq.toList, [], rb.Span

            let parseUnionDecl () =
                let cases = ResizeArray<string * TypeRef option>()
                let parseCase () =
                    stream.SkipNewlines()
                    stream.Match(Bar) |> ignore
                    let caseTok = stream.ExpectIdent("Expected union case name")
                    let caseName =
                        match caseTok.Kind with
                        | Ident n -> n
                        | _ -> ""
                    if not (isUpperIdent caseName) then
                        raise (ParseException { Message = "Union case name must start with uppercase letter"; Span = caseTok.Span })
                    stream.SkipNewlines()
                    let payload =
                        if stream.Match(Of) then
                            Some (parseTypeRef())
                        else
                            None
                    cases.Add(caseName, payload)
                    caseTok.Span
                let mutable lastSpan = (parseCase()).End
                let mutable doneCases = false
                while not doneCases do
                    let mutable sawNewline = false
                    while stream.Match(Newline) do
                        sawNewline <- true
                    while stream.Match(Indent) do ()
                    if stream.Peek().Kind = Bar then
                        let s = parseCase()
                        lastSpan <- s.End
                    elif sawNewline then
                        doneCases <- true
                    else
                        doneCases <- true
                [], (cases |> Seq.toList), { Start = lastSpan; End = lastSpan }

            let mutable bounds = None
            let fields, cases, endSpan =
                match stream.Peek().Kind with
                | IntLit _ | Minus | MinIntMagnitude ->
                    if isRec || not typeParameters.IsEmpty || backendImport.IsSome || builtInTypeNames.Contains name then
                        raise (ParseException { Message = "Expected a plain integer range declaration with a new type name"; Span = nameTok.Span })
                    let range, span = integerRange ()
                    bounds <- Some range
                    [], [], span
                | LBrace -> parseRecordDecl()
                | Bar | Ident _ -> parseUnionDecl()
                | _ -> raise (ParseException { Message = "Expected record, union or integer range type declaration body"; Span = stream.Peek().Span })

            if hasOuterIndent then
                stream.SkipNewlines()
                if not (stream.Match(Dedent)) then
                    raise (ParseException { Message = "Expected dedent after type declaration"; Span = stream.Peek().Span })
                while stream.Match(Dedent) do ()
            let import =
                backendImport
                |> Option.map (fun attribute ->
                    match attribute.Arguments with
                    | [ modulePath; memberName ] when not (System.String.IsNullOrWhiteSpace modulePath) && not (System.String.IsNullOrWhiteSpace memberName) ->
                        { ModulePath = modulePath; MemberName = memberName; Span = attribute.Span }
                    | _ -> raise (ParseException { Message = "Import requires module path and member name: [<Import(\"module/path\", \"Member\")>]"; Span = attribute.Span }))
            let span = mkSpanFrom typeTok.Span endSpan
            recordFieldLabels span labels
            SType { Name = name; TypeParameters = typeParameters; IsRecursive = isRec; IsPrivate = isPrivate; PrivateFields = Set.ofSeq privateFields; Bounds = bounds; Fields = fields; Cases = cases; Import = import; Span = span }

        and parsePattern () : Pattern =
            stream.SkipNewlines()
            let t = stream.Peek()
            match t.Kind with
            | Tilde ->
                stream.Next() |> ignore
                let operand = parsePattern()
                let span = mkSpanFrom t.Span (stream.PeekAt(-1).Span)
                match operand with
                | PLiteral(LInt n,_) -> PLiteral(LInt(~~~n), span)
                | _ -> PFlagExpression(FlagComplement(flagOperand operand), span)
            | Minus when (match stream.PeekAt(1).Kind with FloatLit _ -> true | _ -> false) ->
                stream.Next() |> ignore
                let value = stream.Next()
                match value.Kind with
                | FloatLit n -> PLiteral(LFloat(-n), mkSpanFrom t.Span value.Span)
                | _ -> failwith "Expected float"
            | Minus | MinIntMagnitude ->
                let n, span = signedInteger ()
                PLiteral(LInt n, span)
            | Ident name when name = "_" ->
                let t = stream.Next()
                PWildcard t.Span
            | Ident name ->
                let t = stream.Next()
                if stream.Match(Dot) then
                    let mutable name = name
                    let mutable caseTok = stream.ExpectIdent("Expected union case name after '.'")
                    while stream.Match(Dot) do
                        match caseTok.Kind with Ident part -> name <- name + "." + part | _ -> ()
                        caseTok <- stream.ExpectIdent("Expected case name after '.'")
                    let caseName =
                        match caseTok.Kind with
                        | Ident n -> n
                        | _ -> ""
                    if not (isUpperIdent caseName) then
                        raise (ParseException { Message = "Union case name must start with uppercase letter"; Span = caseTok.Span })
                    if isStartPatternAtom (stream.Peek().Kind) then
                        let p = parsePattern()
                        PUnionCase(Some name, caseName, Some p, mkSpanFrom t.Span (Ast.spanOfPattern p))
                    else
                        PUnionCase(Some name, caseName, None, mkSpanFrom t.Span caseTok.Span)
                else
                    match name with
                    | "None" -> PNone t.Span
                    | "Some" ->
                        let p = parsePattern()
                        PSome(p, mkSpanFrom t.Span (Ast.spanOfPattern p))
                    | _ when isUpperIdent name ->
                        if isStartPatternAtom (stream.Peek().Kind) then
                            let p = parsePattern()
                            PUnionCase(None, name, Some p, mkSpanFrom t.Span (Ast.spanOfPattern p))
                        else
                            PUnionCase(None, name, None, t.Span)
                    | _ -> PVar(name, t.Span)
            | IntLit _ | FloatLit _ | StringLit _ | BoolLit _ ->
                let t = stream.Next()
                PLiteral(parseLiteral t, t.Span)
            | LBracket ->
                let lbIndex = stream.Index
                let lb = stream.Next()
                if not (hasNonLayoutTokenAfterOnSameLine lbIndex lb.Span.Start.Line) then
                    raise (ParseException { Message = "Opening '[' cannot be on its own line; keep it with the first element"; Span = lb.Span })
                if stream.Match(RBracket) then
                    PNil (mkSpanFrom lb.Span lb.Span)
                else
                    let first = parsePatternCons()
                    let elements = ResizeArray<Pattern>()
                    elements.Add(first)
                    while stream.Match(Semicolon) do
                        if stream.Peek().Kind <> RBracket then
                            elements.Add(parsePatternCons())
                    let rbIndex = stream.Index
                    let rb = stream.Expect(RBracket, "Expected ']' in list pattern")
                    if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                        raise (ParseException { Message = "Closing ']' cannot be on its own line; keep it with the last element"; Span = rb.Span })
                    let listPattern =
                        (elements |> Seq.toList, PNil (mkSpanFrom rb.Span rb.Span))
                        ||> List.foldBack (fun head tail -> PCons(head, tail, mkSpanFrom (Ast.spanOfPattern head) (Ast.spanOfPattern tail)))
                    listPattern
            | LParen ->
                let lp = stream.Next()
                let first = parsePatternCons()
                if stream.Match(Comma) then
                    let elements = ResizeArray<Pattern>()
                    elements.Add(first)
                    elements.Add(parsePatternCons())
                    while stream.Match(Comma) do
                        elements.Add(parsePatternCons())
                    let rp = stream.Expect(RParen, "Expected ')' after tuple pattern")
                    PTuple(elements |> Seq.toList, mkSpanFrom lp.Span rp.Span)
                else
                    stream.Expect(RParen, "Expected ')' after parenthesized pattern") |> ignore
                    first
            | LBrace ->
                let lbIndex = stream.Index
                let lb = stream.Next()
                if not (hasNonLayoutTokenAfterOnSameLine lbIndex lb.Span.Start.Line) then
                    raise (ParseException { Message = "Opening '{' cannot be on its own line; keep it with the first entry"; Span = lb.Span })
                stream.SkipNewlines()
                if stream.Match(RBrace) then
                    PMap([], None, mkSpanFrom lb.Span lb.Span)
                elif stream.Peek().Kind = Bar then
                    // Type-ref pattern: {| Field: type; ... |}
                    stream.Next() |> ignore
                    let fields = parseInlineFields true false "structural record type pattern"
                    stream.Expect(Bar, "Expected '|' in structural record type pattern") |> ignore
                    let rbIndex = stream.Index
                    let rb = stream.Expect(RBrace, "Expected '}' in structural record type pattern")
                    if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                        raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                    PTypeRef(TRStructuralRecord fields, mkSpanFrom lb.Span rb.Span)
                elif stream.Peek().Kind = LBracket then
                    let clauses = ResizeArray<Pattern * Pattern>()
                    let parseClause () =
                        stream.Expect(LBracket, "Expected '[' in map pattern key") |> ignore
                        let keyPattern = parsePatternCons()
                        stream.Expect(RBracket, "Expected ']' in map pattern key") |> ignore
                        stream.SkipNewlines()
                        stream.Expect(Equals, "Expected '=' after map key pattern") |> ignore
                        let valuePattern = parsePatternCons()
                        clauses.Add(keyPattern, valuePattern)

                    parseClause()
                    stream.SkipNewlines()

                    let mutable tailPattern : Pattern option = None
                    let mutable donePattern = false

                    while not donePattern do
                        if stream.Match(Semicolon) then
                            stream.SkipNewlines()
                            if stream.Peek().Kind = RangeDots then
                                stream.Next() |> ignore
                                tailPattern <- Some (parsePatternCons())
                                stream.SkipNewlines()
                                donePattern <- true
                            elif stream.Peek().Kind = LBracket then
                                parseClause()
                                stream.SkipNewlines()
                            elif stream.Peek().Kind = RBrace then
                                donePattern <- true
                            else
                                raise (ParseException { Message = "Expected map pattern clause or '..tail'"; Span = stream.Peek().Span })
                        elif stream.Peek().Kind = RangeDots then
                            stream.Next() |> ignore
                            tailPattern <- Some (parsePatternCons())
                            stream.SkipNewlines()
                            donePattern <- true
                        elif stream.Peek().Kind = LBracket then
                            parseClause()
                            stream.SkipNewlines()
                        else
                            donePattern <- true

                    let rbIndex = stream.Index
                    let rb = stream.Expect(RBrace, "Expected '}' in map pattern")
                    if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                        raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                    PMap(clauses |> Seq.toList, tailPattern, mkSpanFrom lb.Span rb.Span)
                else
                    let mark = stream.Mark()
                    fieldPath "Expected field name in record pattern" |> ignore
                    stream.SkipNewlines()
                    let isTypeRefPattern = stream.Peek().Kind = Colon
                    stream.Restore(mark)

                    if isTypeRefPattern then
                        let fields = parseInlineFields false true "record type pattern"
                        let rbIndex = stream.Index
                        let rb = stream.Expect(RBrace, "Expected '}' in record type pattern")
                        if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                            raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last field"; Span = rb.Span })
                        PTypeRef(TRRecord fields, mkSpanFrom lb.Span rb.Span)
                    else
                        let fields = ResizeArray<_>()
                        let parseField () =
                            stream.SkipNewlines()
                            let path = fieldPath "Expected field name in record pattern"
                            stream.SkipNewlines()
                            stream.Expect(Equals, "Expected '=' in record pattern field") |> ignore
                            let p = parsePatternCons()
                            fields.Add(path, p)
                        parseField()
                        while stream.Match(Semicolon) do
                            if stream.Peek().Kind <> RBrace then
                                parseField()
                        let rbIndex = stream.Index
                        let rb = stream.Expect(RBrace, "Expected '}' in record pattern")
                        if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                            raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last field"; Span = rb.Span })
                        let nest start children =
                            let last = children |> List.last |> snd |> Ast.spanOfPattern
                            PRecord(children, mkSpanFrom start last)
                        PRecord(expandFields "record pattern" nest (List.ofSeq fields), mkSpanFrom lb.Span rb.Span)
            | _ -> raise (ParseException { Message = "Unexpected token in pattern"; Span = t.Span })

        and parseConstantPattern minPrecedence =
            stream.SkipNewlines()
            let start = stream.Peek().Span
            let mutable left = parsePattern()
            while constantPrecedence (stream.Peek().Kind) >= minPrecedence do
                let token = stream.Next()
                let right = parseConstantPattern (constantPrecedence token.Kind + 1)
                left <- constantPattern token left right (mkSpanFrom start (stream.PeekAt(-1).Span))
            left

        and parsePatternCons () : Pattern =
            let left = parseConstantPattern 0
            if stream.Match(Cons) then
                let right = parsePatternCons()
                PCons(left, right, mkSpanFrom (Ast.spanOfPattern left) (Ast.spanOfPattern right))
            else
                left

        and parseEntryExpr () : Expr =
            let previousIndentedApplication = allowIndentedApplication
            let previousBinaryNewlineSkipping = allowBinaryNewlineSkipping
            allowIndentedApplication <- false
            allowBinaryNewlineSkipping <- false
            try
                // Allow expression continuation on next indented line after assignments
                // (for example record fields whose value is a multiline list literal).
                let mutable progress = true
                while progress do
                    progress <- false
                    while stream.Match(Newline) do
                        progress <- true
                    while stream.Match(Indent) do
                        progress <- true
                parseExpr()
            finally
                allowIndentedApplication <- previousIndentedApplication
                allowBinaryNewlineSkipping <- previousBinaryNewlineSkipping

        and parsePrimary () : Expr =
            stream.SkipNewlines()
            let t = stream.Peek()
            match t.Kind with
            | Minus | MinIntMagnitude ->
                let n, span = signedInteger ()
                ELiteral(LInt n, span)
            | IntLit _ | FloatLit _ | StringLit _ | BoolLit _ ->
                let t = stream.Next()
                ELiteral(parseLiteral t, t.Span)
            | InterpString raw ->
                let t = stream.Next()
                parseInterpolatedString raw t.Span
            | Ident name ->
                let t = stream.Next()
                match name with
                | "None" -> ENone t.Span
                | "Some" ->
                    let arg = parsePrimary()
                    ESome(arg, mkSpanFrom t.Span (Ast.spanOfExpr arg))
                | _ -> EVar(name, t.Span)
            | LParen ->
                let lp = stream.Next()
                if stream.Peek().Kind = RParen then
                    let rp = stream.Next()
                    EUnit (mkSpanFrom lp.Span rp.Span)
                else
                    let first = parseExpr()
                    if stream.Match(Comma) then
                        let elements = ResizeArray<Expr>()
                        elements.Add(first)
                        elements.Add(parseExpr())
                        while stream.Match(Comma) do
                            elements.Add(parseExpr())
                        let rp = stream.Expect(RParen, "Expected ')' after tuple expression")
                        ETuple(elements |> Seq.toList, mkSpanFrom lp.Span rp.Span)
                    else
                        let rp = stream.Expect(RParen, "Expected ')' after expression")
                        EParen(first, mkSpanFrom lp.Span rp.Span)
            | LBracket ->
                let lbIndex = stream.Index
                let lb = stream.Next()
                if not (hasNonLayoutTokenAfterOnSameLine lbIndex lb.Span.Start.Line) then
                    raise (ParseException { Message = "Opening '[' cannot be on its own line; keep it with the first element"; Span = lb.Span })
                consumeLayoutSeparators() |> ignore
                if stream.Match(RBracket) then
                    EList([], mkSpanFrom lb.Span lb.Span)
                else
                    let first = parseEntryExpr()
                    if stream.Match(RangeDots) then
                        let second = parseEntryExpr()
                        if stream.Match(Semicolon) || stream.Match(RangeDots) then
                            raise (ParseException { Message = "Invalid range syntax"; Span = stream.Peek().Span })
                        let rb = stream.Expect(RBracket, "Expected ']' in range expression")
                        ERange(first, second, mkSpanFrom lb.Span rb.Span)
                    else
                        let elements = ResizeArray<Expr>()
                        elements.Add(first)
                        let mutable keepParsing = true
                        while keepParsing do
                            let hasSeparator =
                                if stream.Match(Semicolon) then
                                    consumeLayoutSeparators() |> ignore
                                    true
                                else
                                    consumeLayoutSeparators()
                            if hasSeparator && stream.Peek().Kind <> RBracket then
                                elements.Add(parseEntryExpr())
                            else
                                keepParsing <- false
                        let rbIndex = stream.Index
                        let rb = stream.Expect(RBracket, "Expected ']' in list literal")
                        if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                            raise (ParseException { Message = "Closing ']' cannot be on its own line; keep it with the last element"; Span = rb.Span })
                        EList(elements |> Seq.toList, mkSpanFrom lb.Span rb.Span)
            | LBrace ->
                let lbIndex = stream.Index
                let lb = stream.Next()
                if not (hasNonLayoutTokenAfterOnSameLine lbIndex lb.Span.Start.Line) then
                    raise (ParseException { Message = "Opening '{' cannot be on its own line; keep it with the first entry"; Span = lb.Span })
                consumeLayoutSeparators() |> ignore
                if stream.Match(RBrace) then
                    EMap([], mkSpanFrom lb.Span lb.Span)
                else
                    if stream.Match(Bar) then
                        if stream.Peek().Kind = Bar then
                            raise (ParseException { Message = "Structural record literal must define at least one field"; Span = stream.Peek().Span })
                        let mark = stream.Mark()
                        let tryStructuralRecordUpdate () =
                            let baseExpr = parseExpr()
                            stream.SkipNewlines()
                            if not (stream.Match(With)) then
                                stream.Restore(mark)
                                None
                            else
                                consumeLayoutSeparators() |> ignore
                                let updates = ResizeArray<(string * Span) list * Expr>()
                                let parseUpdateField () =
                                    let name = fieldPath "Expected field name in structural record update"
                                    stream.SkipNewlines()
                                    stream.Expect(Equals, "Expected '=' in structural record update field") |> ignore
                                    let value = parseEntryExpr()
                                    updates.Add(name, value)
                                parseUpdateField()
                                let mutable keepParsing = true
                                while keepParsing do
                                    let hasSeparator =
                                        if stream.Match(Semicolon) then
                                            consumeLayoutSeparators() |> ignore
                                            true
                                        else
                                            consumeLayoutSeparators()
                                    if hasSeparator && stream.Peek().Kind <> Bar then
                                        parseUpdateField()
                                    else
                                        keepParsing <- false
                                stream.Expect(Bar, "Expected '|' in structural record update") |> ignore
                                let rbIndex = stream.Index
                                let rb = stream.Expect(RBrace, "Expected '}' in structural record update")
                                if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                                    raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                                Some (recordUpdate true baseExpr (List.ofSeq updates) (mkSpanFrom lb.Span rb.Span))
                        match tryStructuralRecordUpdate() with
                        | Some updateExpr -> updateExpr
                        | None ->
                            let fields = ResizeArray<string * Expr>()
                            let parseField () =
                                let nameTok = stream.ExpectIdent("Expected field name in structural record literal")
                                let name =
                                    match nameTok.Kind with
                                    | Ident n -> n
                                    | _ -> ""
                                stream.SkipNewlines()
                                stream.Expect(Equals, "Expected '=' in structural record field") |> ignore
                                let value = parseEntryExpr()
                                fields.Add(name, value)
                            parseField()
                            let mutable keepParsing = true
                            while keepParsing do
                                let hasSeparator =
                                    if stream.Match(Semicolon) then
                                        consumeLayoutSeparators() |> ignore
                                        true
                                    else
                                        consumeLayoutSeparators()
                                if hasSeparator && stream.Peek().Kind <> Bar then
                                    parseField()
                                else
                                    keepParsing <- false
                            stream.Expect(Bar, "Expected '|' in structural record literal") |> ignore
                            let rbIndex = stream.Index
                            let rb = stream.Expect(RBrace, "Expected '}' in structural record literal")
                            if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                                raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                            EStructuralRecord(fields |> Seq.toList, mkSpanFrom lb.Span rb.Span)
                    else
                    if stream.Peek().Kind = LBracket || stream.Peek().Kind = RangeDots then
                        let parseMapEntry () =
                            if stream.Match(RangeDots) then
                                MESpread (parseEntryExpr())
                            else
                                stream.Expect(LBracket, "Expected '[' in map entry key") |> ignore
                                let keyExpr = parseExpr()
                                stream.Expect(RBracket, "Expected ']' after map entry key") |> ignore
                                stream.SkipNewlines()
                                stream.Expect(Equals, "Expected '=' in map entry") |> ignore
                                let value = parseEntryExpr()
                                MEKeyValue (keyExpr, value)

                        let entries = ResizeArray<MapEntry>()
                        entries.Add(parseMapEntry())

                        let mutable keepParsing = true
                        while keepParsing do
                            let hasSeparator =
                                if stream.Match(Semicolon) then
                                    consumeLayoutSeparators() |> ignore
                                    true
                                else
                                    consumeLayoutSeparators()
                            if hasSeparator then
                                if stream.Peek().Kind = RBrace then
                                    keepParsing <- false
                                else
                                    entries.Add(parseMapEntry())
                            else
                                if stream.Peek().Kind = RBrace then
                                    keepParsing <- false
                                else
                                    raise (ParseException { Message = "Expected ';', newline, or '}' in map literal"; Span = stream.Peek().Span })

                        let rbIndex = stream.Index
                        let rb = stream.Expect(RBrace, "Expected '}' in map literal")
                        if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                            raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                        EMap(entries |> Seq.toList, mkSpanFrom lb.Span rb.Span)
                    else
                        let mark = stream.Mark()
                        let tryRecordUpdate () =
                            let baseExpr = parseExpr()
                            stream.SkipNewlines()
                            if not (stream.Match(With)) then
                                stream.Restore(mark)
                                None
                            else
                                consumeLayoutSeparators() |> ignore
                                let updates = ResizeArray<(string * Span) list * Expr>()
                                let parseUpdateField () =
                                    let name = fieldPath "Expected field name in record update"
                                    stream.SkipNewlines()
                                    stream.Expect(Equals, "Expected '=' in record update field") |> ignore
                                    let value = parseEntryExpr()
                                    updates.Add(name, value)
                                parseUpdateField()
                                let mutable keepParsing = true
                                while keepParsing do
                                    let hasSeparator =
                                        if stream.Match(Semicolon) then
                                            consumeLayoutSeparators() |> ignore
                                            true
                                        else
                                            consumeLayoutSeparators()
                                    if hasSeparator && stream.Peek().Kind <> RBrace then
                                        parseUpdateField()
                                    else
                                        keepParsing <- false
                                let rbIndex = stream.Index
                                let rb = stream.Expect(RBrace, "Expected '}' in record update")
                                if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                                    raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                                Some (recordUpdate false baseExpr (List.ofSeq updates) (mkSpanFrom lb.Span rb.Span))
                        match tryRecordUpdate() with
                        | Some updateExpr -> updateExpr
                        | None ->
                            let fields = ResizeArray<string * Expr>()
                            let labels = fieldLabels ()
                            let parseField () =
                                let nameTok = stream.ExpectIdent("Expected field name in record literal")
                                addFieldLabel labels nameTok
                                let name =
                                    match nameTok.Kind with
                                    | Ident n -> n
                                    | _ -> ""
                                stream.SkipNewlines()
                                stream.Expect(Equals, "Expected '=' in record field") |> ignore
                                let value = parseEntryExpr()
                                fields.Add(name, value)
                            parseField()
                            let mutable keepParsing = true
                            while keepParsing do
                                let hasSeparator =
                                    if stream.Match(Semicolon) then
                                        consumeLayoutSeparators() |> ignore
                                        true
                                    else
                                        consumeLayoutSeparators()
                                if hasSeparator && stream.Peek().Kind <> RBrace then
                                    parseField()
                                else
                                    keepParsing <- false
                            let rbIndex = stream.Index
                            let rb = stream.Expect(RBrace, "Expected '}' in record literal")
                            if not (hasNonLayoutTokenBeforeOnSameLine rbIndex rb.Span.Start.Line) then
                                raise (ParseException { Message = "Closing '}' cannot be on its own line; keep it with the last entry"; Span = rb.Span })
                            let span = mkSpanFrom lb.Span rb.Span
                            recordFieldLabels span labels
                            ERecord(fields |> Seq.toList, span)
            | Let ->
                parseLetExpr()
            | Fun ->
                parseLambda()
            | If ->
                parseIf()
            | Raise ->
                let raiseTok = stream.Next()
                let value = parsePrimary()
                ERaise(value, mkSpanFrom raiseTok.Span (Ast.spanOfExpr value))
            | For ->
                parseFor()
            | Match ->
                parseMatch()
            | Typeof | Nameof ->
                let t = stream.Next()
                let name = parseQualifiedTypeName()
                let span = mkSpanFrom t.Span (stream.TokenAt(stream.Index - 1).Span)
                if t.Kind = Typeof then ETypeOf(name, span) else ENameOf(name, span)
            | Indent ->
                raise (ParseException { Message = "Indentation error: unexpected indent in expression"; Span = t.Span })
            | Dedent ->
                raise (ParseException { Message = "Indentation error: unexpected dedent in expression"; Span = t.Span })
            | _ -> raise (ParseException { Message = "Unexpected token in expression"; Span = t.Span })

        and parsePostfix () : Expr =
            let mutable expr = parsePrimary()
            let mutable keepGoing = true
            while keepGoing do
                if stream.Match(Dot) then
                    let fieldTok = stream.ExpectIdent("Expected field name after '.'")
                    let fieldName =
                        match fieldTok.Kind with
                        | Ident n -> n
                        | _ -> ""
                    expr <- EFieldGet(expr, fieldName, mkSpanFrom (Ast.spanOfExpr expr) fieldTok.Span)
                elif stream.Peek().Kind = LParen && stream.PeekAt(1).Kind = RParen
                     && stream.Peek().Span.Start = (Ast.spanOfExpr expr).End
                     && (stream.PeekAt(2).Kind = Dot || (match expr with EFieldGet _ -> true | _ -> false)) then
                    // Bind an adjacent unit call before projecting the next member.
                    let argument = parsePrimary()
                    expr <- EApply(expr, argument, mkSpanFrom (Ast.spanOfExpr expr) (Ast.spanOfExpr argument))
                elif stream.Peek().Kind = Less
                     && stream.Peek().Span.Start = (Ast.spanOfExpr expr).End
                     && (match expr with EVar _ | EFieldGet _ -> true | _ -> false) then
                    let mark = stream.Mark()
                    stream.Next() |> ignore
                    let application =
                        try Some (parseTypeArguments ()) with ParseException _ -> None
                    match application with
                    | Some (arguments, closing) ->
                        match expr with
                        | EVar (name, span) when builtInTypeNames.Contains name ->
                            raise (ParseException { Message = $"Built-in type '{name}' uses its existing type syntax"; Span = span })
                        | _ -> expr <- ETypeApply(expr, arguments, mkSpanFrom (Ast.spanOfExpr expr) closing.Span)
                    | None ->
                        stream.Restore(mark)
                        keepGoing <- false
                elif stream.Peek().Kind = LBracket then
                    let lb = stream.Peek()
                    let targetSpan = Ast.spanOfExpr expr
                    let isAdjacent =
                        lb.Span.Start.Line = targetSpan.End.Line
                        && lb.Span.Start.Column = targetSpan.End.Column
                    let hasIndexerPayload = stream.PeekAt(1).Kind <> RBracket
                    if isAdjacent && hasIndexerPayload then
                        stream.Next() |> ignore
                        let keyExpr = parseExpr()
                        let rb = stream.Expect(RBracket, "Expected ']' after index expression")
                        expr <- EIndexGet(expr, keyExpr, mkSpanFrom targetSpan rb.Span)
                    else
                        keepGoing <- false
                else
                    keepGoing <- false
            expr

        and parsePrefix () : Expr =
            let token = stream.Peek()
            if stream.Match(Tilde) then
                let operand = parsePrefix()
                EComplement(operand, mkSpanFrom token.Span (Ast.spanOfExpr operand))
            else parsePostfix()

        and parseApplication () : Expr =
            let mutable expr = parsePrefix()
            let mutable keepGoing = true
            let mutable hasMultilineArgBlock = false
            let mutable completed = false
            let startsNamedGroup () =
                let mark = stream.Mark()
                if not (stream.Match(LParen)) then false
                else
                    consumeLayoutSeparators() |> ignore
                    let named =
                        match stream.Peek().Kind with
                        | Ident _ -> stream.PeekAt(1).Kind = Colon
                        | _ -> false
                    stream.Restore mark
                    named
            // Parentheses can isolate a returned function for positional
            // application, but cannot split one declaration's named inputs.
            let rec endsInNamedGroup = function
                | EParen(inner,_) -> endsInNamedGroup inner
                | EApply(_,ENamedArgument _,_) -> true
                | _ -> false
            let argument () =
                let named = startsNamedGroup()
                if completed || (named && endsInNamedGroup expr) then
                    raise (ParseException { Message = "Only one named argument group is allowed, and it must come last"; Span = stream.Peek().Span })
                if named then
                    // Expand the group in written order. Keep each label's span
                    // for overload diagnostics and the closing ')' on the call.
                    let openingIndex = stream.Index
                    let opening = stream.Next()
                    if not (hasNonLayoutTokenAfterOnSameLine openingIndex opening.Span.Start.Line) then
                        raise (ParseException { Message = "Keep '(' with the first named argument"; Span = opening.Span })
                    while not completed do
                        consumeLayoutSeparators() |> ignore
                        let label = stream.ExpectIdent("Expected a parameter name in the named argument group")
                        let name = match label.Kind with Ident n -> n | _ -> failwith "Expected identifier"
                        stream.Expect(Colon, "Expected ':' after the parameter name") |> ignore
                        let value = parseEntryExpr()
                        let span = mkSpanFrom label.Span (Ast.spanOfExpr value)
                        let newline = consumeLayoutSeparators()
                        let last =
                            if stream.Match(Comma) then span
                            elif newline && stream.Peek().Kind <> RParen then span
                            else
                                let closingIndex = stream.Index
                                let closing = stream.Expect(RParen, "Expected a comma, newline or ')' after a named argument")
                                if not (hasNonLayoutTokenBeforeOnSameLine closingIndex closing.Span.Start.Line) then
                                    raise (ParseException { Message = "Keep ')' with the last named argument"; Span = closing.Span })
                                completed <- true
                                closing.Span
                        expr <- EApply(expr, ENamedArgument(name,value,span), mkSpanFrom (Ast.spanOfExpr expr) last)
                else
                    let arg = parsePrefix()
                    match arg with
                    | EParen(EBinOp("=",_,_,_),s) when s.Start = (Ast.spanOfExpr expr).End ->
                        raise (ParseException { Message = "Separate a comparison from the function with a space, or use (name: value)"; Span = s })
                    | _ -> ()
                    expr <- EApply(expr, arg, mkSpanFrom (Ast.spanOfExpr expr) (Ast.spanOfExpr arg))
            while keepGoing do
                let next = stream.Peek()
                let sameLineAsExpr = next.Span.Start.Line = (Ast.spanOfExpr expr).End.Line
                if sameLineAsExpr && isStartAtom next.Kind then
                    argument()
                else
                    let mark = stream.Mark()
                    let mutable sawNewline = false
                    while stream.Match(Newline) do
                        sawNewline <- true
                    if sawNewline && allowIndentedApplication then
                        let consumedIndent = stream.Match(Indent)
                        if consumedIndent then
                            hasMultilineArgBlock <- true
                        let candidate = stream.Peek()
                        let calleeColumn = (Ast.spanOfExpr expr).Start.Column
                        let isIndentedContinuation = candidate.Span.Start.Column > calleeColumn
                        if isIndentedContinuation && isStartAtom candidate.Kind then
                            argument()
                        elif hasMultilineArgBlock && candidate.Kind = Dedent then
                            stream.Next() |> ignore
                            hasMultilineArgBlock <- false
                            keepGoing <- false
                        else
                            stream.Restore(mark)
                            keepGoing <- false
                    else
                        stream.Restore(mark)
                        keepGoing <- false
            expr

        and parseBinary (minPrec: int) : Expr =
            let mutable left = parseApplication()
            let precedence op =
                match op with
                | Append -> 5
                | Cons -> 4
                | PipeForward -> 0
                | _ -> constantPrecedence op
            let opToString op =
                match op with
                | Plus -> "+"
                | Minus -> "-"
                | Star -> "*"
                | Slash -> "/"
                | Percent -> "%"
                | Equals -> "="
                | Less -> "<"
                | Greater -> ">"
                | LessEqual -> "<="
                | GreaterEqual -> ">="
                | BitAnd -> "&&&"
                | BitXor -> "^^^"
                | BitOr -> "|||"
                | AndAnd -> "&&"
                | OrOr -> "||"
                | PipeForward -> "|>"
                | Cons -> "::"
                | Append -> "@"
                | _ -> "?"

            let skipContinuationDedents () =
                if allowBinaryNewlineSkipping then
                    let mutable continueLoop = true
                    while continueLoop do
                        stream.SkipNewlines()
                        let mark = stream.Mark()
                        if stream.Match(Dedent) then
                            let nextPrec = precedence (stream.Peek().Kind)
                            if nextPrec >= minPrec then
                                ()
                            else
                                stream.Restore(mark)
                                continueLoop <- false
                        else
                            stream.Restore(mark)
                            continueLoop <- false

            let mutable looping = true
            while looping do
                skipContinuationDedents()
                let next = stream.Peek()
                let prec = precedence next.Kind
                if prec >= minPrec then
                    let opTok = stream.Next()
                    let right = parseBinary (prec + 1)
                    left <- EBinOp(opToString opTok.Kind, left, right, mkSpanFrom (Ast.spanOfExpr left) (Ast.spanOfExpr right))
                else
                    looping <- false
            left

        and parseIf () : Expr =
            let ifTok = stream.Expect(If, "Expected 'if'")
            parseIfAfterKeyword ifTok.Span

        and parseIfAfterKeyword (startSpan: Span) : Expr =
            let cond = parseExpr()
            stream.SkipNewlines()
            stream.Expect(Then, "Expected 'then'") |> ignore
            let thenExpr = parseExprOrBlock()
            stream.SkipNewlines()
            while stream.Match(Dedent) do
                stream.SkipNewlines()
            let elseExpr =
                match stream.Peek().Kind with
                | Else ->
                    stream.Next() |> ignore
                    parseExprOrBlock()
                | Elif ->
                    let elifTok = stream.Next()
                    parseIfAfterKeyword elifTok.Span
                | _ ->
                    raise (ParseException { Message = "Expected 'else' or 'elif'"; Span = stream.Peek().Span })
            EIf(cond, thenExpr, elseExpr, mkSpanFrom startSpan (Ast.spanOfExpr elseExpr))

        and parseFor () : Expr =
            let forTok = stream.Expect(For, "Expected 'for'")
            let nameTok = stream.ExpectIdent("Expected identifier after 'for'")
            let name =
                match nameTok.Kind with
                | Ident n -> n
                | _ -> ""
            stream.SkipNewlines()
            match stream.Peek().Kind with
            | Ident "in" ->
                stream.Next() |> ignore
            | _ ->
                raise (ParseException { Message = "Expected 'in' after for loop variable"; Span = stream.Peek().Span })
            let source = parsePostfix()
            stream.SkipNewlines()
            match stream.Peek().Kind with
            | Ident "do" ->
                stream.Next() |> ignore
            | _ ->
                raise (ParseException { Message = "Expected 'do' in for loop"; Span = stream.Peek().Span })
            let body = parseExprOrBlock()
            EFor(name, source, body, mkSpanFrom forTok.Span (Ast.spanOfExpr body))

        and parseLambda () : Expr =
            let funTok = stream.Expect(Fun, "Expected 'fun'")
            let parameters = ResizeArray<Param * UnionParameter option>()
            let mutable doneParams = false
            while not doneParams do
                stream.SkipNewlines()
                match stream.Peek().Kind with
                | Ident _ | LParen ->
                    let p,pattern = parseParam None
                    if p.Default.IsSome then
                        raise (ParseException { Message = "Default values require a named function declaration"; Span = p.Span })
                    parameters.Add(p,pattern)
                | _ ->
                    doneParams <- true
            if parameters.Count = 0 then
                raise (ParseException { Message = "Expected at least one lambda parameter"; Span = stream.Peek().Span })
            stream.SkipNewlines()
            stream.Expect(Arrow, "Expected '->' in lambda") |> ignore
            let parameters, body = bindParameters parameters (parseExprOrBlock())
            Seq.foldBack
                (fun param acc -> ELambda(param, acc, mkSpanFrom funTok.Span (Ast.spanOfExpr acc)))
                parameters
                body

        and parseMatch () : Expr =
            let matchTok = stream.Expect(Match, "Expected 'match'")
            let expr = parseExpr()
            stream.SkipNewlines()
            stream.Expect(With, "Expected 'with' in match") |> ignore
            let cases = ResizeArray<Pattern * Expr option * Expr * Span>()
            let rec parseCase () =
                stream.SkipNewlines()
                if stream.Match(Bar) then ()
                let pat = parsePatternCons()
                stream.SkipNewlines()
                let guard =
                    if stream.Match(When) then
                        let g = parseExpr()
                        stream.SkipNewlines()
                        Some g
                    else
                        None
                stream.Expect(Arrow, "Expected '->' in match case") |> ignore
                let body = parseExprOrBlock()
                let span = mkSpanFrom (Ast.spanOfPattern pat) (Ast.spanOfExpr body)
                cases.Add(pat, guard, body, span)
            if stream.Match(Newline) then
                while stream.Match(Newline) do ()
                let hasIndentedCaseBlock = stream.Match(Indent)
                let firstCaseToken = stream.Peek()
                if firstCaseToken.Kind = EOF || firstCaseToken.Kind = Dedent then
                    raise (ParseException { Message = "Expected match case"; Span = firstCaseToken.Span })
                let caseColumn = firstCaseToken.Span.Start.Column
                if caseColumn < matchTok.Span.Start.Column then
                    raise (ParseException { Message = "Match cases must start at match column or deeper"; Span = firstCaseToken.Span })
                let ensureAlignedCaseStart () =
                    let t = stream.Peek()
                    if t.Span.Start.Column <> caseColumn then
                        raise (ParseException { Message = "Match case columns must align"; Span = t.Span })
                ensureAlignedCaseStart()
                parseCase()
                let mutable doneCases = false
                while not doneCases do
                    stream.SkipNewlines()
                    match stream.Peek().Kind with
                    | Bar ->
                        ensureAlignedCaseStart()
                        parseCase()
                    | Dedent when hasIndentedCaseBlock ->
                        stream.Next() |> ignore
                        doneCases <- true
                    | Indent ->
                        raise (ParseException { Message = "Match case columns must align"; Span = stream.Peek().Span })
                    | _ ->
                        if hasIndentedCaseBlock then
                            raise (ParseException { Message = "Expected match case or dedent"; Span = stream.Peek().Span })
                        else
                            doneCases <- true
            else
                parseCase()
                let mutable doneCases = false
                while not doneCases do
                    stream.SkipNewlines()
                    match stream.Peek().Kind with
                    | Bar -> parseCase()
                    | Dedent | EOF -> doneCases <- true
                    | _ -> doneCases <- true
            EMatch(expr, cases |> Seq.toList, mkSpanFrom matchTok.Span (Ast.spanOfExpr expr))

        and parseLetExpr () : Expr =
            let letTok = stream.Expect(Let, "Expected 'let'")
            let isRec = stream.Match(Rec)
            let parseTupleLetPattern () =
                let pattern = parsePattern()
                match pattern with
                | PTuple _ -> pattern
                | _ ->
                    raise (ParseException { Message = "Only tuple patterns are supported in let bindings"; Span = Ast.spanOfPattern pattern })

            let bindingName, typeParameters, args, tuplePatternOpt, bindingSpan =
                if isRec then
                    if stream.Peek().Kind = LParen then
                        raise (ParseException { Message = "'let rec' does not support pattern bindings"; Span = stream.Peek().Span })
                    let nameTok = stream.ExpectIdent("Expected identifier after 'let'")
                    let name = match nameTok.Kind with Ident n -> n | _ -> ""
                    let typeParameters = parseTypeParameters ()
                    let args = parseParamsAligned None
                    if args.Count = 0 then
                        raise (ParseException { Message = "'let rec' requires at least one function argument"; Span = nameTok.Span })
                    name, typeParameters, args, None, nameTok.Span
                else
                    match stream.Peek().Kind with
                    | LParen ->
                        let pattern = parseTupleLetPattern ()
                        "", [], ResizeArray<Param * UnionParameter option>(), Some pattern, Ast.spanOfPattern pattern
                    | _ ->
                        let nameTok = stream.ExpectIdent("Expected identifier after 'let'")
                        let name = match nameTok.Kind with Ident n -> n | _ -> ""
                        let typeParameters = parseTypeParameters ()
                        name, typeParameters, parseParamsAligned None, None, nameTok.Span
            stream.SkipNewlines()
            let returnAnnotation =
                if stream.Match(Colon) then
                    Some (parseTypeRef())
                else
                    None
            if stream.Peek().Kind = Colon then
                raise (ParseException { Message = "Annotated parameters must be parenthesized as (x: T)"; Span = stream.Peek().Span })
            if not typeParameters.IsEmpty && args.Count = 0 then
                raise (ParseException { Message = "Generic let bindings require a function argument"; Span = bindingSpan })
            let returnAnnotation = quantify typeParameters returnAnnotation
            stream.Expect(Equals, "Expected '=' in let binding") |> ignore
            let args, value = bindParameters args (parseExprOrBlock())
            if isRec then
                let bindings = ResizeArray<string * Param list * TypeRef option * Expr * Span>()
                let firstSpan = mkSpanFrom bindingSpan (Ast.spanOfExpr value)
                bindings.Add(bindingName, args |> Seq.toList, returnAnnotation, value, firstSpan)
                let mutable doneBindings = false
                while not doneBindings do
                    stream.SkipNewlines()
                    if stream.Match(And) then
                        let nextNameTok = stream.ExpectIdent("Expected identifier after 'and'")
                        let nextName = match nextNameTok.Kind with Ident n -> n | _ -> ""
                        let nextTypeParameters = parseTypeParameters ()
                        let nextArgs = parseParamsAligned None
                        if nextArgs.Count = 0 then
                            raise (ParseException { Message = "'let rec ... and ...' requires function arguments for each binding"; Span = nextNameTok.Span })
                        stream.SkipNewlines()
                        let nextReturnAnnotation =
                            if stream.Match(Colon) then
                                Some (parseTypeRef())
                            else
                                None
                        if stream.Peek().Kind = Colon then
                            raise (ParseException { Message = "Annotated parameters must be parenthesized as (x: T)"; Span = stream.Peek().Span })
                        stream.Expect(Equals, "Expected '=' in let binding") |> ignore
                        let nextArgs, nextValue = bindParameters nextArgs (parseExprOrBlock())
                        let nextSpan = mkSpanFrom nextNameTok.Span (Ast.spanOfExpr nextValue)
                        bindings.Add(nextName, nextArgs |> Seq.toList, quantify nextTypeParameters nextReturnAnnotation, nextValue, nextSpan)
                    else
                        doneBindings <- true
                match stream.Peek().Kind with
                | Ident "in" ->
                    raise (ParseException { Message = "'in' keyword is not supported"; Span = stream.Peek().Span })
                | _ ->
                    let body =
                        match stream.Peek().Kind with
                        | Indent ->
                            stream.Next() |> ignore
                            parseBlock()
                        | _ -> parseExprOrBlock()
                    if bindings.Count = 1 then
                        let funValue = Seq.foldBack (fun arg acc -> ELambda(arg, acc, Ast.spanOfExpr acc)) args value
                        ELet(bindingName, funValue, body, true, returnAnnotation, args.Count, mkSpanFrom letTok.Span (Ast.spanOfExpr body))
                    else
                        ELetRecGroup(bindings |> Seq.toList, body, mkSpanFrom letTok.Span (Ast.spanOfExpr body))
            else
                match stream.Peek().Kind with
                | Ident "in" ->
                    raise (ParseException { Message = "'in' keyword is not supported"; Span = stream.Peek().Span })
                | _ ->
                    // parseExpr may already have consumed trailing newline before a block body.
                    let body =
                        match stream.Peek().Kind with
                        | Indent ->
                            stream.Next() |> ignore
                            parseBlock()
                        | _ -> parseExprOrBlock()
                    match tuplePatternOpt with
                    | Some pattern when args.Count > 0 ->
                        raise (ParseException { Message = "Tuple let binding cannot take function parameters"; Span = Ast.spanOfPattern pattern })
                    | Some pattern ->
                        ELetPattern(pattern, value, body, mkSpanFrom letTok.Span (Ast.spanOfExpr body))
                    | None ->
                        let funValue = Seq.foldBack (fun arg acc -> ELambda(arg, acc, Ast.spanOfExpr acc)) args value
                        ELet(bindingName, funValue, body, false, returnAnnotation, args.Count, mkSpanFrom letTok.Span (Ast.spanOfExpr body))

        and parseExprOrBlock () : Expr =
            let mutable sawNewline = false
            while stream.Match(Newline) do
                sawNewline <- true
            if sawNewline && stream.Match(Indent) then
                parseBlock()
            else
                parseExpr()

        and parseExpr () : Expr =
            parseBinary 0

        and parseBlock () : Expr =
            let statements = ResizeArray<Stmt>()
            let mutable resources = Set.empty
            let mutable doneBlock = false
            let mutable blockStatementColumn: int option = None
            while not doneBlock do
                stream.SkipNewlines()
                match stream.Peek().Kind with
                | Dedent ->
                    stream.Next() |> ignore
                    stream.SkipNewlines()
                    let rec findNextNonLayout (offset: int) =
                        match stream.PeekAt(offset).Kind with
                        | Newline
                        | Indent
                        | Dedent -> findNextNonLayout (offset + 1)
                        | _ -> stream.PeekAt(offset)
                    let nextSignificant = findNextNonLayout 0
                    let next = stream.Peek()
                    let continuationDedent =
                        match blockStatementColumn with
                        | Some col ->
                            match nextSignificant.Kind with
                            | EOF
                            | Dedent
                            | RParen
                            | RBracket
                            | RBrace -> false
                            | _ -> nextSignificant.Span.Start.Column >= col
                        | None -> false
                    if not continuationDedent then
                        doneBlock <- true
                | RParen
                | RBracket
                | RBrace ->
                    doneBlock <- true
                | EOF -> doneBlock <- true
                | Ident "use" when useBinding() ->
                    let _,span,binding = parseUseStmt()
                    if blockStatementColumn.IsNone then blockStatementColumn <- Some span.Start.Column
                    resources <- Set.add span.Start resources
                    statements.Add binding
                | Let ->
                    if blockStatementColumn.IsNone then
                        blockStatementColumn <- Some ((stream.Peek()).Span.Start.Column)
                    statements.Add(parseLetStmt false None)
                | Import ->
                    raise (ParseException { Message = "'import' is only supported at top level"; Span = stream.Peek().Span })
                | Hash when stream.PeekAt(1).Kind = Import || stream.PeekAt(1).Kind = Include ->
                    raise (ParseException { Message = "Use 'import \"file.fss\"' at top level"; Span = stream.Peek().Span })
                | Module ->
                    raise (ParseException { Message = "'module' declarations were removed; module names are derived from imported filenames"; Span = stream.Peek().Span })
                | LBracket when stream.PeekAt(1).Kind = Less ->
                    raise (ParseException { Message = "Attributes are not supported in scripts"; Span = stream.Peek().Span })
                | _ ->
                    if blockStatementColumn.IsNone then
                        blockStatementColumn <- Some ((stream.Peek()).Span.Start.Column)
                    let expr = parseExpr()
                    statements.Add(SExpr expr)
            if statements.Count = 0 then
                raise (ParseException { Message = "Empty block"; Span = stream.Peek().Span })
            let rec desugar (stmts: Stmt list) =
                match stmts with
                | [] -> EUnit (stream.Peek().Span)
                | [SExpr e] -> e
                | [SLet(_, _, _, _, _, _, span)] when resources.Contains span.Start ->
                    raise (ParseException { Message = "Block cannot end with a use binding; add a final expression"; Span = span })
                | [SLet(_, _, _, _, _, _, span)] ->
                    raise (ParseException { Message = "Block cannot end with a let binding; add a final expression"; Span = span })
                | [SLetPattern(_, _, _, span)] ->
                    raise (ParseException { Message = "Block cannot end with a let binding; add a final expression"; Span = span })
                | [SLetRecGroup(_, _, span)] ->
                    raise (ParseException { Message = "Block cannot end with a let binding; add a final expression"; Span = span })
                | SBackendImport(_, _, _, span) :: _ ->
                    raise (ParseException { Message = "Backend imports are only supported at top level"; Span = span })
                | SLet(name, args, returnAnnotation, value, isRec, _, span) :: rest ->
                    let valExpr = Seq.foldBack (fun arg acc -> ELambda(arg, acc, span)) args value
                    let body = desugar rest
                    let body = if resources.Contains span.Start then disposeAfter name span body else body
                    ELet(name, valExpr, body, isRec, returnAnnotation, args.Length, mkSpanFrom span (Ast.spanOfExpr body))
                | SLetPattern(pattern, value, _, span) :: rest ->
                    let body = desugar rest
                    ELetPattern(pattern, value, body, mkSpanFrom span (Ast.spanOfExpr body))
                | SLetRecGroup(bindings, _, span) :: rest ->
                    let body = desugar rest
                    ELetRecGroup(bindings, body, mkSpanFrom span (Ast.spanOfExpr body))
                | SExpr e :: rest ->
                    let body = desugar rest
                    ELet("_", e, body, false, None, 0, mkSpanFrom (Ast.spanOfExpr e) (Ast.spanOfExpr body))
                | SType def :: _ ->
                    raise (ParseException { Message = "Type declarations are only supported at top level"; Span = def.Span })
                | SNuGetImport (_, _, span) :: _
                | SDotNetImport (_, _, span) :: _
                | SImport (_, _, span) :: _ ->
                    raise (ParseException { Message = "'import' is only supported at top level"; Span = span })
                | SAttributed(_, _, span) :: _ ->
                    raise (ParseException { Message = "Attributes are only supported at top level"; Span = span })
            desugar (statements |> Seq.toList)

        and parseUseStmt () =
            let start = stream.Next().Span
            let token = stream.ExpectIdent("Expected resource name")
            let name =
                match token.Kind with
                | Ident "_" -> $"#unused{start.Start.Line}_{start.Start.Column}"
                | Ident name -> name
                | _ -> failwith "Expected resource name"
            let annotation = if stream.Match Colon then Some(parseTypeRef()) else None
            stream.Expect(Equals, "Expected '=' in use binding") |> ignore
            let value = parseExprOrBlock()
            let span = mkSpanFrom start (Ast.spanOfExpr value)
            name,span,SLet(name,[],annotation,value,false,false,span)

        and parseVisibility (attributes: ResizeArray<Attribute> option) exported =
            let token = stream.Peek()
            if stream.Match(Private) then
                match attributes with
                | None -> raise (ParseException { Message = "Only top-level declarations can be private"; Span = token.Span })
                | Some _ when exported -> raise (ParseException { Message = "A private binding cannot be exported"; Span = token.Span })
                | Some items -> items.Add { Name = "private"; Arguments = []; Metadata = None; Span = token.Span }

        and parseLetStmt (isExported: bool) (attributes: ResizeArray<Attribute> option) : Stmt =
            let letTok = stream.Next()
            let isRec = stream.Match(Rec)
            parseVisibility attributes isExported
            let parameters name nameSpan =
                let receiver =
                    attributes |> Option.map (fun items span ->
                        items.Add { Name = Ast.receiverAttribute; Arguments = [name]; Metadata = None; Span = Span.merge nameSpan span })
                parseParamsAligned receiver
            let parseTupleLetPattern () =
                let pattern = parsePattern()
                match pattern with
                | PTuple _ -> pattern
                | _ ->
                    raise (ParseException { Message = "Only tuple patterns are supported in let bindings"; Span = Ast.spanOfPattern pattern })

            let bindingName, typeParameters, args, tuplePatternOpt, bindingSpan =
                if isRec then
                    if stream.Peek().Kind = LParen then
                        raise (ParseException { Message = "'let rec' does not support pattern bindings"; Span = stream.Peek().Span })
                    let nameTok = stream.ExpectIdent("Expected identifier after 'let'")
                    let name = match nameTok.Kind with Ident n -> n | _ -> ""
                    let typeParameters = parseTypeParameters ()
                    let args = parameters name nameTok.Span
                    if args.Count = 0 then
                        raise (ParseException { Message = "'let rec' requires at least one function argument"; Span = nameTok.Span })
                    name, typeParameters, args, None, nameTok.Span
                else
                    match stream.Peek().Kind with
                    | LParen ->
                        if isExported then
                            raise (ParseException { Message = "Exported let binding requires a single identifier, not a tuple pattern"; Span = stream.Peek().Span })
                        let pattern = parseTupleLetPattern ()
                        "", [], ResizeArray<Param * UnionParameter option>(), Some pattern, Ast.spanOfPattern pattern
                    | _ ->
                        let nameTok = stream.ExpectIdent("Expected identifier after 'let'")
                        let name = match nameTok.Kind with Ident n -> n | _ -> ""
                        let typeParameters = parseTypeParameters ()
                        name, typeParameters, parameters name nameTok.Span, None, nameTok.Span
            stream.SkipNewlines()
            let returnAnnotation =
                if stream.Match(Colon) then
                    Some (parseTypeRef())
                else
                    None
            if stream.Peek().Kind = Colon then
                raise (ParseException { Message = "Annotated parameters must be parenthesized as (x: T)"; Span = stream.Peek().Span })
            if not typeParameters.IsEmpty && args.Count = 0 then
                raise (ParseException { Message = "Generic let bindings require a function argument"; Span = bindingSpan })
            let returnAnnotation = quantify typeParameters returnAnnotation
            stream.Expect(Equals, "Expected '=' in let binding") |> ignore
            let args, value = bindParameters args (parseExprOrBlock())
            if isRec then
                let bindings = ResizeArray<string * Param list * TypeRef option * Expr * Span>()
                let firstSpan = mkSpanFrom bindingSpan (Ast.spanOfExpr value)
                bindings.Add(bindingName, args |> Seq.toList, returnAnnotation, value, firstSpan)
                let mutable doneBindings = false
                while not doneBindings do
                    stream.SkipNewlines()
                    if stream.Match(And) then
                        let nextNameTok = stream.ExpectIdent("Expected identifier after 'and'")
                        let nextName = match nextNameTok.Kind with Ident n -> n | _ -> ""
                        let nextTypeParameters = parseTypeParameters ()
                        let nextArgs = parameters nextName nextNameTok.Span
                        if nextArgs.Count = 0 then
                            raise (ParseException { Message = "'let rec ... and ...' requires function arguments for each binding"; Span = nextNameTok.Span })
                        stream.SkipNewlines()
                        let nextReturnAnnotation =
                            if stream.Match(Colon) then
                                Some (parseTypeRef())
                            else
                                None
                        if stream.Peek().Kind = Colon then
                            raise (ParseException { Message = "Annotated parameters must be parenthesized as (x: T)"; Span = stream.Peek().Span })
                        stream.Expect(Equals, "Expected '=' in let binding") |> ignore
                        let nextArgs, nextValue = bindParameters nextArgs (parseExprOrBlock())
                        let nextSpan = mkSpanFrom nextNameTok.Span (Ast.spanOfExpr nextValue)
                        bindings.Add(nextName, nextArgs |> Seq.toList, quantify nextTypeParameters nextReturnAnnotation, nextValue, nextSpan)
                    else
                        doneBindings <- true
                if bindings.Count = 1 then
                    SLet(bindingName, args |> Seq.toList, returnAnnotation, value, true, isExported, mkSpanFrom letTok.Span (Ast.spanOfExpr value))
                else
                    let (_, _, _, _, lastSpan) = bindings.[bindings.Count - 1]
                    SLetRecGroup(bindings |> Seq.toList, isExported, mkSpanFrom letTok.Span lastSpan)
            else
                match tuplePatternOpt with
                | Some pattern when args.Count > 0 ->
                    raise (ParseException { Message = "Tuple let binding cannot take function parameters"; Span = Ast.spanOfPattern pattern })
                | Some pattern ->
                    SLetPattern(pattern, value, isExported, mkSpanFrom letTok.Span (Ast.spanOfExpr value))
                | None ->
                    SLet(bindingName, args |> Seq.toList, returnAnnotation, value, false, isExported, mkSpanFrom letTok.Span (Ast.spanOfExpr value))

        and parseStaticData () : StaticData =
            let token = stream.Next()
            let sequence closing separator =
                let items = ResizeArray<StaticData>()
                stream.SkipNewlines()
                if not (stream.Match closing) then
                    items.Add(parseStaticData())
                    while stream.Match separator do
                        stream.SkipNewlines()
                        if stream.Peek().Kind <> closing then items.Add(parseStaticData())
                    stream.SkipNewlines()
                    stream.Expect(closing, "Expected end of static data") |> ignore
                items |> Seq.toList
            let data =
                match token.Kind with
                | IntLit n -> SDLiteral(LInt n)
                | FloatLit n -> SDLiteral(LFloat n)
                | StringLit s -> SDLiteral(LString s)
                | BoolLit b -> SDLiteral(LBool b)
                | Minus ->
                    match stream.Next().Kind with
                    | IntLit n -> SDLiteral(LInt(-n))
                    | MinIntMagnitude -> SDLiteral(LInt System.Int64.MinValue)
                    | FloatLit n -> SDLiteral(LFloat(-n))
                    | _ -> raise (ParseException { Message = "Expected numeric literal in static data"; Span = token.Span })
                | LBracket -> SDList(sequence RBracket Semicolon)
                | LParen ->
                    match sequence RParen Comma with
                    | [] -> SDUnit
                    | [item] -> item
                    | items -> SDTuple items
                | LBrace ->
                    let fields = ResizeArray<string * StaticData>()
                    stream.SkipNewlines()
                    while stream.Peek().Kind <> RBrace do
                        let name = stream.ExpectIdent("Expected static record field")
                        let name = match name.Kind with Ident name -> name | _ -> ""
                        if fields |> Seq.exists (fun (existing, _) -> existing = name) then
                            raise (ParseException { Message = "Duplicate static record field"; Span = token.Span })
                        stream.Expect(Equals, "Expected '=' in static record") |> ignore
                        fields.Add(name, parseStaticData())
                        if stream.Peek().Kind <> RBrace then
                            if not (stream.Match Semicolon) && stream.Peek().Kind <> Newline then
                                stream.Expect(RBrace, "Expected ';' or '}' in static record") |> ignore
                            stream.SkipNewlines()
                    stream.Next() |> ignore
                    SDRecord(fields |> Seq.toList)
                | Ident first ->
                    let names = ResizeArray<string>()
                    names.Add first
                    while stream.Match Dot do
                        match stream.ExpectIdent("Expected constructor name").Kind with
                        | Ident name -> names.Add name
                        | _ -> ()
                    let name = String.concat "." names
                    let nameSpan = mkSpanFrom token.Span (stream.TokenAt(stream.Index - 1).Span)
                    if not (isUpperIdent names.[names.Count - 1]) then
                        raise (ParseException { Message = "Export metadata permits only static data and union constructors"; Span = token.Span })
                    let payload =
                        match stream.Peek().Kind with
                        | IntLit _ | FloatLit _ | StringLit _ | BoolLit _ | Minus
                        | Ident _ | LParen | LBrace | LBracket -> Some(parseStaticData())
                        | _ -> None
                    SDLocated(SDConstructor(name, payload), nameSpan)
                | _ -> raise (ParseException { Message = "Export metadata permits only static data and union constructors"; Span = token.Span })
            SDLocated(data, mkSpanFrom token.Span (stream.TokenAt(stream.Index - 1).Span))

        and parseAttribute () =
            stream.Expect(LBracket, "Expected '[' in attribute") |> ignore
            stream.Expect(Less, "Expected '<' in attribute") |> ignore
            let nameTok = stream.ExpectIdent("Expected attribute name")
            let name =
                match nameTok.Kind with
                | Ident n -> n
                | _ -> ""
            let arguments = ResizeArray<string>()
            let mutable metadata = None
            if name = "export" && stream.Match(LParen) then
                metadata <- Some(parseStaticData())
                stream.Expect(RParen, "Expected ')' after static export metadata") |> ignore
            elif stream.Match(LParen) then
                let mutable doneArguments = false
                while not doneArguments do
                    let argument = stream.Next()
                    match argument.Kind with
                    | StringLit value | Ident value -> arguments.Add(value)
                    | _ -> raise (ParseException { Message = "Attribute arguments must be strings or identifiers"; Span = argument.Span })
                    if stream.Match(Comma) then ()
                    else
                        stream.Expect(RParen, "Expected ')' after attribute arguments") |> ignore
                        doneArguments <- true
            stream.Expect(Greater, "Expected '>' in attribute") |> ignore
            stream.Expect(RBracket, "Expected ']' in attribute") |> ignore
            { Name = name; Arguments = arguments |> Seq.toList; Metadata = metadata; Span = nameTok.Span }

        and parseBackendImport (attribute: Attribute) attributes =
            let letToken = stream.Expect(Let, "Expected 'let' after Import attribute")
            parseVisibility (Some attributes) false
            let nameToken = stream.ExpectIdent("Expected imported binding name")
            let name = match nameToken.Kind with Ident value -> value | _ -> ""
            stream.Expect(Colon, "Imported binding requires a complete type signature") |> ignore
            let signature = parseTypeRef()
            if stream.Peek().Kind = Equals then
                raise (ParseException { Message = "Imported bindings must not have a body"; Span = stream.Peek().Span })
            match attribute.Arguments with
            | [ modulePath; memberName ] when not (System.String.IsNullOrWhiteSpace modulePath) && not (System.String.IsNullOrWhiteSpace memberName) ->
                let span = mkSpanFrom letToken.Span nameToken.Span
                SBackendImport(name, signature, { ModulePath = modulePath; MemberName = memberName; Span = attribute.Span }, span)
            | _ ->
                raise (ParseException { Message = "Import requires module path and member name: [<Import(\"module/path\", \"Member\")>]"; Span = attribute.Span })

        and parseStmt () : Stmt =
            stream.SkipNewlines()

            parseAttributedStmt ()

        and parseAttributedStmt () : Stmt =

            let mutable exported = false
            let mutable hasAttributes = false
            let mutable backendImport: Attribute option = None
            let structuredAttributes = ResizeArray<Attribute>()
            let mutable parsingAttributes = true
            while parsingAttributes do
                if stream.Peek().Kind = LBracket && stream.PeekAt(1).Kind = Less then
                    hasAttributes <- true
                    let attribute = parseAttribute()
                    match attribute.Name with
                    | "export" ->
                        if exported then
                            raise (ParseException { Message = "Duplicate export attribute"; Span = attribute.Span })
                        exported <- true
                        if attribute.Metadata.IsSome then structuredAttributes.Add(attribute)
                    | "Import" ->
                        if backendImport.IsSome then
                            raise (ParseException { Message = "Duplicate attribute 'Import'"; Span = attribute.Span })
                        backendImport <- Some attribute
                    | _ -> structuredAttributes.Add(attribute)
                    stream.SkipNewlines()
                else
                    parsingAttributes <- false

            let statement =
                match stream.Peek().Kind with
                | Hash ->
                    if hasAttributes then
                        raise (ParseException { Message = "Attributes are not supported on 'import' directives"; Span = stream.Peek().Span })
                    let hashTok = stream.Next()
                    match stream.Next().Kind with
                    | Include ->
                        raise (ParseException { Message = "'#include' was removed in 0.32.0; use 'import \"file.fss\" as Alias'"; Span = hashTok.Span })
                    | Import ->
                        raise (ParseException { Message = "'#import' was removed in 0.32.0; use 'import \"file.fss\" as Alias'"; Span = hashTok.Span })
                    | _ ->
                        raise (ParseException { Message = "Unexpected '#'; use 'import \"file.fss\" as Alias'"; Span = hashTok.Span })
                | Import ->
                    if hasAttributes then
                        raise (ParseException { Message = "Attributes are not supported on 'import' directives"; Span = stream.Peek().Span })
                    let importTok = stream.Next()
                    let pathTok = stream.Next()
                    let makeImport =
                        match pathTok.Kind with
                        | Ident ("dotnet" | "nuget" as scheme) ->
                            stream.Expect(Cons, $"Expected '::' after '{scheme}'") |> ignore
                            let ns = parseQualifiedTypeName()
                            fun alias span ->
                                if scheme = "nuget" then SNuGetImport(alias, ns, span)
                                else SDotNetImport(alias, ns, span)
                        | StringLit path when not (System.String.IsNullOrWhiteSpace path) ->
                            fun alias span -> SImport(alias, path, span)
                        | StringLit _ ->
                            raise (ParseException { Message = "Import path cannot be empty"; Span = pathTok.Span })
                        | _ ->
                            raise (ParseException { Message = "Expected string literal import path after 'import'"; Span = pathTok.Span })
                    stream.Expect(As, "Expected 'as' in import directive. Use: import \"file.fss\" as Alias") |> ignore
                    let aliasTok = stream.ExpectIdent("Expected module alias after 'as'")
                    let alias = match aliasTok.Kind with Ident value -> value | _ -> ""
                    makeImport alias (mkSpanFrom importTok.Span aliasTok.Span)
                | Module ->
                    raise (ParseException { Message = "'module' declarations are not supported in scripts"; Span = stream.Peek().Span })
                | Type ->
                    if exported then
                        raise (ParseException { Message = "Export attributes require a let declaration"; Span = stream.Peek().Span })
                    parseTypeDecl backendImport
                | Let ->
                    match backendImport with
                    | Some attribute when exported -> raise (ParseException { Message = "Export cannot be combined with Import"; Span = attribute.Span })
                    | Some attribute -> parseBackendImport attribute structuredAttributes
                    | None -> parseLetStmt exported (Some structuredAttributes)
                | _ when hasAttributes ->
                    raise (ParseException { Message = "Attributes must be followed by a top-level declaration"; Span = stream.Peek().Span })
                | _ ->
                    let expr = parseExpr()
                    SExpr expr
            if structuredAttributes.Count = 0 then statement
            else SAttributed(structuredAttributes |> Seq.toList, statement, Ast.spanOfStmt statement)

        let program = ResizeArray<Stmt>()
        let resources = ResizeArray<string * Span>()
        stream.SkipNewlines()
        while not stream.AtEnd do
            match stream.Peek().Kind with
            | EOF -> stream.Next() |> ignore
            | Dedent -> stream.Next() |> ignore
            | Ident "use" when useBinding() ->
                // Keep an unspellable alias so a later declaration cannot
                // redirect cleanup to a different object.
                let name,span,binding = parseUseStmt()
                let saved = $"#resource{resources.Count}"
                program.Add binding
                program.Add(SLet(saved,[],None,EVar(name,span),false,false,span))
                resources.Add(saved,span)
            | _ ->
                let stmt = parseStmt()
                program.Add(stmt)
                stream.SkipNewlines()
        if resources.Count > 0 then
            let body =
                match program[program.Count-1] with
                | SExpr value ->
                    program.RemoveAt(program.Count-1)
                    value
                | stmt -> EUnit(Ast.spanOfStmt stmt)
            let finished = Seq.fold (fun body (name,span) -> disposeAfter name span body) body (Seq.rev resources)
            program.Add(SExpr finished)
        program |> Seq.toList

    let parseProgramWithSourceName (sourceName: string option) (src: string) : Program =
        parseProgramWithSourceNameAndOrigin None sourceName 1 1 src

    /// Records the identifier spans of declared and constructed nominal record fields.
    let parseProgramWithRecordFieldLabels sourceName src =
        let labels = System.Collections.Generic.Dictionary<Span, Token list>()
        let capture span fields = labels[span] <- fields
        let program = parseProgramWithSourceNameAndOrigin (Some capture) sourceName 1 1 src
        program, labels |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq

    let parseProgram (src: string) : Program =
        parseProgramWithSourceName None src
