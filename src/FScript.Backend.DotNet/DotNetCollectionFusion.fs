namespace FScript.Compiler

open FScript.Language

/// Pure, total, single-consumer pipelines become bounded tail loops in ordinary
/// LIR. Existing call reduction, scalar replacement and tail lowering do the rest.
module internal DotNetCollectionFusion =
    type private Stage = Map of Lir.Expression | Filter of Lir.Expression

    type private Consumer =
        | Fold of Lir.Expression
        | Count
        | IsEmpty
        | Exists of Lir.Expression
        | Forall of Lir.Expression
        | TryHead
        | TryFind of Lir.Expression

    // Inline only straight-line scalar callbacks here. In particular there
    // are no local binders to rename or conditional arms to speculate into.
    let private tryInvariantCallback (functions: Map<Lir.FunctionId,Lir.Function>) effect (callback: Lir.Expression) arity =
        let rec parameters remaining ids (value: Lir.Expression) =
            match remaining,value.Node with
            | 0,_ -> Some(List.rev ids,value)
            | _,Lir.MakeClosure(id,_) ->
                let fn=functions.[id]
                parameters (remaining-1) (fn.Parameter::ids) fn.Body
            | _ -> None
        let scalar = function TInt | TBool | TFloat | TString -> true | _ -> false
        let rec eligible (value: Lir.Expression) =
            match value.Node with
            | Lir.Load _ | Lir.Constant _ -> scalar value.Type
            | Lir.Interpolate parts ->
                parts |> List.forall (function Lir.TextPart _ -> true | Lir.ValuePart part -> eligible part)
            | Lir.Operation((Lir.BooleanAnd | Lir.BooleanOr),_) -> false
            | Lir.Operation(_,args) -> scalar value.Type && List.forall eligible args
            | Lir.CallClosure _ | Lir.PipeClosure _ | Lir.TailCallClosure _ | Lir.TailPipeClosure _ ->
                let fn,args=LirSimplification.application value
                match fn.Node with
                | Lir.Intrinsic _ -> scalar value.Type && List.forall eligible args
                | _ -> false
            | _ -> false
        match parameters arity [] callback with
        | Some(ids,body) when eligible body && effect body=LirEffects.Pure ->
            let varying = Set.ofList ids
            // Keep cheap arithmetic in the loop. Only lift allocating
            // conversions and their immediate size observation.
            let rec candidate (value: Lir.Expression) =
                let fn,args=LirSimplification.application value
                match fn.Node,args with
                | Lir.Intrinsic ("Int.toString" | "Float.toString" | "String.toLower" | "String.toUpper"
                                | "String.trim" | "String.trimStart" | "String.trimEnd"),[_] -> true
                | Lir.Intrinsic "String.length",[input] -> candidate input
                | _ -> false
            let invariant value =
                candidate value && Set.isEmpty (Set.intersect varying (LirOptimization.loadedSymbols value))
            let rec contains (value: Lir.Expression) =
                if invariant value then true else
                match value.Node with
                | Lir.Operation(_,args) -> List.exists contains args
                | Lir.Interpolate parts ->
                    parts |> List.exists (function Lir.TextPart _ -> false | Lir.ValuePart part -> contains part)
                | _ -> LirSimplification.application value |> snd |> List.exists contains
            if contains body then Some(ids,body,invariant) else None
        | _ -> None

    let optimize (program: Lir.Program) =
        let children=LirTraversal.mapChildren
        let effect=LirEffects.create program
        let functions=program.Functions |> List.map (fun fn -> fn.Id,fn) |> Map.ofList
        let invariantCallback=tryInvariantCallback functions effect
        let simplifyObserver=LirSimplification.listObserverSimplifier program effect
        let mutable maximum = -1
        let note id=maximum <- max maximum (Lir.symbolNumber id)
        let rec collect (value: Lir.Expression) =
            match value.Node with
            | Lir.Load id | Lir.Let(id,_,_,_,_) | Lir.ForEach(id,_,_,_,_) -> note id
            | Lir.MakeClosure(_,captures) -> List.iter note captures
            | Lir.LetRecursiveGroup(bindings,_) -> bindings |> List.iter (fun (id,_,_,_) -> note id)
            | Lir.DecisionTree(_,cases) -> cases |> List.iter (fun item -> Set.iter note (Lir.planBindingIds item.Plan))
            | _ -> ()
            children (fun child -> collect child;child) value |> ignore
        for item in program.Types do note item.Id
        for item in program.Declarations do note item.Id;collect item.Value
        for fn in program.Functions do note fn.Parameter;collect fn.Body
        Option.iter collect program.Entry
        let fresh ()=maximum <- maximum+1;Lir.SymbolId maximum
        let mutable nextFunction=program.Functions |> List.map (fun fn -> Lir.functionNumber fn.Id) |> List.fold max -1 |> (+) 1
        let freshFunction ()=let id=Lir.FunctionId nextFunction in nextFunction <- nextFunction+1;id
        let added=ResizeArray<Lir.Function>()
        let spine = LirSimplification.application
        let rec countUses id (value: Lir.Expression) =
            match value.Node with
            | Lir.Load symbol when symbol=id -> 1
            | Lir.MakeClosure(_,captures) when List.contains id captures -> 2 // escaping
            | _ ->
                let mutable count=0
                children (fun child -> count <- count+countUses id child;child) value |> ignore
                count
        let rec replace id replacement (value: Lir.Expression) =
            match value.Node with
            | Lir.Load symbol when symbol=id -> replacement
            | _ -> children (replace id replacement) value
        let rec expose (value: Lir.Expression) =
            let value=children expose value
            match value.Node with
            | Lir.Let(id,_,false,binding,body) when effect binding=LirEffects.Pure && effect body=LirEffects.Pure && countUses id body=1 ->
                expose (replace id binding body)
            | _ -> value
        let inlineInvariant (prefixes: ResizeArray<_>) ids args body invariant =
            let inputs=List.zip ids args |> Map.ofList
            let rec inlineBody (value: Lir.Expression) =
                match value.Node with
                | Lir.Load id -> Map.tryFind id inputs |> Option.defaultValue value
                | _ when invariant value ->
                    let id=fresh ()
                    prefixes.Add(id,"$invariant",value)
                    {value with Node=Lir.Load id}
                | _ -> children inlineBody value
            inlineBody body
        let withPrefixes prefixes (result: Lir.Expression) =
            (List.ofSeq prefixes,result) ||> List.foldBack (fun (id,name,binding) body ->
                {result with Node=Lir.Let(id,name,false,binding,body)})
        // A materialized list still needs its callback. Specialize a private
        // copy at this call site so other uses retain their own captures.
        let materialize (value: Lir.Expression) root (fn: Lir.Expression) (input: Lir.Expression) (ids,body,invariant) =
            let prefixes=ResizeArray<_>()
            let parameter=fresh ()
            let parameterType=match fn.Type with TFun(t,_) -> t | _ -> invalidOp "Expected list callback."
            let argument={fn with Type=parameterType;Node=Lir.Load parameter}
            let body=inlineInvariant prefixes ids [argument] body invariant
            let captures=LirLowering.capturedReferences (Set.singleton parameter) body |> Set.toList
            let id=freshFunction ()
            added.Add({Id=id;Parameter=parameter;Name="$item";ParameterType=parameterType
                       Captures=captures;ReturnType=body.Type;Span=fn.Span;Body=body})
            let callback={fn with Node=Lir.MakeClosure(id,captures)}
            let partial={fn with Type=TFun(input.Type,value.Type);Node=Lir.CallClosure(root,callback)}
            withPrefixes prefixes {value with Node=Lir.CallClosure(partial,input)}
        let create (original: Lir.Expression) (source: Lir.Expression) stages consumer (initial: Lir.Expression) =
            let prefixes=ResizeArray<Lir.SymbolId * string * Lir.Expression>()
            let rec prepare (value: Lir.Expression) =
                match value.Node with
                | Lir.Let(id,name,false,binding,body) when effect binding=LirEffects.Pure -> prefixes.Add(id,name,binding);prepare body
                | _ -> value
            let stages=stages |> List.map (function Map fn -> Map(prepare fn) | Filter fn -> Filter(prepare fn))
            let consumer =
                match consumer with
                | Fold fn -> Fold(prepare fn)
                | Exists fn -> Exists(prepare fn)
                | Forall fn -> Forall(prepare fn)
                | TryFind fn -> TryFind(prepare fn)
                | Count | IsEmpty | TryHead -> consumer
            let span=original.Span
            let make t node : Lir.Expression={Type=t;Span=span;Node=node}
            let load t id=make t (Lir.Load id)
            let bind id binding (body: Lir.Expression)=make body.Type (Lir.Let(id,"$fused",false,binding,body))
            let call (fn: Lir.Expression) argument =
                let result=match fn.Type with TFun(_,result) -> result | _ -> invalidOp "Fused callback signature."
                make result (Lir.CallClosure(fn,argument))
            let invoke fn args =
                match invariantCallback fn (List.length args) with
                | None -> List.fold call fn args
                | Some(ids,body,invariant) ->
                    inlineInvariant prefixes ids args body invariant
            let operation t op args=make t (Lir.Operation(op,args))
            let int value=make TInt (Lir.Constant(Lir.Int value))
            let stateType=original.Type
            let outer,inner=freshFunction (),freshFunction ()
            let self,index,state=fresh (),fresh (),fresh ()
            let loopType=TFun(TInt,TFun(stateType,stateType))
            let current=load TInt index
            let accumulator=load stateType state
            let first,last,sourceId,initialId=fresh (),fresh (),fresh (),fresh ()
            let isRange=match source.Node with Lir.Range _ -> true | _ -> false
            // The state expression must be evaluated once before the termination
            // check; range endpoints may be Int64.MinValue/MaxValue.
            let continueWith result =
                let stateId=fresh ()
                let nextState=load stateType stateId
                let nextIndex=
                    if isRange then make TInt (Lir.Branch(operation TBool Lir.NumericLessThanOrEqual [load TInt first;load TInt last],operation TInt Lir.IntAdd [current;int 1L],operation TInt Lir.IntSubtract [current;int 1L]))
                    else operation TInt Lir.IntAdd [current;int 1L]
                let next=call (call (load loopType self) nextIndex) nextState
                let body=if isRange then make stateType (Lir.Branch(operation TBool Lir.StructuralEqual [current;load TInt last],nextState,next)) else next
                bind stateId result body
            let boolean b = make TBool (Lir.Constant(Lir.Bool b))
            let consume input =
                // An early return is valid only after proving the whole eager
                // pipeline total. A failed search keeps the original seed.
                let branch predicate yes no = make stateType (Lir.Branch(invoke predicate [input],yes,no))
                match consumer with
                | Fold folder -> continueWith (invoke folder [accumulator;input])
                | Count -> continueWith (operation TInt Lir.IntAdd [accumulator;int 1L])
                | IsEmpty -> boolean false
                | Exists predicate -> branch predicate (boolean true) (continueWith accumulator)
                | Forall predicate -> branch predicate (continueWith accumulator) (boolean false)
                | TryHead -> make stateType (Lir.SomeValue input)
                | TryFind predicate -> branch predicate (make stateType (Lir.SomeValue input)) (continueWith accumulator)
            let rec applyStages input = function
                | [] -> consume input
                | Map mapper::rest ->
                    let mapped=invoke mapper [input]
                    let id=fresh ()
                    bind id mapped (applyStages (load mapped.Type id) rest)
                | Filter predicate::rest -> make stateType (Lir.Branch(invoke predicate [input],applyStages input rest,continueWith accumulator))
            let itemType=match source.Type with TList t -> t | _ -> invalidOp "Fused source type."
            let body=
                if isRange then applyStages current stages else
                    let item=fresh ()
                    let input=make (TOption itemType) (Lir.IndexGet(load source.Type sourceId,current))
                    let plan: Lir.PatternPlan={Span=span;Checks=[Lir.SomeCheck []];Bindings=[{Id=item;Name="$item";Type=itemType;Projection=[Lir.OptionValue]}];Maps=[]}
                    let fallback: Lir.PatternPlan={Span=span;Checks=[];Bindings=[];Maps=[]}
                    let failure=make stateType (Lir.Fail(make TString (Lir.Constant(Lir.String "Invalid fused collection index."))))
                    let decision=make stateType (Lir.DecisionTree(input,[{Plan=plan;Guard=None;Body=applyStages (load itemType item) stages;Span=span};{Plan=fallback;Guard=None;Body=failure;Span=span}]))
                    let length=make TInt (Lir.CallClosure(make (TFun(source.Type,TInt)) (Lir.Intrinsic "List.length"),load source.Type sourceId))
                    make stateType (Lir.Branch(operation TBool Lir.NumericLessThan [current;length],decision,accumulator))
            let innerCaptures=LirLowering.capturedReferences (Set.singleton state) body |> Set.toList
            added.Add({Id=inner;Parameter=state;Name="$fusedState";ParameterType=stateType;Captures=innerCaptures;ReturnType=stateType;Span=span;Body=body})
            let closure=make (TFun(stateType,stateType)) (Lir.MakeClosure(inner,innerCaptures))
            let outerCaptures=LirLowering.capturedReferences (Set.singleton index) closure |> Set.toList
            added.Add({Id=outer;Parameter=index;Name="$fusedIndex";ParameterType=TInt;Captures=outerCaptures;ReturnType=closure.Type;Span=span;Body=closure})
            let start=if isRange then load TInt first else int 0L
            let invocation=call (call (load loopType self) start) (load initial.Type initialId)
            let result=make stateType (Lir.Let(self,"$fusedLoop",true,make loopType (Lir.MakeClosure(outer,outerCaptures)),invocation))
            let result=bind initialId initial result
            let result=
                match source.Node with
                | Lir.Range(a,b) -> bind first a (bind last b result)
                | _ -> bind sourceId source result
            withPrefixes prefixes result
        let rec rewrite (value: Lir.Expression) =
            // Match the complete producer chain before visiting its subexpressions.
            let value = simplifyObserver value
            let root,args=spine value
            let rec producers source stages =
                let root,args=spine source
                match root.Node,args with
                | Lir.Intrinsic "List.map",[callback;input] -> producers input (Map callback::stages)
                | Lir.Intrinsic "List.filter",[callback;input] -> producers input (Filter callback::stages)
                | Lir.Intrinsic "List.rev",[inner] ->
                    let fn,args=spine inner
                    match fn.Node,args with
                    | Lir.Intrinsic "List.rev",[input] -> producers input stages
                    | _ -> source,stages
                | _ -> source,stages
            let seed node : Lir.Expression = {value with Node=node}
            let boolean b = seed (Lir.Constant(Lir.Bool b))
            let fuse input consumer initial =
                let source,stages=producers input []
                let beneficial =
                    match source.Node,consumer with
                    | Lir.Range _,(Count | IsEmpty) -> not stages.IsEmpty
                    | Lir.Range _,_ -> true
                    | _ when not stages.IsEmpty || not (obj.ReferenceEquals(input,source)) -> true
                    | _,Fold fn -> Option.isSome (invariantCallback fn 2)
                    | _,(Exists fn | Forall fn | TryFind fn) -> Option.isSome (invariantCallback fn 1)
                    | _ -> false
                if beneficial && effect value=LirEffects.Pure then create value source stages consumer initial
                else children rewrite value
            match root.Node,args with
            | Lir.Intrinsic ("List.map" | "List.filter"),[fn;input] ->
                match invariantCallback fn 1 with
                | Some plan when effect value=LirEffects.Pure -> materialize value root fn (rewrite input) plan
                | _ -> children rewrite value
            | Lir.Intrinsic "List.fold",[folder;initial;input] -> fuse input (Fold folder) initial
            | Lir.Intrinsic "List.length",[input] -> fuse input Count (seed (Lir.Constant(Lir.Int 0L)))
            | Lir.Intrinsic "List.isEmpty",[input] -> fuse input IsEmpty (boolean true)
            | Lir.Intrinsic "List.exists",[fn;input] -> fuse input (Exists fn) (boolean false)
            | Lir.Intrinsic "List.forall",[fn;input] -> fuse input (Forall fn) (boolean true)
            | Lir.Intrinsic "List.tryHead",[input] -> fuse input TryHead (seed Lir.NoneValue)
            | Lir.Intrinsic "List.tryFind",[fn;input] -> fuse input (TryFind fn) (seed Lir.NoneValue)
            | _ -> children rewrite value
        let functions=program.Functions |> List.map (fun fn -> {fn with Body=fn.Body |> expose |> rewrite})
        let declarations=program.Declarations |> List.map (fun item -> {item with Value=item.Value |> expose |> rewrite})
        let entry=program.Entry |> Option.map (expose >> rewrite)
        {program with Functions=functions @ List.ofSeq added;Declarations=declarations;Entry=entry}
        |> LirOptimization.optimize
