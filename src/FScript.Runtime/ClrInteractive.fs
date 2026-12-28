namespace FScript.Runtime

open FScript.Language

/// A REPL owns one loaded environment. The ordinary interactive engine stays
/// incremental until the first direct import needs CLR overload resolution.
module ClrInteractive =
    type Session =
        private
            { Environment: LoadedEnvironment
              Ordinary: Interactive.Session option
              Imports: Program
              DeclarationsRev: Program
              TypedCount: int
              State: Eval.ProgramState }

    type Submission =
        { Session: Session
          TypedProgram: TypeInfer.TypedProgram
          State: Eval.ProgramState }

    let private declarations previous program =
        program |> List.fold (fun acc stmt -> match stmt with SExpr _ -> acc | _ -> stmt::acc) previous

    let private count typed =
        typed |> List.sumBy (function TypeInfer.TSExpr _ -> 0 | _ -> 1)

    let create (loaded: LoadedEnvironment) prelude =
        let initial = Interactive.submit (Interactive.createWithRegistration loaded.Registration) prelude
        let session =
            { Environment = loaded; Ordinary = Some initial.Session; Imports = []
              DeclarationsRev = declarations [] prelude; TypedCount = count initial.TypedProgram
              State = initial.State }
        { Session = session; TypedProgram = initial.TypedProgram; State = initial.State }

    let submit (session: Session) program =
        let isImport = function SDotNetImport _ | SNuGetImport _ -> true | _ -> false
        let imports = program |> List.takeWhile isImport
        let statements = program |> List.skip imports.Length
        let retained = declarations session.DeclarationsRev statements
        let finish ordinary imports typed state =
            let next =
                { session with Ordinary = ordinary; Imports = imports; DeclarationsRev = retained
                               TypedCount = session.TypedCount + count typed; State = state }
            { Session = next; TypedProgram = typed; State = state }
        match session.Ordinary with
        | Some ordinary when not (List.exists isImport program) ->
            let result = Interactive.submit ordinary program
            finish (Some result.Session) [] result.TypedProgram result.State
        | _ ->
            let loaded = session.Environment
            let aliases = session.Imports @ imports
            // Resolve against source declarations for named arguments, overloads
            // and extensions. Standalone expressions never enter the next input.
            let combined = aliases @ List.rev session.DeclarationsRev @ statements
            let prepared =
                // Parsing is complete. A duplicate alias or misplaced import
                // is a resolution error, never a request for another line.
                try DotNetImports.prepareInteractive loaded.Libraries loaded.Registration combined
                with ParseException err -> raise (TypeException { Span = err.Span; Message = err.Message })
            let typed = TypeInfer.inferProgramWithRegistration prepared.Registration prepared.Program
            let submitted = List.skip session.TypedCount typed
            let linked =
                Eval.resumeWithBindings session.State prepared.Registration typed (prepared.Bindings |> List.map _.Function)
            let state = Eval.evalProgramFromState linked submitted
            // Closures capture their own call sites. Drop transient expression
            // bindings from the session before resolving the next input.
            let env = prepared.Bindings |> List.fold (fun (acc: Env) b -> acc.Remove b.Function.Name) state.Env
            finish None aliases submitted { state with Env = env }
