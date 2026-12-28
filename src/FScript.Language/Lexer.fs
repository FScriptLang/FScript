namespace FScript.Language

open System

module Lexer =
    let private isIdentStart c = Char.IsLetter c || c = '_'
    let private isIdentPart c = Char.IsLetterOrDigit c || c = '_' || c = '\''

    let private numberToken (source: string) start length span hex hasDot =
        let invalid message = raise (ParseException { Message = message; Span = span })
        if hasDot then
            let text = source.Substring(start, length)
            if text.Contains "_" then invalid "Separators are only allowed in integers"
#if FABLE_COMPILER
            FloatLit(Double.Parse text)
#else
            FloatLit(Double.Parse(text, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture))
#endif
        else
            // Accumulate the magnitude exactly, including the extra unit allowed after minus.
            let radix = if hex then 16UL else 10UL
            let limit = 0x8000000000000000UL
            let mutable magnitude = 0UL
            let mutable afterDigit = false
            for index = start + (if hex then 1 else 0) to start + length - 1 do
                match source.[index] with
                | '_' when afterDigit -> afterDigit <- false
                | c ->
                    let digit =
                        if c >= '0' && c <= '9' then int c - int '0'
                        elif hex && c >= 'a' && c <= 'f' then int c - int 'a' + 10
                        elif hex && c >= 'A' && c <= 'F' then int c - int 'A' + 10
                        else invalid "Expected an integer digit"
                    let value = uint64 digit
                    if magnitude > (limit - value) / radix then invalid "Integer outside signed 64-bit bounds"
                    magnitude <- magnitude * radix + value
                    afterDigit <- true
            if not afterDigit then invalid "Expected an integer digit"
            if magnitude = limit then MinIntMagnitude else IntLit(int64 magnitude)

    let private mkSpan sourceName line col length =
        let startPos = { File = sourceName; Line = line; Column = col }
        let endPos = { File = sourceName; Line = line; Column = col + length }
        { Start = startPos; End = endPos }

    // Compare the source slice before allocating a persistent identifier.
    // "in" remains an ordinary identifier in layout-style let expressions.
    let private keywordToken (source: string) start length =
        let inline matches (word: string) =
            length = word.Length &&
#if FABLE_COMPILER
            source.Substring(start, length) = word
#else
            source.AsSpan(start, length).SequenceEqual(word.AsSpan())
#endif
        match source[start] with
        | 'a' when matches "and" -> ValueSome And
        | 'a' when matches "as" -> ValueSome As
        | 'e' when matches "elif" -> ValueSome Elif
        | 'e' when matches "else" -> ValueSome Else
        | 'f' when matches "false" -> ValueSome (BoolLit false)
        | 'f' when matches "for" -> ValueSome For
        | 'f' when matches "fun" -> ValueSome Fun
        | 'i' when matches "if" -> ValueSome If
        | 'i' when matches "import" -> ValueSome Import
        | 'i' when matches "include" -> ValueSome Include
        | 'l' when matches "let" -> ValueSome Let
        | 'm' when matches "match" -> ValueSome Match
        | 'm' when matches "module" -> ValueSome Module
        | 'n' when matches "nameof" -> ValueSome TokenKind.Nameof
        | 'o' when matches "of" -> ValueSome TokenKind.Of
        | 'p' when matches "private" -> ValueSome Private
        | 'r' when matches "raise" -> ValueSome Raise
        | 'r' when matches "rec" -> ValueSome Rec
        | 't' when matches "then" -> ValueSome Then
        | 't' when matches "true" -> ValueSome (BoolLit true)
        | 't' when matches "type" -> ValueSome TokenKind.Type
        | 't' when matches "typeof" -> ValueSome TokenKind.Typeof
        | 'w' when matches "when" -> ValueSome When
        | 'w' when matches "with" -> ValueSome With
        | _ -> ValueNone

    let private addToken kind span (tokens: ResizeArray<Token>) =
        tokens.Add({ Kind = kind; Span = span })

    let private readString (sourceName: string option) (src: string) (i: int) (line: int) (col: int) =
        let sb = System.Text.StringBuilder()
        let mutable idx = i + 1
        let mutable cLine = line
        let mutable cCol = col + 1
        let mutable doneFlag = false
        while idx < src.Length && not doneFlag do
            let ch = src.[idx]
            if ch = '"' then
                doneFlag <- true
                idx <- idx + 1
                cCol <- cCol + 1
            else
                if ch = '\\' && idx + 1 < src.Length then
                    let next = src.[idx + 1]
                    match next with
                    | 'n' -> sb.Append('\n') |> ignore
                    | 't' -> sb.Append('\t') |> ignore
                    | '"' -> sb.Append('"') |> ignore
                    | '\\' -> sb.Append('\\') |> ignore
                    | _ -> sb.Append(next) |> ignore
                    idx <- idx + 2
                    cCol <- cCol + 2
                else
                    sb.Append(ch) |> ignore
                    if ch = '\n' then
                        cLine <- cLine + 1
                        cCol <- 1
                    else
                        cCol <- cCol + 1
                    idx <- idx + 1
        if not doneFlag then
            raise (ParseException { Message = "Unterminated string literal"; Span = mkSpan sourceName line col 1 })
        sb.ToString(), idx, cLine, cCol

    let private readInterpolatedRaw (sourceName: string option) (src: string) (i: int) (line: int) (col: int) =
        let mutable idx = i + 2 // skip $"
        let mutable cLine = line
        let mutable cCol = col + 2
        let mutable doneFlag = false
        let mutable escaped = false
        let mutable placeholderDepth = 0
        let mutable inPlaceholderString = false
        let mutable placeholderEscaped = false

        while idx < src.Length && not doneFlag do
            let ch = src.[idx]
            if placeholderDepth > 0 then
                if inPlaceholderString then
                    if placeholderEscaped then
                        placeholderEscaped <- false
                    else
                        match ch with
                        | '\\' -> placeholderEscaped <- true
                        | '"' -> inPlaceholderString <- false
                        | _ -> ()
                else
                    match ch with
                    | '"' ->
                        inPlaceholderString <- true
                    | '{' ->
                        placeholderDepth <- placeholderDepth + 1
                    | '}' ->
                        placeholderDepth <- placeholderDepth - 1
                    | _ -> ()

                if ch = '\n' then
                    cLine <- cLine + 1
                    cCol <- 1
                else
                    cCol <- cCol + 1
                idx <- idx + 1
            elif escaped then
                escaped <- false
                if ch = '\n' then
                    cLine <- cLine + 1
                    cCol <- 1
                else
                    cCol <- cCol + 1
                idx <- idx + 1
            else
                match ch with
                | '\\' ->
                    escaped <- true
                    idx <- idx + 1
                    cCol <- cCol + 1
                | '{' when idx + 1 < src.Length && src.[idx + 1] = '{' ->
                    idx <- idx + 2
                    cCol <- cCol + 2
                | '{' ->
                    placeholderDepth <- 1
                    idx <- idx + 1
                    cCol <- cCol + 1
                | '"' ->
                    doneFlag <- true
                    idx <- idx + 1
                    cCol <- cCol + 1
                | '\n' ->
                    idx <- idx + 1
                    cLine <- cLine + 1
                    cCol <- 1
                | _ ->
                    idx <- idx + 1
                    cCol <- cCol + 1

        if not doneFlag then
            raise (ParseException { Message = "Unterminated interpolated string literal"; Span = mkSpan sourceName line col 2 })

        let start = i + 2
        let contentLen = (idx - 1) - start
        let raw = if contentLen <= 0 then "" else src.Substring(start, contentLen)
        raw, idx, cLine, cCol

    let private tokenizeCore (sourceName: string option) (startLine: int) (startColumn: int) (src: string) =
        // Bound the initial reservation for comment-heavy files and long strings.
        let tokens = ResizeArray<Token>(min 16384 (src.Length / 3))
        let indentStack = ResizeArray<int>()
        indentStack.Add(0)

        let mutable i = 0
        let mutable line = startLine
        let mutable col = startColumn
        let mutable atLineStart = true
        let mutable inLetBindingHead = false
        let mutable parenDepth = 0
        let mutable bracketDepth = 0
        let mutable braceDepth = 0

        let emitIndentChanges newIndent span =
            let insideDelimiterContext () =
                parenDepth > 0 || bracketDepth > 0 || braceDepth > 0

            let current = indentStack.[indentStack.Count - 1]
            if newIndent > current then
                indentStack.Add(newIndent)
                addToken Indent span tokens
            elif newIndent < current then
                let mutable j = indentStack.Count - 1
                while j > 0 && indentStack.[j] > newIndent do
                    indentStack.RemoveAt(j)
                    addToken Dedent span tokens
                    j <- j - 1
                if indentStack.[indentStack.Count - 1] <> newIndent then
                    if insideDelimiterContext () && indentStack.[indentStack.Count - 1] < newIndent then
                        // Allow continuation indentation levels inside open delimiters
                        // (for example compact list literals with multiline record items).
                        indentStack.Add(newIndent)
                        addToken Indent span tokens
                    else
                        raise (ParseException { Message = "Inconsistent indentation"; Span = span })
            else
                ()

        while i < src.Length do
            let ch = src.[i]
            if atLineStart then
                let mutable idx = i
                let mutable indent = 0
                let mutable cCol = col
                let mutable onlyWhitespace = true
                while idx < src.Length && (src.[idx] = ' ' || src.[idx] = '\t') do
                    indent <- indent + (if src.[idx] = '\t' then 4 else 1)
                    idx <- idx + 1
                    cCol <- cCol + 1
                if idx < src.Length && src.[idx] = '\n' then
                    addToken Newline (mkSpan sourceName line col 1) tokens
                    i <- idx + 1
                    line <- line + 1
                    col <- 1
                    atLineStart <- true
                elif idx < src.Length && src.[idx] = '/' && idx + 1 < src.Length && src.[idx + 1] = '/' then
                    while i < src.Length && src.[i] <> '\n' do i <- i + 1
                    addToken Newline (mkSpan sourceName line col 1) tokens
                    if i < src.Length && src.[i] = '\n' then
                        i <- i + 1
                        line <- line + 1
                        col <- 1
                    atLineStart <- true
                else
                    let span = mkSpan sourceName line col 1
                    let startsWithParameterHead =
                        idx < src.Length && (src.[idx] = '(' || isIdentStart src.[idx])
                    if inLetBindingHead && startsWithParameterHead then
                        ()
                    else
                        emitIndentChanges indent span
                    i <- idx
                    col <- cCol
                    atLineStart <- false
                onlyWhitespace |> ignore
            else
                match ch with
                | ' ' | '\t' ->
                    i <- i + 1
                    col <- col + 1
                | '\r' ->
                    i <- i + 1
                | '\n' ->
                    addToken Newline (mkSpan sourceName line col 1) tokens
                    i <- i + 1
                    line <- line + 1
                    col <- 1
                    atLineStart <- true
                | '/' when i + 1 < src.Length && src.[i + 1] = '/' ->
                    while i < src.Length && src.[i] <> '\n' do i <- i + 1
                | '(' when i + 1 < src.Length && src.[i + 1] = '*' ->
                    raise (ParseException { Message = "Block comments are not supported"; Span = mkSpan sourceName line col 2 })
                | '"' ->
                    let str, idx, nline, ncol = readString sourceName src i line col
                    let span = mkSpan sourceName line col (idx - i)
                    addToken (StringLit str) span tokens
                    i <- idx
                    line <- nline
                    col <- ncol
                | '$' when i + 1 < src.Length && src.[i + 1] = '"' ->
                    let raw, idx, nline, ncol = readInterpolatedRaw sourceName src i line col
                    let span = mkSpan sourceName line col (idx - i)
                    addToken (InterpString raw) span tokens
                    i <- idx
                    line <- nline
                    col <- ncol
                | c when c = '$' || Char.IsDigit c ->
                    let start = i
                    let startCol = col
                    let hex = c = '$'
                    let mutable idx = i + 1
                    let scanDigits () =
                        while idx < src.Length && (Char.IsDigit src.[idx] || src.[idx] = '_' || (hex && isIdentPart src.[idx])) do
                            idx <- idx + 1
                    scanDigits ()
                    let hasDot = not hex && idx + 1 < src.Length && src.[idx] = '.' && Char.IsDigit src.[idx + 1]
                    if hasDot then
                        idx <- idx + 1
                        scanDigits ()
                    let length = idx - start
                    let span = mkSpan sourceName line startCol length
                    let token = numberToken src start length span hex hasDot
                    addToken token span tokens
                    i <- idx
                    col <- startCol + (idx - start)
                | '\'' when i + 1 < src.Length && isIdentStart src.[i + 1] ->
                    let mutable finish = i + 2
                    while finish < src.Length && isIdentPart src.[finish] do finish <- finish + 1
                    let length = finish - i
                    addToken (TypeVariable (src.Substring(i + 1, length - 1))) (mkSpan sourceName line col length) tokens
                    i <- finish
                    col <- col + length
                | c when isIdentStart c ->
                    let start = i
                    let startCol = col
                    let mutable idx = i + 1
                    while idx < src.Length && isIdentPart src.[idx] do idx <- idx + 1
                    let span = mkSpan sourceName line startCol (idx - start)
                    match keywordToken src start (idx - start) with
                    | ValueSome k ->
                        addToken k span tokens
                        match k with
                        | Let
                        | And -> inLetBindingHead <- true
                        | _ -> ()
                    | ValueNone -> addToken (Ident(src.Substring(start, idx - start))) span tokens
                    i <- idx
                    col <- startCol + (idx - start)
                | '-' when i + 1 < src.Length && src.[i + 1] = '>' ->
                    addToken Arrow (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | ':' when i + 1 < src.Length && src.[i + 1] = ':' ->
                    addToken Cons (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '<' when i + 1 < src.Length && src.[i + 1] = '=' ->
                    addToken LessEqual (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '>' when i + 1 < src.Length && src.[i + 1] = '=' ->
                    addToken GreaterEqual (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | ('&' | '|' | '^') as c when i + 2 < src.Length && src.[i+1] = c && src.[i+2] = c ->
                    let kind = match c with '&' -> BitAnd | '|' -> BitOr | _ -> BitXor
                    addToken kind (mkSpan sourceName line col 3) tokens
                    i <- i + 3
                    col <- col + 3
                | '~' ->
                    addToken Tilde (mkSpan sourceName line col 1) tokens
                    i <- i + 1
                    col <- col + 1
                | '&' when i + 1 < src.Length && src.[i + 1] = '&' ->
                    addToken AndAnd (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '|' when i + 1 < src.Length && src.[i + 1] = ']' ->
                    addToken BarRBracket (mkSpan sourceName line col 2) tokens
                    if bracketDepth > 0 then bracketDepth <- bracketDepth - 1
                    i <- i + 2
                    col <- col + 2
                | '|' when i + 1 < src.Length && src.[i + 1] = '|' ->
                    addToken OrOr (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '|' when i + 1 < src.Length && src.[i + 1] = '>' ->
                    addToken PipeForward (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '+' -> addToken Plus (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '-' -> addToken Minus (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '*' -> addToken Star (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '/' -> addToken Slash (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '%' -> addToken Percent (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '=' when i + 1 < src.Length && src.[i + 1] = '>' ->
                    addToken FatArrow (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '=' ->
                    addToken Equals (mkSpan sourceName line col 1) tokens
                    inLetBindingHead <- false
                    i <- i + 1
                    col <- col + 1
                | '<' -> addToken Less (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '>' -> addToken Greater (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '|' -> addToken Bar (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '@' -> addToken Append (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '(' ->
                    addToken LParen (mkSpan sourceName line col 1) tokens
                    parenDepth <- parenDepth + 1
                    i <- i + 1
                    col <- col + 1
                | ')' ->
                    addToken RParen (mkSpan sourceName line col 1) tokens
                    if parenDepth > 0 then parenDepth <- parenDepth - 1
                    i <- i + 1
                    col <- col + 1
                | '[' when i + 1 < src.Length && src.[i + 1] = '|' ->
                    addToken LBracketBar (mkSpan sourceName line col 2) tokens
                    bracketDepth <- bracketDepth + 1
                    i <- i + 2
                    col <- col + 2
                | '[' ->
                    addToken LBracket (mkSpan sourceName line col 1) tokens
                    bracketDepth <- bracketDepth + 1
                    i <- i + 1
                    col <- col + 1
                | ']' ->
                    addToken RBracket (mkSpan sourceName line col 1) tokens
                    if bracketDepth > 0 then bracketDepth <- bracketDepth - 1
                    i <- i + 1
                    col <- col + 1
                | ';' -> addToken Semicolon (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | ',' -> addToken Comma (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | ':' -> addToken Colon (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '.' when i + 1 < src.Length && src.[i + 1] = '.' ->
                    addToken RangeDots (mkSpan sourceName line col 2) tokens
                    i <- i + 2
                    col <- col + 2
                | '.' -> addToken Dot (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '#' -> addToken Hash (mkSpan sourceName line col 1) tokens; i <- i + 1; col <- col + 1
                | '{' ->
                    addToken LBrace (mkSpan sourceName line col 1) tokens
                    braceDepth <- braceDepth + 1
                    i <- i + 1
                    col <- col + 1
                | '}' ->
                    addToken RBrace (mkSpan sourceName line col 1) tokens
                    if braceDepth > 0 then braceDepth <- braceDepth - 1
                    i <- i + 1
                    col <- col + 1
                | _ ->
                    raise (ParseException { Message = sprintf "Unexpected character '%c'" ch; Span = mkSpan sourceName line col 1 })

        addToken Newline (mkSpan sourceName line col 1) tokens
        while indentStack.Count > 1 do
            indentStack.RemoveAt(indentStack.Count - 1)
            addToken Dedent (mkSpan sourceName line col 1) tokens
        addToken EOF (mkSpan sourceName line col 1) tokens
        tokens

    let internal tokenizeArrayWithSourceNameAndOrigin sourceName startLine startColumn src : Token array =
        (tokenizeCore sourceName startLine startColumn src).ToArray()

    let tokenizeWithSourceNameAndOrigin sourceName startLine startColumn src : Token list =
        tokenizeCore sourceName startLine startColumn src |> Seq.toList

    let tokenizeWithSourceName (sourceName: string option) (src: string) : Token list =
        tokenizeWithSourceNameAndOrigin sourceName 1 1 src

    let tokenize (src: string) : Token list =
        tokenizeWithSourceName None src
