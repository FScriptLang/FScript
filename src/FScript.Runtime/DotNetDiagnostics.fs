namespace FScript.Runtime

open FScript.Language

/// Details attached to direct .NET import type errors. Indices are one-based
/// and exclude implicit receivers and CLR output parameters.
module DotNetDiagnostics =
    type Parameter = { Name: string; ClrType: string; Optional: bool }
    type Issue =
        | UnknownType
        | UnavailableAssembly of name: string
        | UnsupportedType of reason: string
        | MissingMember of kind: string
        | UnsupportedSignature
        | GenericInference of reason: string
        | Ambiguous
        | NoMatch of inferred: Type
        | ArgumentMismatch of index: int * actual: Type * expected: Type list
        | IncompleteApplication of missing: Parameter list list

    type Overload = { ClrSignature: string; ScriptType: Type }
    type Rejection = { ClrSignature: string; Reason: string; InputCount: int }
    type Diagnostic =
        { Span: Span
          MemberName: string
          Issue: Issue
          Candidates: Overload list
          Rejected: Rejection list }

    let tryGet (error: exn) =
        match error.Data[typeof<Diagnostic>] with
        | :? Diagnostic as detail -> Some detail
        | _ -> None

    let private alternatives types =
        types |> List.map Types.typeToString |> List.distinct |> List.sort |> String.concat " or "

    let private examples label lines =
        match lines |> List.distinct |> List.sort with
        | [] -> ""
        | items ->
            let shown = items |> List.truncate 4 |> String.concat "\n  "
            let more = if items.Length > 4 then $"\n  … and {items.Length - 4} more" else ""
            $"\n{label}\n  {shown}{more}"

    let format (d: Diagnostic) =
        let name = d.MemberName
        let summary =
            match d.Issue with
            | UnknownType -> $"Unknown .NET type '{name}' in the available framework assemblies."
            | UnavailableAssembly assembly -> $"The .NET type '{name}' belongs to '{assembly}', which is unavailable for direct imports."
            | UnsupportedType reason -> $"Unsupported .NET type '{name}'. {reason}"
            | MissingMember kind -> $"No {kind} '{name}'."
            | UnsupportedSignature -> $"No supported signature for '{name}'."
            | GenericInference reason -> $"Cannot specialize generic method '{name}'. {reason}"
            | Ambiguous ->
                let signatures = d.Candidates |> List.map _.ScriptType |> List.distinct
                let hint =
                    if signatures.Length = 1 then "The CLR overloads have the same FScript type. An annotation cannot distinguish them."
                    else $"Add a type annotation to select a signature such as {Types.typeToString signatures.Head}."
                $"Ambiguous .NET method '{name}'. {hint}"
            | NoMatch inferred -> $"No matching overload of '{name}' for {Types.typeToString inferred}."
            | ArgumentMismatch(index,actual,[]) ->
                $"Argument count mismatch for '{name}'. No overload accepts argument {index} ({Types.typeToString actual})."
            | ArgumentMismatch(index,actual,expected) ->
                $"No matching overload of '{name}'. Argument {index} type mismatch. Expected {alternatives expected}, got {Types.typeToString actual}."
            | IncompleteApplication missing ->
                let parameter p =
                    if p.Optional then $"{p.Name}: {p.ClrType} (optional, supply by name)"
                    else $"{p.Name}: {p.ClrType}"
                let groups = missing |> List.map (function [] -> "()" | ps -> ps |> List.map parameter |> String.concat ", ")
                $"'{name}' is partially applied. Supply the remaining arguments before accessing a member." + examples "Missing arguments" groups
        let candidates = d.Candidates |> List.map (fun c -> $"{c.ClrSignature} as {Types.typeToString c.ScriptType}")
        let rejected = d.Rejected |> List.map (fun r -> $"{r.ClrSignature} — {r.Reason}")
        summary + examples "Candidates" candidates + examples "Unsupported signatures" rejected

    let internal report span name issue candidates rejected =
        let detail = { Span = span; MemberName = name; Issue = issue; Candidates = candidates; Rejected = rejected }
        let error = TypeException { Span = span; Message = format detail }
        error.Data[typeof<Diagnostic>] <- detail
        raise error
