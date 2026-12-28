namespace FScript.Runtime

open System.IO
open FScript.Language

module ScriptHost =
    type FunctionSignature =
        { Name: string
          ParameterNames: string list
          ParameterTypes: Type list
          ReturnType: Type }

    type LoadedScript =
        { Permissions: HostPermissions
          Exports: ExportSignatures.ExportInfo list
          TypeDefs: Map<string, Type>
          Env: Env
          ExportedFunctionNames: string list
          ExportedFunctionSet: Set<string>
          ExportedFunctions: Map<string, Value>
          ExportedFunctionSignatures: Map<string, FunctionSignature>
          ExportedValueNames: string list
          ExportedValueSet: Set<string>
          ExportedValues: Map<string, Value>
          LastValue: Value
          ExitCode: int }

    let private isCallable value =
        match value with
        | VClosure _ -> true
        | VExternal _ -> true
        | VUnionCtor _ -> true
        | _ -> false

    let private collectFunctionSignatures (program: TypeInfer.TypedProgram) : Map<string, FunctionSignature> =
        let rec flatten t =
            match t with
            | TFun (argument, result) ->
                let rest, final = flatten result
                argument :: rest, final
            | other -> [], other
        let declared = ExportSignatures.fromTypedProgram program
        ExportSignatures.declaredBindings program
        |> List.choose (fun (name, t) ->
            let parameters, result = flatten t
            if parameters.IsEmpty then None
            else
                let names =
                    match declared.TryFind name with
                    | Some signature -> signature.ParameterNames
                    | None -> parameters |> List.mapi (fun index _ -> $"arg{index + 1}")
                Some (name, { Name = name; ParameterNames = names; ParameterTypes = parameters; ReturnType = result }))
        |> Map.ofList

    let private loadTypedProgram (registration: ExtensionRegistration) exports (typed: TypeInfer.TypedProgram) : LoadedScript =
        let state = Eval.evalProgramWithRegistrationState registration typed
        let exportedNames =
            ExportSignatures.declaredBindings typed |> List.map fst
            |> List.distinct
            |> List.sort

        let functionNames =
            exportedNames
            |> List.filter (fun name ->
                match state.Env.TryFind name with
                | Some value -> isCallable value
                | None -> false)
        let functionSet = functionNames |> Set.ofList
        let functions =
            functionNames
            |> List.choose (fun name ->
                match state.Env.TryFind name with
                | Some value -> Some (name, value)
                | None -> None)
            |> Map.ofList

        let functionSignatures =
            collectFunctionSignatures typed
            |> Map.filter (fun name _ -> functionSet |> Set.contains name)

        let valueNames =
            exportedNames
            |> List.filter (fun name ->
                match state.Env.TryFind name with
                | Some value -> not (isCallable value)
                | None -> false)
        let valueSet = valueNames |> Set.ofList
        let values =
            valueNames
            |> List.choose (fun name ->
                match state.Env.TryFind name with
                | Some value -> Some (name, value)
                | None -> None)
            |> Map.ofList

        { Permissions = registration.Permissions
          Exports = exports
          TypeDefs = state.TypeDefs
          Env = state.Env
          ExportedFunctionNames = functionNames
          ExportedFunctionSet = functionSet
          ExportedFunctions = functions
          ExportedFunctionSignatures = functionSignatures
          ExportedValueNames = valueNames
          ExportedValueSet = valueSet
          ExportedValues = values
          LastValue = state.LastValue
          ExitCode = state.ExitCode }

    let private loadProgram registration program =
        let registration = HostInterop.permitted registration
        let resolved = TypeInfer.inferResolvedProgramWithRegistration registration program
        loadTypedProgram registration (ExportSignatures.fromResolvedProgram resolved) resolved.TypedProgram

    /// Runs analysis once before evaluation and reports warnings to the host.
    /// Existing load APIs never enter this path or construct analysis state.
    let loadProgramWithTaskSharingAnalysis registration purity options report program =
        let registration = HostInterop.permitted registration
        let resolved = TypeInfer.inferResolvedProgramWithRegistrationAndPurity registration purity program
        let options = TaskSharingContracts.withRuntime registration options
        TaskSharingAnalysis.analyze registration options resolved |> List.iter report
        loadTypedProgram registration (ExportSignatures.fromResolvedProgram resolved) resolved.TypedProgram

    let loadSourceWithTaskSharingAnalysis registration purity options report source =
        let program = FScript.parse source
        if program |> List.exists (function SImport _ -> true | _ -> false) then
            raise (HostCommon.evalError "'import' is only supported when loading scripts from files")
        loadProgramWithTaskSharingAnalysis registration purity options report program

    let loadFileWithTaskSharingAnalysis registration purity options report path =
        let fullPath = Path.GetFullPath(path)
        let root = Path.GetDirectoryName(fullPath) |> Option.ofObj |> Option.defaultValue (Directory.GetCurrentDirectory())
        FScript.parseFileWithIncludes root fullPath
        |> loadProgramWithTaskSharingAnalysis registration purity options report

    let loadSourceWithRegistration (registration: ExtensionRegistration) (source: string) : LoadedScript =
        let program = FScript.parse source
        if program |> List.exists (function SImport _ -> true | _ -> false) then
            raise (HostCommon.evalError "'import' is only supported when loading scripts from files")
        loadProgram registration program

    /// Resolve framework and NuGet imports in source using the trusted host environment.
    let loadSourceWithEnvironment (environment: LoadedEnvironment) source =
        let prepared = DotNetImports.prepareSourceWithLibraries environment.Libraries (HostInterop.permitted environment.Registration) [] source
        loadProgram prepared.Registration prepared.Program

    /// Resolve file, framework and NuGet imports using the trusted host environment.
    let loadFileWithEnvironment (environment: LoadedEnvironment) path =
        let fullPath = Path.GetFullPath path
        let root = Path.GetDirectoryName fullPath |> Option.ofObj |> Option.defaultValue (Directory.GetCurrentDirectory())
        let prepared = DotNetImports.prepareFileWithLibraries environment.Libraries id (HostInterop.permitted environment.Registration) [] root fullPath
        loadProgram prepared.Registration prepared.Program

    /// Enable framework imports for a trusted host. Native permission is still required.
    let loadSourceWithDotNetImports registration source =
        let prepared = DotNetImports.prepareSource (HostInterop.permitted registration) [] source
        loadProgram prepared.Registration prepared.Program

    let loadFileWithDotNetImports registration path =
        let fullPath = Path.GetFullPath path
        let root = Path.GetDirectoryName fullPath |> Option.ofObj |> Option.defaultValue (Directory.GetCurrentDirectory())
        let prepared = DotNetImports.prepareFile (HostInterop.permitted registration) [] root fullPath
        loadProgram prepared.Registration prepared.Program

    let loadFileWithRegistration (registration: ExtensionRegistration) (path: string) : LoadedScript =
        let fullPath = Path.GetFullPath(path)
        let rootDirectory =
            match Path.GetDirectoryName(fullPath) with
            | null
            | "" -> Directory.GetCurrentDirectory()
            | dir -> dir
        let program = FScript.parseFileWithIncludes rootDirectory fullPath
        loadProgram registration program

    let loadSourceWithIncludesAndRegistration
        (registration: ExtensionRegistration)
        (rootDirectory: string)
        (entryFile: string)
        (entrySource: string)
        (resolveImportedSource: string -> string option)
        : LoadedScript =
        let program =
            FScript.parseSourceWithIncludesResolver
                rootDirectory
                entryFile
                entrySource
                resolveImportedSource
        loadProgram registration program

    /// Inspects exports without executing top-level bindings or expressions.
    let inspectProgramWithRegistration registration program =
        let registration = HostInterop.permitted registration
        TypeInfer.inferResolvedProgramWithRegistration registration program
        |> ExportSignatures.fromResolvedProgram

    let inspectSourceWithRegistration registration source =
        FScript.parse source |> inspectProgramWithRegistration registration

    let listFunctions (loaded: LoadedScript) : string list =
        loaded.ExportedFunctionNames

    let listValues (loaded: LoadedScript) : string list =
        loaded.ExportedValueNames

    let getValue (loaded: LoadedScript) (valueName: string) : Value =
        if not (loaded.ExportedValueSet |> Set.contains valueName) then
            raise (HostCommon.evalError $"Unknown exported value '{valueName}'")
        else
            match loaded.ExportedValues |> Map.tryFind valueName with
            | Some value -> value
            | None -> raise (HostCommon.evalError $"Unknown exported value '{valueName}'")

    let invokeWithExitCode (loaded: LoadedScript) (functionName: string) (args: Value list) : Eval.InvocationResult =
        if not (loaded.ExportedFunctionSet |> Set.contains functionName) then
            if loaded.ExportedValueSet |> Set.contains functionName then
                raise (HostCommon.evalError $"'{functionName}' is a value and cannot be invoked")
            else
                raise (HostCommon.evalError $"Unknown exported function '{functionName}'")
        else
            match loaded.ExportedFunctions |> Map.tryFind functionName with
            | Some fnValue when isCallable fnValue ->
                match loaded.ExportedFunctionSignatures.TryFind functionName with
                | Some signature ->
                    let fullType = List.foldBack (fun argument result -> TFun(argument, result)) signature.ParameterTypes signature.ReturnType
                    let mutable exitCode=0
                    let value=HostInterop.validateCall loaded.TypeDefs fullType args (fun () ->
                        let result=Eval.invokeValueWithPermissionsAndExitCode loaded.Permissions loaded.TypeDefs fnValue args
                        exitCode<-result.ExitCode
                        result.Value)
                    {Value=value;ExitCode=exitCode}
                | None -> Eval.invokeValueWithPermissionsAndExitCode loaded.Permissions loaded.TypeDefs fnValue args
            | Some _ ->
                raise (HostCommon.evalError $"'{functionName}' is not callable")
            | None ->
                raise (HostCommon.evalError $"Unknown exported function '{functionName}'")

    let invoke loaded functionName args = (invokeWithExitCode loaded functionName args).Value

    let loadSource externs source = loadSourceWithRegistration (HostInterop.ofExterns externs) source
    let loadFile externs path = loadFileWithRegistration (HostInterop.ofExterns externs) path
    let loadSourceWithIncludes externs root entry source resolver =
        loadSourceWithIncludesAndRegistration (HostInterop.ofExterns externs) root entry source resolver

    let loadSourceWithPermissions permissions externs source =
        loadSourceWithRegistration (HostInterop.ofExternsWithPermissions permissions externs) source

    let loadFileWithPermissions permissions externs path =
        loadFileWithRegistration (HostInterop.ofExternsWithPermissions permissions externs) path
