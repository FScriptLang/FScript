namespace FScript.Language

type TokenKind =
    | EOF
    | Newline
    | Indent
    | Dedent
    | Ident of string
    | TypeVariable of string
    | IntLit of int64
    | MinIntMagnitude
    | FloatLit of float
    | StringLit of string
    | InterpString of string
    | BoolLit of bool
    | Let
    | Rec
    | Private
    | And
    | Fun
    | Match
    | With
    | When
    | If
    | Then
    | Else
    | Elif
    | Raise
    | For
    | In
    | Arrow
    | FatArrow
    | Equals
    | Bar
    | LParen
    | RParen
    | LBracket
    | RBracket
    | LBracketBar
    | BarRBracket
    | Semicolon
    | Comma
    | Colon
    | Dot
    | RangeDots
    | Hash
    | Import
    | As
    | Include
    | Module
    | LBrace
    | RBrace
    | Type
    | Typeof
    | Nameof
    | Of
    | Plus
    | Minus
    | Star
    | Slash
    | Percent
    | Less
    | Greater
    | LessEqual
    | GreaterEqual
    | BitAnd | BitOr | BitXor | Tilde
    | AndAnd
    | OrOr
    | PipeForward
    | Cons
    | Append

[<StructuralEquality; StructuralComparison>]
type Token = { Kind: TokenKind; Span: Span }
