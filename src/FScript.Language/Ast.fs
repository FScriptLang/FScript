namespace FScript.Language

type BackendImport =
    { ModulePath: string
      MemberName: string
      Span: Span }

type TypeDef =
    { Name: string
      TypeParameters: string list
      IsRecursive: bool
      /// Qualified name of the first declaration in an explicit type rec ... and ... group.
      RecursiveGroup: string option
      IsPrivate: bool
      PrivateFields: Set<string>
      Bounds: IntegerRange option
      Fields: (string * TypeRef) list
      Cases: (string * TypeRef option) list
      Import: BackendImport option
      Span: Span }
    member d.QualifiedCasesOnly = d.IsPrivate && d.Name.Contains(".")

and TypeRef =
    | TRRange of IntegerRange
    | TRName of string
    | TRVariable of string
    | TRApplied of string * TypeRef list
    | TRForall of parameters: string list * result: TypeRef option
    | TRTuple of TypeRef list
    | TRFun of TypeRef * TypeRef
    | TRPostfix of TypeRef * string
    | TRMap of TypeRef * TypeRef
    | TRRecord of (string * TypeRef) list
    | TRStructuralRecord of (string * TypeRef) list

/// Data-only enum values keep the portable evaluator independent of CLR reflection.
/// Members are in unsigned value order, with aliases collapsed by the importer.
type EnumValue =
    { TypeName: string
      Bits: int64
      Width: int
      Unsigned: bool
      Members: (int64 * string) list }
    member x.Complement() =
        // Signed values already have sign extension. Narrow unsigned values
        // need the high bits cleared after complementing the 64-bit carrier.
        let bits =
            if x.Unsigned && x.Width < 64 then (~~~x.Bits) &&& ((1L <<< x.Width) - 1L)
            else ~~~x.Bits
        { x with Bits = bits }
    override x.ToString() =
        let numeric () = if x.Unsigned then string (uint64 x.Bits) else string x.Bits
        match List.tryFind (fun (n,_) -> n = x.Bits) x.Members with
        | Some(_,label) -> label
        | None when Types.isFlagsName x.TypeName && x.Bits <> 0L ->
            let mutable rest = x.Bits
            let mutable names = []
            for n,label in List.rev x.Members do
                if n <> 0L && rest &&& n = n then
                    rest <- rest &&& ~~~n
                    names <- label :: names
            if rest = 0L then String.concat ", " names else numeric ()
        | None -> numeric ()

type BitwiseOperator =
    | AndBits | OrBits | XorBits
    member op.Apply(a: int64, b: int64) =
        match op with
        | AndBits -> a &&& b
        | OrBits -> a ||| b
        | XorBits -> a ^^^ b
    static member TryParse = function
        | "&&&" -> Some AndBits | "|||" -> Some OrBits | "^^^" -> Some XorBits
        | _ -> None

type FlagOperation =
    | Combine | Remove | Toggle | Has
    member op.Apply(a: EnumValue, b: EnumValue) =
        match op with
        | Has -> Choice2Of2(a.Bits &&& b.Bits = b.Bits)
        | Combine -> Choice1Of2 { a with Bits = a.Bits ||| b.Bits }
        | Remove -> Choice1Of2 { a with Bits = a.Bits &&& ~~~b.Bits }
        | Toggle -> Choice1Of2 { a with Bits = a.Bits ^^^ b.Bits }
    static member TryParse = function
        | "combine" -> Some Combine | "remove" -> Some Remove
        | "toggle" -> Some Toggle | "has" -> Some Has
        | _ -> None

type Literal =
    | LEnum of EnumValue
    | LInt of int64
    | LFloat of float
    | LBool of bool
    | LString of string

/// Data-only attribute syntax. This cannot contain executable expressions.
type StaticData =
    | SDLocated of StaticData * Span
    | SDLiteral of Literal
    | SDUnit
    | SDList of StaticData list
    | SDTuple of StaticData list
    | SDRecord of (string * StaticData) list
    | SDConstructor of string * StaticData option

type Attribute =
    { Name: string
      Arguments: string list
      Metadata: StaticData option
      Span: Span }

/// Only qualified enum members can appear in a constant flag pattern.
/// Import resolution folds this tree to a single LEnum before inference.
type FlagPattern =
    | FlagMember of qualifier: string * memberName: string * Span
    | FlagComplement of FlagPattern
    | FlagBinary of BitwiseOperator * FlagPattern * FlagPattern

type Pattern =
    | PWildcard of Span
    | PVar of string * Span
    | PLiteral of Literal * Span
    | PNil of Span
    | PCons of Pattern * Pattern * Span
    | PTuple of Pattern list * Span
    | PRecord of (string * Pattern) list * Span
    | PMap of (Pattern * Pattern) list * Pattern option * Span
    | PSome of Pattern * Span
    | PNone of Span
    | PUnionCase of string option * string * Pattern option * Span
    | PTypeRef of TypeRef * Span
    | PFlagExpression of FlagPattern * Span

and Param =
    { Name: string
      Annotation: TypeRef option
      Default: Expr option
      Span: Span }

and Expr =
    | EUnit of Span
    | ELiteral of Literal * Span
    | EVar of string * Span
    | ETypeApply of Expr * TypeRef list * Span
    // Evaluator-only annotations added after type inference.
    | EEvaluationType of Expr * Type
    | EClosureSignature of Expr * Type
    | ENamedArgument of name: string * value: Expr * span: Span
    | EParen of Expr * Span
    | ELambda of Param * Expr * Span
    | EApply of Expr * Expr * Span
    | EIf of Expr * Expr * Expr * Span
    | ERaise of Expr * Span
    | EFor of string * Expr * Expr * Span
    | EMatch of Expr * (Pattern * Expr option * Expr * Span) list * Span
    | ELet of string * Expr * Expr * bool * TypeRef option * parameterCount: int * Span
    | ELetPattern of Pattern * Expr * Expr * Span
    | ELetRecGroup of (string * Param list * TypeRef option * Expr * Span) list * Expr * Span
    | EList of Expr list * Span
    | ERange of Expr * Expr * Span
    | ETuple of Expr list * Span
    | ERecord of (string * Expr) list * Span
    | EStructuralRecord of (string * Expr) list * Span
    | EMap of MapEntry list * Span
    | ERecordUpdate of Expr * (string * Expr) list * Span
    | EStructuralRecordUpdate of Expr * (string * Expr) list * Span
    | EFieldGet of Expr * string * Span
    | EIndexGet of Expr * Expr * Span
    | ECons of Expr * Expr * Span
    | EAppend of Expr * Expr * Span
    | EComplement of Expr * Span
    | EBinOp of string * Expr * Expr * Span
    | ESome of Expr * Span
    | ENone of Span
    | ETypeOf of string * Span
    | ENameOf of string * Span
    | EInterpolatedString of InterpolatedPart list * Span

and InterpolatedPart =
    | IPText of string
    | IPExpr of Expr

and MapEntry =
    | MEKeyValue of Expr * Expr
    | MESpread of Expr

and Stmt =
    | SType of TypeDef
    | SImport of string * string * Span
    | SLet of string * Param list * TypeRef option * Expr * bool * bool * Span
    | SLetPattern of Pattern * Expr * bool * Span
    | SLetRecGroup of (string * Param list * TypeRef option * Expr * Span) list * bool * Span
    | SBackendImport of string * TypeRef * BackendImport * Span
    | SAttributed of Attribute list * Stmt * Span
    | SExpr of Expr
    | SNuGetImport of alias: string * namespaceName: string * Span
    | SDotNetImport of alias: string * namespaceName: string * Span

type Program = Stmt list

module Ast =
    // Internal syntax markers use names that cannot be spelled as source attributes.
    [<Literal>]
    let receiverAttribute = "#this"

    [<Literal>]
    let internal importedByAttribute = "#importedBy"

    // A receiver marker spans the declaration name through the this token.
    // The end identifies its parameter even in a mutually recursive group.
    let extensionName (attributes: Attribute list) (parameters: Param list) =
        match parameters with
        | [] -> None
        | first :: _ ->
            attributes |> List.tryPick (fun a ->
                match a.Name, a.Arguments with
                | "#this", [name] when first.Span.Start <= a.Span.End && a.Span.End <= first.Span.End -> Some name
                | _ -> None)

    // Ordinary scripts can still infer literals as TInt immediately and run
    // without collecting expression types for the evaluator.
    let private usesSyntax calls (program: Program) =
        let rec annotation = function
            | TRRange _ -> not calls
            | TRForall(_, t) -> Option.exists annotation t
            | TRPostfix(t, _) -> annotation t
            | TRMap(a,b) | TRFun(a,b) -> annotation a || annotation b
            | TRApplied(_,ts) | TRTuple ts -> List.exists annotation ts
            | TRRecord fields | TRStructuralRecord fields -> List.exists (snd >> annotation) fields
            | TRName _ | TRVariable _ -> false
        let parameter (p: Param) = if calls then p.Default.IsSome else Option.exists annotation p.Annotation
        let rec expression = function
            | ETypeApply(EFieldGet(EVar("Int",_), ("convert" | "tryConvert"),_), _, _) -> not calls
            | ETypeApply(e,ts,_) -> List.exists annotation ts || expression e
            | ELambda(p,e,_) -> parameter p || expression e
            | ELet(_,a,b,_,t,_,_) -> Option.exists annotation t || expression a || expression b
            | ELetRecGroup(bs,e,_) -> List.exists binding bs || expression e
            | EMatch(e,cs,_) -> expression e || List.exists (fun (_,guard,body,_) -> Option.exists expression guard || expression body) cs
            | EIf(c,a,b,_) -> expression c || expression a || expression b
            | ELetPattern(_,a,b,_) | EFor(_,a,b,_) | EApply(a,b,_) | ERange(a,b,_)
            | EIndexGet(a,b,_) | ECons(a,b,_) | EAppend(a,b,_) | EBinOp(_,a,b,_) -> expression a || expression b
            | ENamedArgument(_,e,_) -> calls || expression e
            | EComplement(e,_) | EParen(e,_) | ERaise(e,_) | EFieldGet(e,_,_) | ESome(e,_)
            | EEvaluationType(e,_) | EClosureSignature(e,_) -> expression e
            | ETuple(es,_) | EList(es,_) -> List.exists expression es
            | ERecord(fs,_) | EStructuralRecord(fs,_) -> List.exists (snd >> expression) fs
            | ERecordUpdate(e,fs,_) | EStructuralRecordUpdate(e,fs,_) -> expression e || List.exists (snd >> expression) fs
            | EMap(entries,_) -> entries |> List.exists (function MEKeyValue(k,v) -> expression k || expression v | MESpread e -> expression e)
            | EInterpolatedString(parts,_) -> parts |> List.exists (function IPExpr e -> expression e | IPText _ -> false)
            | EUnit _ | ELiteral _ | EVar _ | ENone _ | ETypeOf _ | ENameOf _ -> false
        and binding (_,ps,t,e,_) = List.exists parameter ps || Option.exists annotation t || expression e
        let rec statement = function
            | SType def -> (not calls && def.Bounds.IsSome) || List.exists (snd >> annotation) def.Fields || List.exists (snd >> Option.exists annotation) def.Cases
            | SLet(n,ps,t,e,_,_,s) -> binding(n,ps,t,e,s)
            | SLetRecGroup(bs,_,_) -> List.exists binding bs
            | SBackendImport(_,t,_,_) -> annotation t
            | SLetPattern(_,e,_,_) | SExpr e -> expression e
            | SAttributed(_,s,_) -> statement s
            | SImport _ | SNuGetImport _ | SDotNetImport _ -> false
        List.exists statement program

    let usesIntegerRanges program = usesSyntax false program
    let internal usesCallSyntax program = usesSyntax true program

    /// Constructor references retain their own source locations for editor tooling.
    let staticDataReferences fallback data =
        let rec collect span = function
            | SDLocated(data, location) -> collect location data
            | SDConstructor(name, payload) -> (name, span) :: (payload |> Option.map (collect span) |> Option.defaultValue [])
            | SDList items | SDTuple items -> items |> List.collect (collect span)
            | SDRecord fields -> fields |> List.collect (snd >> collect span)
            | SDLiteral _ | SDUnit -> []
        collect fallback data

    let spanOfPattern pat =
        match pat with
        | PWildcard s -> s
        | PVar (_, s) -> s
        | PLiteral (_, s) -> s
        | PNil s -> s
        | PCons (_, _, s) -> s
        | PTuple (_, s) -> s
        | PRecord (_, s) -> s
        | PMap (_, _, s) -> s
        | PSome (_, s) -> s
        | PNone s -> s
        | PUnionCase (_, _, _, s) -> s
        | PTypeRef (_, s) | PFlagExpression (_, s) -> s

    let rec spanOfExpr expr =
        match expr with
        | EUnit s -> s
        | ELiteral (_, s) -> s
        | EVar (_, s) -> s
        | ETypeApply (_, _, s) -> s
        | EEvaluationType (inner, _) | EClosureSignature (inner, _) -> spanOfExpr inner
        | ENamedArgument(_,_,s) | EParen (_, s) -> s
        | ELambda (_, _, s) -> s
        | EApply (_, _, s) -> s
        | EIf (_, _, _, s) -> s
        | ERaise (_, s) -> s
        | EFor (_, _, _, s) -> s
        | EMatch (_, _, s) -> s
        | ELet (_, _, _, _, _, _, s) -> s
        | ELetPattern (_, _, _, s) -> s
        | ELetRecGroup (_, _, s) -> s
        | EList (_, s) -> s
        | ERange (_, _, s) -> s
        | ETuple (_, s) -> s
        | ERecord (_, s) -> s
        | EStructuralRecord (_, s) -> s
        | EMap (_, s) -> s
        | ERecordUpdate (_, _, s) -> s
        | EStructuralRecordUpdate (_, _, s) -> s
        | EFieldGet (_, _, s) -> s
        | EIndexGet (_, _, s) -> s
        | ECons (_, _, s) -> s
        | EAppend (_, _, s) -> s
        | EComplement (_, s) -> s
        | EBinOp (_, _, _, s) -> s
        | ESome (_, s) -> s
        | ENone s -> s
        | ETypeOf (_, s) -> s
        | ENameOf (_, s) -> s
        | EInterpolatedString (_, s) -> s

    let spanOfStmt statement =
        match statement with
        | SType definition -> definition.Span
        | SNuGetImport(_, _, span) | SDotNetImport(_, _, span) | SImport(_, _, span) | SLet(_, _, _, _, _, _, span) | SLetPattern(_, _, _, span)
        | SLetRecGroup(_, _, span) | SBackendImport(_, _, _, span) | SAttributed(_, _, span) -> span
        | SExpr expression -> spanOfExpr expression
