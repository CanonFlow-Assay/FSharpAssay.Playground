module Playground.Tooling.FcsMetricsAndClones

open System
open System.Globalization
open System.IO
open System.Xml.Linq
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open Playground.Tooling.ProcessRunner
open Playground.Tooling.Workspace

let complexitySpecVersion = "fs-fcs-cc/1.0"
let cloneSpecVersion = "fs-fcs-norm/1.0"
let crapBasisVersion = "reconciled-branch-cobertura/1.0"

let private checker = lazy (FSharpChecker.Create(keepAssemblyContents = true))

let private platformRefs =
    lazy
        (let fsCore = typeof<option<int>>.Assembly.Location
         let tpa =
             match AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") with
             | :? string as text ->
                 text.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                 |> Array.filter File.Exists
             | _ -> [||]
         Array.append [| fsCore |] tpa
         |> Array.distinctBy (fun p -> Path.GetFileName(p).ToLowerInvariant())
         |> Array.map (fun p -> "-r:" + p))

type CoverageCount =
    { Covered: int
      Valid: int }
    member this.Percent =
        if this.Valid > 0 then Math.Round(100m * decimal this.Covered / decimal this.Valid, 2, MidpointRounding.AwayFromZero)
        else 0m
    member this.Fraction =
        if this.Valid > 0 then decimal this.Covered / decimal this.Valid else 0m

type CoverageJoin =
    | Reconciled of lines: CoverageCount * branches: CoverageCount
    | ZeroBranches of lines: CoverageCount
    | Unknown of reason: string

type CrapResult =
    | Measured of score: decimal * basis: string
    | Unavailable of reason: string

let computeCrap (cc: int) (coverage: CoverageJoin) =
    if cc < 1 then
        Unavailable "invalid-cyclomatic-complexity"
    else
        match coverage with
        | Unknown reason ->
            Unavailable(if String.IsNullOrWhiteSpace reason then "coverage-unknown" else "coverage-unknown:" + reason)
        | ZeroBranches _ ->
            Unavailable "zero-branch-opportunities"
        | Reconciled(_, branches) when branches.Valid <= 0 ->
            Unavailable "zero-branch-opportunities"
        | Reconciled(_, branches) ->
            let uncov = 1m - branches.Fraction
            let raw = (decimal (cc * cc) * uncov * uncov * uncov) + decimal cc
            Measured(Math.Round(raw, 2, MidpointRounding.AwayFromZero), crapBasisVersion)

type private SymbolReviewObservation =
    { Path: string
      Symbol: string
      Line: int
      Column: int
      CyclomaticComplexity: int
      Coverage: CoverageJoin
      Crap: CrapResult }

let private summarizeFiles (symbols: seq<SymbolReviewObservation>) =
    let files =
        symbols
        |> Seq.groupBy _.Path
        |> Seq.map (fun (path, observations) ->
            let ordered =
                observations
                |> Seq.sortBy (fun item -> -item.CyclomaticComplexity, item.Line, item.Column)
                |> Seq.toArray
            let highest = Array.head ordered
            let warnings =
                ordered
                |> Array.choose (fun item ->
                    match item.Coverage with
                    | Reconciled(lines, branches) when lines.Covered >= 0 && lines.Covered <= lines.Valid
                                                      && branches.Covered >= 0 && branches.Covered < branches.Valid ->
                        Some {| code = "unexercised-branches"
                                symbol = item.Symbol
                                line = item.Line
                                column = item.Column
                                cyclomaticComplexity = item.CyclomaticComplexity
                                branchesCovered = branches.Covered
                                branchesValid = branches.Valid |}
                    | _ -> None)
            let maxCrap =
                ordered
                |> Seq.choose (fun item -> match item.Crap with Measured(score, _) -> Some score | Unavailable _ -> None)
                |> Seq.sortDescending
                |> Seq.tryHead
            let unknown = ordered |> Array.filter (fun item -> match item.Coverage with Unknown _ -> true | _ -> false)
            maxCrap,
            {| file = path
               observedSymbols = ordered.Length
               maxCyclomaticComplexity = highest.CyclomaticComplexity
               mostComplexSymbol = highest.Symbol
               mostComplexLine = highest.Line
               maxMeasuredCrap = maxCrap |> Option.map box |> Option.defaultValue null
               unknownCoverageSymbols = unknown.Length
               warnings = warnings |})
        |> Seq.sortBy (fun (maxCrap, file) -> -file.warnings.Length, maxCrap.IsNone, -(defaultArg maxCrap 0m), -file.maxCyclomaticComplexity, file.file)
        |> Seq.map snd
        |> Seq.toArray
    {| schema = "assay-file-review/1.0"; authority = "advisory"; producer = "fcs-cobertura"; files = files |}

let isGeneratedSource (relativePath: string) =
    let norm = relativePath.Replace('\\', '/')
    let parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries)
    if parts |> Array.exists (fun s -> s = "obj" || s = "bin") then true
    else
        let name = Path.GetFileName(norm)
        name.EndsWith(".AssemblyInfo.fs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".AssemblyAttributes.fs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".g.fs", StringComparison.OrdinalIgnoreCase)

type private CoberturaLine =
    { Line: int
      Hits: int
      BranchesCovered: int
      BranchesValid: int
      ClassName: string }

let private parseConditionCoverage (attr: string) =
    if String.IsNullOrWhiteSpace attr then 0, 0
    else
        let openIdx = attr.IndexOf('(')
        let slashIdx = attr.IndexOf('/', openIdx + 1)
        let closeIdx = attr.IndexOf(')', slashIdx + 1)
        if openIdx >= 0 && slashIdx > openIdx && closeIdx > slashIdx then
            match Int32.TryParse(attr.Substring(openIdx + 1, slashIdx - openIdx - 1), NumberStyles.Integer, CultureInfo.InvariantCulture),
                  Int32.TryParse(attr.Substring(slashIdx + 1, closeIdx - slashIdx - 1), NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | (true, cov), (true, total) -> cov, total
            | _ -> 0, 0
        else 0, 0

let private loadCobertura (coberturaPath: string) (workspaceRoot: string) =
    let workspaceRoot = Path.GetFullPath(workspaceRoot)
    let doc = XDocument.Load(coberturaPath)
    let sources =
        match doc.Root.Element(XName.Get "sources") with
        | null -> [||]
        | el ->
            [| for s in el.Elements(XName.Get "source") do
                   let v = s.Value.Replace('\\', '/')
                   if Path.IsPathRooted v then yield v |]

    let mutable byFile : Map<string, CoberturaLine list> = Map.empty
    for cls in doc.Descendants(XName.Get "class") do
        let rawFile =
            match cls.Attribute(XName.Get "filename") with
            | null -> ""
            | a -> a.Value.Replace('\\', '/')
        let className =
            match cls.Attribute(XName.Get "name") with
            | null -> ""
            | a -> a.Value
        let candidates =
            if rawFile.StartsWith("/_/", StringComparison.Ordinal) then
                [| Path.GetFullPath(Path.Combine(workspaceRoot, rawFile.Substring(3))) |]
            elif Path.IsPathRooted rawFile then
                [| Path.GetFullPath(rawFile) |]
            elif sources.Length > 0 then
                sources
                |> Array.map (fun s -> Path.GetFullPath(Path.Combine(s, rawFile)))
                |> Array.filter File.Exists
                |> Array.distinct
            else
                [| Path.GetFullPath(Path.Combine(workspaceRoot, rawFile)) |]

        let inWorkspace =
            candidates
            |> Array.filter (fun p ->
                File.Exists p && (p = workspaceRoot || p.StartsWith(workspaceRoot + string Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            |> Array.distinct

        if inWorkspace.Length = 1 then
            let rel = relativeFrom workspaceRoot inWorkspace[0]
            let linesEl = cls.Element(XName.Get "lines")
            let parsedLines =
                if isNull linesEl then []
                else
                    [ for ln in linesEl.Elements(XName.Get "line") do
                          let num = match ln.Attribute(XName.Get "number") with null -> 0 | a -> int a.Value
                          let hits = match ln.Attribute(XName.Get "hits") with null -> 0 | a -> int a.Value
                          let isBr = match ln.Attribute(XName.Get "branch") with null -> false | a -> String.Equals(a.Value, "true", StringComparison.OrdinalIgnoreCase)
                          let bCov, bVal =
                              if isBr then
                                  match ln.Attribute(XName.Get "condition-coverage") with
                                  | null -> 0, 0
                                  | a -> parseConditionCoverage a.Value
                              else 0, 0
                          if num > 0 then
                              yield { Line = num; Hits = hits; BranchesCovered = bCov; BranchesValid = bVal; ClassName = className } ]
            let existing = byFile |> Map.tryFind rel |> Option.defaultValue []
            byFile <- Map.add rel (existing @ parsedLines) byFile
    byFile

let rec private patBoundIdents (pat: SynPat) : string list =
    match pat with
    | SynPat.Named(ident = SynIdent(ident, _)) -> [ ident.idText ]
    | SynPat.Typed(pat = inner)
    | SynPat.Paren(pat = inner)
    | SynPat.Attrib(pat = inner) -> patBoundIdents inner
    | SynPat.Tuple(elementPats = pats)
    | SynPat.ArrayOrList(elementPats = pats) -> pats |> List.collect patBoundIdents
    | SynPat.LongIdent(longDotId = SynLongIdent(id = lid); argPats = argPats) ->
        let subPats =
            match argPats with
            | SynArgPats.Pats pats -> pats |> List.collect patBoundIdents
            | SynArgPats.NamePatPairs(pats = pairs) -> pairs |> List.collect (fun f -> patBoundIdents f.Pattern)
        match lid with
        | [ single ] when Char.IsLower(single.idText, 0) || single.idText.StartsWith("_", StringComparison.Ordinal) ->
            single.idText :: subPats
        | _ -> subPats
    | SynPat.As(lhsPat = l; rhsPat = r) -> patBoundIdents l @ patBoundIdents r
    | _ -> []

let private headBindingNameAndParams (headPat: SynPat) (valData: SynValData) =
    let curriedArity = valData.SynValInfo.CurriedArgInfos |> List.sumBy List.length
    let rec unwrap pat =
        match pat with
        | SynPat.Named(ident = SynIdent(ident, _)) -> ident.idText, ident.idRange, []
        | SynPat.LongIdent(longDotId = SynLongIdent(id = lid); argPats = argPats) ->
            let name = lid |> List.map (fun i -> i.idText) |> String.concat "."
            let nameRange = (List.last lid).idRange
            let pNames =
                match argPats with
                | SynArgPats.Pats pats -> pats |> List.collect patBoundIdents
                | SynArgPats.NamePatPairs(pats = pairs) -> pairs |> List.collect (fun f -> patBoundIdents f.Pattern)
            name, nameRange, pNames
        | SynPat.Typed(pat = inner)
        | SynPat.Paren(pat = inner)
        | SynPat.Attrib(pat = inner) -> unwrap inner
        | _ -> "binding", headPat.Range, []
    let name, idRange, paramNames = unwrap headPat
    name, idRange, max curriedArity paramNames.Length, paramNames

let private isUnconditionalWildcard (clause: SynMatchClause) =
    let SynMatchClause(pat = pat; whenExpr = whenExpr) = clause
    whenExpr.IsNone
    && (match pat with
        | SynPat.Wild _ | SynPat.Named _ -> true
        | _ -> false)

type ComplexityCounts =
    { Decisions: int
      Matches: int
      Guards: int
      HasComputationExpr: bool }
    member this.CyclomaticComplexity = 1 + this.Decisions + this.Matches + this.Guards

let private countExprComplexity (rootExpr: SynExpr) =
    let zero = { Decisions = 0; Matches = 0; Guards = 0; HasComputationExpr = false }
    let add a b =
        { Decisions = a.Decisions + b.Decisions
          Matches = a.Matches + b.Matches
          Guards = a.Guards + b.Guards
          HasComputationExpr = a.HasComputationExpr || b.HasComputationExpr }

    let rec walk (expr: SynExpr) =
        match expr with
        | SynExpr.IfThenElse(ifExpr = cond; thenExpr = thenE; elseExpr = elseOpt) ->
            let baseCount = { zero with Decisions = 1 }
            let c1 = walk cond
            let c2 = walk thenE
            let c3 = elseOpt |> Option.map walk |> Option.defaultValue zero
            add baseCount (add c1 (add c2 c3))
        | SynExpr.Match(expr = scrutinee; clauses = clauses)
        | SynExpr.MatchBang(expr = scrutinee; clauses = clauses) ->
            let hasCatchAll = clauses |> List.exists isUnconditionalWildcard
            let nonCatchAll = clauses |> List.filter (not << isUnconditionalWildcard) |> List.length
            let branchCount = if hasCatchAll then nonCatchAll else max 0 (clauses.Length - 1)
            let guardCount = clauses |> List.filter (fun (SynMatchClause(whenExpr = w)) -> w.IsSome) |> List.length
            let clauseBodies =
                clauses
                |> List.fold (fun acc (SynMatchClause(whenExpr = w; resultExpr = r)) ->
                    let wc = w |> Option.map walk |> Option.defaultValue zero
                    add acc (add wc (walk r))) zero
            add { zero with Matches = branchCount; Guards = guardCount } (add (walk scrutinee) clauseBodies)
        | SynExpr.MatchLambda(matchClauses = clauses) ->
            let hasCatchAll = clauses |> List.exists isUnconditionalWildcard
            let nonCatchAll = clauses |> List.filter (not << isUnconditionalWildcard) |> List.length
            let branchCount = if hasCatchAll then nonCatchAll else max 0 (clauses.Length - 1)
            let guardCount = clauses |> List.filter (fun (SynMatchClause(whenExpr = w)) -> w.IsSome) |> List.length
            let clauseBodies =
                clauses
                |> List.fold (fun acc (SynMatchClause(whenExpr = w; resultExpr = r)) ->
                    let wc = w |> Option.map walk |> Option.defaultValue zero
                    add acc (add wc (walk r))) zero
            add { zero with Matches = branchCount; Guards = guardCount } clauseBodies
        | SynExpr.TryWith(tryExpr = tExpr; withCases = cases) ->
            let body = cases |> List.fold (fun acc (SynMatchClause(whenExpr = w; resultExpr = r)) ->
                add acc (add (w |> Option.map walk |> Option.defaultValue zero) (walk r))) (walk tExpr)
            add { zero with Matches = cases.Length } body
        | SynExpr.While(whileExpr = cond; doExpr = body) ->
            add { zero with Decisions = 1 } (add (walk cond) (walk body))
        | SynExpr.For(identBody = fromE; toBody = toE; doBody = doE) ->
            add { zero with Decisions = 1 } (add (walk fromE) (add (walk toE) (walk doE)))
        | SynExpr.ForEach(enumExpr = enumE; bodyExpr = bodyE) ->
            add { zero with Decisions = 1 } (add (walk enumE) (walk bodyE))
        | SynExpr.ComputationExpr(expr = inner) ->
            add { zero with HasComputationExpr = true } (walk inner)
        | SynExpr.App(funcExpr = SynExpr.App(funcExpr = opExpr; argExpr = left); argExpr = right) ->
            let opGuard =
                match opExpr with
                | SynExpr.Ident id when id.idText = "op_BooleanAnd" || id.idText = "op_BooleanOr" -> 1
                | SynExpr.LongIdent(longDotId = SynLongIdent(id = lid)) when
                    (lid |> List.exists (fun i -> i.idText = "op_BooleanAnd" || i.idText = "op_BooleanOr")) -> 1
                | _ -> 0
            add { zero with Guards = opGuard } (add (walk opExpr) (add (walk left) (walk right)))
        | SynExpr.App(funcExpr = f; argExpr = a) -> add (walk f) (walk a)
        | SynExpr.Paren(expr = inner)
        | SynExpr.Typed(expr = inner)
        | SynExpr.Upcast(expr = inner)
        | SynExpr.Downcast(expr = inner)
        | SynExpr.InferredUpcast(expr = inner)
        | SynExpr.InferredDowncast(expr = inner)
        | SynExpr.Do(expr = inner)
        | SynExpr.DoBang(expr = inner)
        | SynExpr.YieldOrReturn(expr = inner)
        | SynExpr.YieldOrReturnFrom(expr = inner)
        | SynExpr.Lazy(expr = inner)
        | SynExpr.Assert(expr = inner) -> walk inner
        | SynExpr.Sequential(expr1 = e1; expr2 = e2) -> add (walk e1) (walk e2)
        | SynExpr.Tuple(exprs = es)
        | SynExpr.ArrayOrList(exprs = es) -> es |> List.fold (fun acc e -> add acc (walk e)) zero
        | SynExpr.Record(recordFields = fields; copyInfo = copyOpt) ->
            let c0 = copyOpt |> Option.map (fst >> walk) |> Option.defaultValue zero
            fields |> List.fold (fun acc item ->
                match item with
                | SynExprRecordFieldOrSpread.Field(field = SynExprRecordField(expr = eOpt)) ->
                    add acc (eOpt |> Option.map walk |> Option.defaultValue zero)
                | _ -> acc) c0
        | SynExpr.AnonRecd(copyInfo = copyOpt) ->
            copyOpt |> Option.map (fst >> walk) |> Option.defaultValue zero
        | SynExpr.LetOrUse(letOrUse) ->
            let bCounts = letOrUse.Bindings |> List.fold (fun acc (SynBinding(expr = be)) -> add acc (walk be)) zero
            add bCounts (walk letOrUse.Body)
        | SynExpr.Lambda(body = body) -> walk body
        | SynExpr.DotGet(expr = inner) -> walk inner
        | SynExpr.DotIndexedGet(objectExpr = objE; indexArgs = idxE) -> add (walk objE) (walk idxE)
        | SynExpr.TryFinally(tryExpr = tE; finallyExpr = fE) -> add (walk tE) (walk fE)
        | _ -> zero

    walk rootExpr

let private normalizeExprTokens (initialParams: string list) (rootExpr: SynExpr) : string array =
    let initialEnv =
        initialParams
        |> List.distinct
        |> List.mapi (fun idx name -> name, sprintf "$p%d" idx)
        |> Map.ofList
    let mutable nextLocal = 0
    let bindNames (env: Map<string, string>) (names: string list) =
        names
        |> List.fold (fun acc n ->
            if String.IsNullOrWhiteSpace n || n = "_" || Map.containsKey n acc then acc
            else
                let token = sprintf "$l%d" nextLocal
                nextLocal <- nextLocal + 1
                Map.add n token acc) env

    let rec normConst (c: SynConst) =
        match c with
        | SynConst.Bool b -> sprintf "bool:%b" b
        | SynConst.Int32 i -> sprintf "int:%d" i
        | SynConst.Int64 i -> sprintf "int64:%d" i
        | SynConst.Decimal d -> sprintf "dec:%s" (d.ToString("G29", CultureInfo.InvariantCulture))
        | SynConst.Double f -> sprintf "float:%s" (f.ToString("R", CultureInfo.InvariantCulture))
        | SynConst.String(text = s) -> sprintf "str:%s" s
        | SynConst.Char ch -> sprintf "char:%c" ch
        | SynConst.Unit -> "unit"
        | SynConst.Measure(constant = inner) -> normConst inner
        | other -> sprintf "const:%A" other

    let rec normPat (env: Map<string, string>) (pat: SynPat) : Map<string, string> * string list =
        match pat with
        | SynPat.Wild _ -> env, [ "PAT_WILD" ]
        | SynPat.Const(constant = c) -> env, [ "PAT_CONST"; normConst c ]
        | SynPat.Named(ident = SynIdent(id, _)) ->
            let env2 = bindNames env [ id.idText ]
            env2, [ Map.tryFind id.idText env2 |> Option.defaultValue id.idText ]
        | SynPat.Typed(pat = inner)
        | SynPat.Paren(pat = inner) -> normPat env inner
        | SynPat.Tuple(elementPats = pats) ->
            let envEnd, toks =
                pats |> List.fold (fun (e, acc) p ->
                    let e2, t = normPat e p
                    e2, acc @ t) (env, [ "PAT_TUPLE(" ])
            envEnd, toks @ [ ")" ]
        | SynPat.LongIdent(longDotId = SynLongIdent(id = lid); argPats = argPats) ->
            let caseName = lid |> List.map (fun i -> i.idText) |> String.concat "."
            let pats =
                match argPats with
                | SynArgPats.Pats ps -> ps
                | SynArgPats.NamePatPairs(pats = pairs) -> pairs |> List.map (fun f -> f.Pattern)
            let envEnd, toks =
                pats |> List.fold (fun (e, acc) p ->
                    let e2, t = normPat e p
                    e2, acc @ t) (env, [ "CASE:" + caseName ])
            envEnd, toks
        | _ -> env, [ "PAT_OTHER" ]

    let rec walk (env: Map<string, string>) (expr: SynExpr) : string list =
        match expr with
        | SynExpr.Paren(expr = inner) -> walk env inner
        | SynExpr.Const(constant = c) -> [ normConst c ]
        | SynExpr.Ident id ->
            [ Map.tryFind id.idText env |> Option.defaultValue ("ID:" + id.idText) ]
        | SynExpr.LongIdent(longDotId = SynLongIdent(id = lid)) ->
            match lid with
            | [ single ] when Map.containsKey single.idText env -> [ env[single.idText] ]
            | _ -> [ "LID:" + (lid |> List.map (fun i -> i.idText) |> String.concat ".") ]
        | SynExpr.DotGet(expr = target; longDotId = SynLongIdent(id = lid)) ->
            walk env target @ [ "DOT:" + (lid |> List.map (fun i -> i.idText) |> String.concat ".") ]
        | SynExpr.App(funcExpr = f; argExpr = a) ->
            [ "APP(" ] @ walk env f @ walk env a @ [ ")" ]
        | SynExpr.IfThenElse(ifExpr = c; thenExpr = t; elseExpr = eOpt) ->
            [ "IF" ] @ walk env c @ [ "THEN" ] @ walk env t @
            (match eOpt with Some e -> [ "ELSE" ] @ walk env e | None -> [])
        | SynExpr.Match(expr = scrut; clauses = clauses) ->
            let clauseToks =
                clauses |> List.collect (fun (SynMatchClause(pat = p; whenExpr = w; resultExpr = r)) ->
                    let env2, pt = normPat env p
                    let wt = match w with Some we -> [ "WHEN" ] @ walk env2 we | None -> []
                    [ "BAR" ] @ pt @ wt @ [ "->" ] @ walk env2 r)
            [ "MATCH" ] @ walk env scrut @ clauseToks @ [ "ENDMATCH" ]
        | SynExpr.LetOrUse(letOrUse) ->
            let envAfter, bToks =
                letOrUse.Bindings |> List.fold (fun (e, acc) (SynBinding(valData = vd; headPat = hp; expr = be)) ->
                    let bName, _, _, bParams = headBindingNameAndParams hp vd
                    let innerEnv = bindNames e bParams
                    let rhs = walk innerEnv be
                    let outerEnv = bindNames e [ bName ]
                    outerEnv, acc @ [ "LET"; outerEnv |> Map.tryFind bName |> Option.defaultValue bName; "=" ] @ rhs) (env, [])
            bToks @ [ "IN" ] @ walk envAfter letOrUse.Body
        | SynExpr.Sequential(expr1 = e1; expr2 = e2) ->
            walk env e1 @ [ ";" ] @ walk env e2
        | SynExpr.Tuple(exprs = es) ->
            [ "TUPLE(" ] @ (es |> List.collect (walk env)) @ [ ")" ]
        | SynExpr.ArrayOrList(exprs = es) ->
            [ "LIST(" ] @ (es |> List.collect (walk env)) @ [ ")" ]
        | SynExpr.Record(recordFields = fields; copyInfo = copyOpt) ->
            let cp = copyOpt |> Option.map (fun (ce, _) -> [ "WITH" ] @ walk env ce) |> Option.defaultValue []
            let fs =
                fields |> List.collect (function
                    | SynExprRecordFieldOrSpread.Field(field = SynExprRecordField(fieldName = (SynLongIdent(id = lid), _); expr = eOpt)) ->
                        let fn = lid |> List.map (fun i -> i.idText) |> String.concat "."
                        [ "FIELD:" + fn ] @ (eOpt |> Option.map (walk env) |> Option.defaultValue [])
                    | _ -> [ "SPREAD" ])
            [ "REC{" ] @ cp @ fs @ [ "}" ]
        | SynExpr.Lambda(args = SynSimplePats.SimplePats(pats = spats); body = body) ->
            let pNames =
                spats |> List.choose (function
                    | SynSimplePat.Id(ident = id) -> Some id.idText
                    | SynSimplePat.Typed(pat = SynSimplePat.Id(ident = id)) -> Some id.idText
                    | _ -> None)
            let env2 = bindNames env pNames
            [ "FUN" ] @ walk env2 body
        | SynExpr.Typed(expr = inner) -> walk env inner
        | _ -> [ sprintf "EXPR:%s" (expr.GetType().Name) ]

    walk initialEnv rootExpr |> List.toArray

let private lcsLength (a: string array) (b: string array) =
    let mutable prev = Array.zeroCreate (b.Length + 1)
    let mutable curr = Array.zeroCreate (b.Length + 1)
    for i = 1 to a.Length do
        Array.Clear(curr, 0, curr.Length)
        for j = 1 to b.Length do
            curr[j] <-
                if a[i - 1] = b[j - 1] then prev[j - 1] + 1
                else max prev[j] curr[j - 1]
        let tmp = prev
        prev <- curr
        curr <- tmp
    prev[b.Length]

type private BindingEntry =
    { ModulePath: string
      Name: string
      IdRange: range
      FullRange: range
      CurriedArity: int
      ParamNames: string list
      Body: SynExpr }

let rec private collectModuleBindings (prefix: string) (decls: SynModuleDecl list) : BindingEntry list =
    decls
    |> List.collect (function
        | SynModuleDecl.Let(bindings = bindings) ->
            bindings |> List.map (fun (SynBinding(valData = vd; headPat = hp; expr = body; range = fullRange)) ->
                let name, idRange, arity, pNames = headBindingNameAndParams hp vd
                // FCS binding range stops at head pattern unless combined with body.Range!
                let combinedRange = Range.unionRanges fullRange body.Range
                { ModulePath = prefix
                  Name = name
                  IdRange = idRange
                  FullRange = combinedRange
                  CurriedArity = arity
                  ParamNames = pNames
                  Body = body })
        | SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = lid); decls = subDecls) ->
            let subName = lid |> List.map (fun i -> i.idText) |> String.concat "."
            let nextPrefix = if String.IsNullOrEmpty prefix then subName else prefix + "." + subName
            collectModuleBindings nextPrefix subDecls
        | _ -> [])

let private stringSha256 (text: string) =
    use hasher = System.Security.Cryptography.SHA256.Create()
    hasher.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))
    |> Convert.ToHexString
    |> fun s -> s.ToLowerInvariant()

let analyzeProject
    (workspaceRoot: string)
    (projectRelPath: string)
    (coberturaPathOpt: string option)
    (extraRefDlls: string list) =

    let workspaceRoot = Path.GetFullPath(workspaceRoot)
    let fullProj = Path.GetFullPath(Path.Combine(workspaceRoot, projectRelPath))
    let projDir = Path.GetDirectoryName(fullProj)
    let projDoc = XDocument.Load(fullProj)

    let compileItems =
        [ for el in projDoc.Descendants(XName.Get "Compile") do
              let inc = el.Attribute(XName.Get "Include")
              if not (isNull inc) then
                  yield Path.GetFullPath(Path.Combine(projDir, inc.Value.Replace('\\', '/'))) ]

    let allDiskFs =
        Directory.EnumerateFiles(projDir, "*.fs", SearchOption.AllDirectories)
        |> Seq.sort
        |> Seq.toList

    let excludedGenerated =
        allDiskFs
        |> List.map (relativeFrom workspaceRoot)
        |> List.filter isGeneratedSource

    let ownedFiles =
        compileItems
        |> List.filter (fun p -> File.Exists p && not (isGeneratedSource (relativeFrom workspaceRoot p)))

    let extraRefs =
        extraRefDlls
        |> List.filter File.Exists
        |> List.map (fun p -> "-r:" + Path.GetFullPath(p))
        |> List.toArray

    let otherOpts =
        Array.concat
            [ [| "--noframework"
                 "--targetprofile:netcore"
                 "--warn:3" |]
              platformRefs.Value
              extraRefs
              ownedFiles |> List.toArray ]

    let projOptions : FSharpProjectOptions =
        { ProjectFileName = fullProj
          ProjectId = None
          SourceFiles = ownedFiles |> List.toArray
          OtherOptions = otherOpts
          ReferencedProjects = [||]
          IsIncompleteTypeCheckEnvironment = false
          UseScriptResolutionRules = false
          LoadTime = DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
          UnresolvedReferences = None
          OriginalLoadReferences = []
          Stamp = None }

    let coberturaMap =
        match coberturaPathOpt with
        | Some p when File.Exists p -> Some(loadCobertura p workspaceRoot)
        | _ -> None

    let symbolRows = ResizeArray<obj>()
    let observations = ResizeArray<SymbolReviewObservation>()
    let diagRows = ResizeArray<obj>()
    let cloneEntries = ResizeArray<{| Project: string; File: string; Symbol: string; StartLine: int; EndLine: int; Tokens: string array; Sha256: string |}>()

    for file in ownedFiles do
        let relFile = relativeFrom workspaceRoot file
        let sourceText = SourceText.ofString (File.ReadAllText(file))
        let parseRes, checkAns =
            checker.Value.ParseAndCheckFileInProject(file, 1, sourceText, projOptions)
            |> Async.RunSynchronously

        let checkOpt =
            match checkAns with
            | FSharpCheckFileAnswer.Succeeded res -> Some res
            | FSharpCheckFileAnswer.Aborted -> None

        let allDiags =
            Array.append parseRes.Diagnostics (checkOpt |> Option.map (fun c -> c.Diagnostics) |> Option.defaultValue [||])
        for d in allDiags do
            if d.Severity = FSharpDiagnosticSeverity.Error || d.ErrorNumber = 25 then
                diagRows.Add(
                    box {| file = relFile
                           code = sprintf "FS%04d" d.ErrorNumber
                           severity = string d.Severity
                           startLine = d.StartLine
                           message = d.Message |})

        let bindings =
            match parseRes.ParseTree with
            | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
                modules
                |> List.collect (fun (SynModuleOrNamespace(longId = lid; decls = decls)) ->
                    let ns = lid |> List.map (fun i -> i.idText) |> String.concat "."
                    collectModuleBindings ns decls)
            | _ -> []

        for b in bindings do
            let lineText =
                let lineIdx = b.IdRange.StartLine - 1
                if lineIdx >= 0 && lineIdx < sourceText.GetLineCount() then sourceText.GetLineString(lineIdx) else ""

            let resolvedSymbol, compilerGenerated =
                match checkOpt with
                | Some chk ->
                    match chk.GetSymbolUseAtLocation(b.IdRange.StartLine, b.IdRange.EndColumn, lineText, [ b.Name ]) with
                    | Some symUse ->
                        match symUse.Symbol with
                        | :? FSharpMemberOrFunctionOrValue as mfv ->
                            let full = try mfv.FullName with _ -> b.ModulePath + "." + b.Name
                            let gen = try mfv.IsCompilerGenerated with _ -> false
                            full, gen
                        | sym -> sym.FullName, false
                    | None -> b.ModulePath + "." + b.Name, false
                | None -> b.ModulePath + "." + b.Name, false

            let ccCounts = countExprComplexity b.Body
            let startLine = b.FullRange.StartLine
            let endLine = b.FullRange.EndLine

            let siblingSameLine =
                bindings
                |> List.exists (fun other ->
                    not (Object.ReferenceEquals(other, b))
                    && other.FullRange.StartLine <= endLine
                    && other.FullRange.EndLine >= startLine)

            let covJoin =
                if compilerGenerated then
                    Unknown "compiler-generated-symbol"
                elif siblingSameLine then
                    Unknown "ambiguous-overlapping-binding-line"
                elif ccCounts.HasComputationExpr then
                    Unknown "computation-expression-state-machine-lowering"
                else
                    match coberturaMap with
                    | None -> Unknown "no-cobertura-report-supplied"
                    | Some cmap ->
                        match Map.tryFind relFile cmap with
                        | None -> Unknown "no-instrumented-sequence-points"
                        | Some fileLines ->
                            let inSpan = fileLines |> List.filter (fun l -> l.Line >= startLine && l.Line <= endLine)
                            if List.isEmpty inSpan then
                                Unknown "no-instrumented-sequence-points"
                            else
                                let grouped =
                                    inSpan
                                    |> List.groupBy (fun l -> l.Line)
                                    |> List.map (fun (_, rows) ->
                                        let hits = rows |> List.map (fun r -> r.Hits) |> List.max
                                        let bCov = rows |> List.map (fun r -> r.BranchesCovered) |> List.max
                                        let bVal = rows |> List.map (fun r -> r.BranchesValid) |> List.max
                                        hits, bCov, bVal)
                                let linesVal = grouped.Length
                                let linesCov = grouped |> List.filter (fun (h, _, _) -> h > 0) |> List.length
                                let brVal = grouped |> List.sumBy (fun (_, _, v) -> v)
                                let brCov = grouped |> List.sumBy (fun (_, c, _) -> c)
                                if brVal > 0 then
                                    Reconciled({ Covered = linesCov; Valid = linesVal }, { Covered = brCov; Valid = brVal })
                                else
                                    ZeroBranches { Covered = linesCov; Valid = linesVal }

            let crap = computeCrap ccCounts.CyclomaticComplexity covJoin
            observations.Add(
                { Path = relFile; Symbol = resolvedSymbol; Line = startLine; Column = b.FullRange.StartColumn + 1
                  CyclomaticComplexity = ccCounts.CyclomaticComplexity; Coverage = covJoin; Crap = crap })

            let covObj =
                match covJoin with
                | Reconciled(ln, br) ->
                    box {| status = "reconciled"
                           linesCovered = ln.Covered
                           linesValid = ln.Valid
                           linePercent = ln.Percent
                           branchesCovered = br.Covered
                           branchesValid = br.Valid
                           branchPercent = br.Percent |}
                | ZeroBranches ln ->
                    box {| status = "zero-branches"
                           linesCovered = ln.Covered
                           linesValid = ln.Valid
                           linePercent = ln.Percent
                           branchesCovered = 0
                           branchesValid = 0 |}
                | Unknown reason ->
                    box {| status = "unknown"
                           reason = reason |}

            let crapObj =
                match crap with
                | Measured(score, basis) -> box {| status = "measured"; score = score; basis = basis |}
                | Unavailable reason -> box {| status = "unavailable"; reason = reason |}

            symbolRows.Add(
                box {| project = relativeFrom workspaceRoot fullProj
                       targetFramework = "net11.0"
                       symbol = resolvedSymbol
                       curriedArity = b.CurriedArity
                       file = relFile
                       startLine = startLine
                       endLine = endLine
                       startColumn = b.FullRange.StartColumn + 1
                       endColumn = b.FullRange.EndColumn + 1
                       complexity =
                           {| spec = complexitySpecVersion
                              cyclomaticComplexity = ccCounts.CyclomaticComplexity
                              decisions = ccCounts.Decisions
                              matches = ccCounts.Matches
                              guards = ccCounts.Guards |}
                       coverage = covObj
                       crap = crapObj |})

            let normTokens = normalizeExprTokens b.ParamNames b.Body
            if normTokens.Length >= 6 then
                cloneEntries.Add(
                    {| Project = relativeFrom workspaceRoot fullProj
                       File = relFile
                       Symbol = resolvedSymbol
                       StartLine = startLine
                       EndLine = endLine
                       Tokens = normTokens
                       Sha256 = stringSha256 (String.concat " " normTokens) |})

    let entries = cloneEntries.ToArray()
    let rawClones = ResizeArray<{| IsExact: bool; Similarity: decimal; LeftFile: string; LeftLine: int; Payload: obj |}>()
    for i = 0 to entries.Length - 1 do
        for j = i + 1 to entries.Length - 1 do
            let l = entries[i]
            let r = entries[j]
            if l.Sha256 = r.Sha256 && l.Tokens = r.Tokens then
                let payload =
                    box {| algorithm = cloneSpecVersion
                           kind = "ExactNormalized"
                           similarity = 1.00m
                           normalizedSha256 = l.Sha256
                           left = {| project = l.Project; file = l.File; symbol = l.Symbol; startLine = l.StartLine; endLine = l.EndLine |}
                           right = {| project = r.Project; file = r.File; symbol = r.Symbol; startLine = r.StartLine; endLine = r.EndLine |}
                           distinguishingTokens = ([||] : string array) |}
                rawClones.Add({| IsExact = true; Similarity = 1.00m; LeftFile = l.File; LeftLine = l.StartLine; Payload = payload |})
            else
                let minLen = min l.Tokens.Length r.Tokens.Length
                let maxLen = max l.Tokens.Length r.Tokens.Length
                if float minLen / float maxLen >= 0.75 then
                    let lcs = lcsLength l.Tokens r.Tokens
                    let sim = Math.Round((2m * decimal lcs) / decimal (l.Tokens.Length + r.Tokens.Length), 4, MidpointRounding.AwayFromZero)
                    let diffs =
                        [| for idx = 0 to minLen - 1 do
                               if l.Tokens[idx] <> r.Tokens[idx] then
                                   yield sprintf "token[%d]: '%s' <> '%s'" idx l.Tokens[idx] r.Tokens[idx] |]
                        |> Array.truncate 8
                    if sim >= 0.78m && diffs.Length > 0 then
                        let payload =
                            box {| algorithm = cloneSpecVersion
                                   kind = "StructuralNearMiss"
                                   similarity = sim
                                   normalizedSha256 = l.Sha256
                                   left = {| project = l.Project; file = l.File; symbol = l.Symbol; startLine = l.StartLine; endLine = l.EndLine |}
                                   right = {| project = r.Project; file = r.File; symbol = r.Symbol; startLine = r.StartLine; endLine = r.EndLine |}
                                   distinguishingTokens = diffs |}
                        rawClones.Add({| IsExact = false; Similarity = sim; LeftFile = l.File; LeftLine = l.StartLine; Payload = payload |})

    let sortedClones =
        rawClones.ToArray()
        |> Array.sortBy (fun c -> (if c.IsExact then 0 else 1), -c.Similarity, c.LeftFile, c.LeftLine)

    {| schema = "assay-fsharp-metrics-and-clones/1.0"
       project = relativeFrom workspaceRoot fullProj
       targetFramework = "net11.0"
       fcsVersion = typeof<FSharpChecker>.Assembly.GetName().Version.ToString()
       complexitySpec = complexitySpecVersion
       cloneSpec = cloneSpecVersion
       ownedSources = ownedFiles |> List.map (fun p -> {| path = relativeFrom workspaceRoot p; sha256 = sha256 p |})
       excludedGeneratedSources = excludedGenerated
       coberturaSha256 =
           (match coberturaPathOpt with
            | Some p when File.Exists p -> sha256 p
            | _ -> null)
       compilerDiagnostics = diagRows.ToArray()
       symbols = symbolRows.ToArray()
       fileReview = summarizeFiles observations
       clones =
           {| exactCount = sortedClones |> Array.filter (fun c -> c.IsExact) |> Array.length
              nearMissCount = sortedClones |> Array.filter (fun c -> not c.IsExact) |> Array.length
              candidates = sortedClones |> Array.map (fun c -> c.Payload) |} |}

let findSingleCobertura (directory: string) =
    let files =
        Directory.GetFiles(directory, "*cobertura*.xml", SearchOption.AllDirectories)
        |> Array.filter (fun p -> Path.GetFileName(p) <> "coverage.cobertura.xml")
    if files.Length <> 1 then
        failwithf "Expected exactly one fresh Coverlet Cobertura report in %s, found %d." directory files.Length
    let canonical = Path.Combine(directory, "coverage.cobertura.xml")
    File.Copy(files[0], canonical, true)
    canonical

let private controlSpecimensTemplate =
    "namespace Controls.Domain\nopen System.Runtime.CompilerServices\n\ntype ChoiceKind = Alpha | Beta | Gamma\n\nmodule Specimens =\n    let curriedRule limit factor candidate =\n        if candidate <= 0m || candidate > limit then\n            Error \"rejected\"\n        else\n            Ok (candidate * factor)\n\n    let guardedClassify (kind: ChoiceKind) (amount: decimal) =\n        match kind with\n        | Alpha when amount > 20m -> \"alpha-high\"\n        | Alpha -> \"alpha-normal\"\n        | Beta -> \"beta\"\n        | Gamma -> \"gamma\"\n\n    let incompleteMatchObservation (opt: int option) =\n        match opt with\n        | Some v -> v\n\n    [<MethodImpl(MethodImplOptions.NoInlining)>]\n    let branchProbe takeLeft =\n        let tag = if takeLeft then \"left\" else \"right\"\n        tag\n\n    [<MethodImpl(MethodImplOptions.NoInlining)>]\n    let uncalledZeroControl x =\n        if x = 1 || x = 2 then \"special\" else \"ordinary\"\n\n    [<MethodImpl(MethodImplOptions.NoInlining)>]\n    let linearNoBranch x = (x * 2) + 1\n\n    let sameLineLeft x = if x > 0 then 1 else 0\n    let ceAsyncControl x = async { return x + 1 }\n\n    let duplicateRuleOne limit request =\n        let rounded = System.Decimal.Round(request, 2)\n        if rounded <= 0m || rounded > limit then -1m else limit - rounded\n\n    let duplicateRuleTwo cap amount =\n        let clean = System.Decimal.Round(amount, 2)\n        if clean <= 0m || clean > cap then -1m else cap - clean\n\n    let differentRuleInclusive limit request =\n        let rounded = System.Decimal.Round(request, 2)\n        if rounded <= 0m || rounded >= limit then 0m else limit - rounded\n"

let private controlTestsProjTemplate =
    "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>\n    <OutputType>Exe</OutputType>\n    <GenerateProgramFile>false</GenerateProgramFile>\n    <EnableExpectoTestingPlatformIntegration>true</EnableExpectoTestingPlatformIntegration>\n    <TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>\n    <TestingPlatformCaptureOutput>false</TestingPlatformCaptureOutput>\n  </PropertyGroup>\n  <ItemGroup>\n    <Compile Include=\"Program.fs\" />\n    <None Include=\"coverlet.mtp.appsettings.json\" CopyToOutputDirectory=\"Always\" />\n  </ItemGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"../../src/Controls.Domain/Controls.Domain.fsproj\" />\n    <PackageReference Include=\"Expecto\" Version=\"11.1.0\" />\n    <PackageReference Include=\"YoloDev.Expecto.TestSdk\" Version=\"0.16.0\" />\n    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.10.0\" />\n    <PackageReference Include=\"Microsoft.Testing.Extensions.TrxReport\" Version=\"2.3.0\" />\n    <PackageReference Include=\"coverlet.MTP\" Version=\"10.1.0\" />\n  </ItemGroup>\n</Project>\n"

let private controlCoverletConfigTemplate =
    "{\n  \"Coverlet\": {\n    \"Include\": \"[Controls.Domain]*\",\n    \"Exclude\": \"\",\n    \"ExcludeByAttribute\": \"\",\n    \"Format\": \"cobertura\",\n    \"UseSourceLink\": false,\n    \"IncludeTestAssembly\": false,\n    \"SkipAutoProps\": false,\n    \"DisableManagedInstrumentationRestore\": false\n  }\n}\n"

let private controlTestsProgramTemplate =
    "module Controls.Tests.Program\nopen Expecto\nopen Controls.Domain\n\n[<Tests>]\nlet tests =\n    testList \"Controls\" [\n        testCase \"partial-left-selection\" (fun () ->\n            Expect.equal (Specimens.curriedRule 20m 2m 5m) (Ok 10m) \"curried ok\"\n            Expect.equal (Specimens.curriedRule 20m 2m 25m) (Error \"rejected\") \"curried err\"\n            Expect.equal (Specimens.guardedClassify Alpha 30m) \"alpha-high\" \"guarded\"\n            Expect.equal (Specimens.guardedClassify Beta 5m) \"beta\" \"beta\"\n            Expect.equal (Specimens.incompleteMatchObservation (Some 4)) 4 \"some\"\n            Expect.equal (Specimens.branchProbe true) \"left\" \"left branch\"\n            Expect.equal (Specimens.linearNoBranch 3) 7 \"linear\"\n            Expect.equal (Specimens.duplicateRuleOne 20m 5m) 15m \"dup1\"\n            Expect.equal (Specimens.duplicateRuleTwo 20m 5m) 15m \"dup2\"\n            Expect.equal (Specimens.differentRuleInclusive 20m 5m) 15m \"diff\")\n        testCase \"right-branch-selection\" (fun () ->\n            Expect.equal (Specimens.branchProbe false) \"right\" \"right branch\")\n    ]\n"

let qualifyControls (ctx: Context) (outputDir: string) =
    Directory.CreateDirectory(outputDir) |> ignore
    let root = ctx.Directory
    let work = Path.Combine(Path.GetTempPath(), "fs-fcs-controls-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(work) |> ignore
    try
        for name in [ "global.json"; "Directory.Build.props"; "NuGet.Config" ] do
            File.Copy(Path.Combine(root, name), Path.Combine(work, name))
        let domDir = Path.Combine(work, "src/Controls.Domain")
        let tstDir = Path.Combine(work, "tests/Controls.Tests")
        Directory.CreateDirectory(domDir) |> ignore
        Directory.CreateDirectory(tstDir) |> ignore

        File.WriteAllText(
            Path.Combine(work, "Directory.Build.props"),
            "<Project><PropertyGroup><LangVersion>11.0</LangVersion><FSharpCoreImplicitPackageVersion>11.0.101</FSharpCoreImplicitPackageVersion><Deterministic>true</Deterministic></PropertyGroup></Project>\n")

        File.WriteAllText(
            Path.Combine(domDir, "Controls.Domain.fsproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"Specimens.fs\" /></ItemGroup></Project>\n")

        File.WriteAllText(Path.Combine(domDir, "Specimens.fs"), controlSpecimensTemplate)
        File.AppendAllText(Path.Combine(domDir, "Specimens.fs"), "\nmodule AmbiguousLine = let leftFn a = if a > 0 then 1 else 0 in ()\n")

        Directory.CreateDirectory(Path.Combine(domDir, "obj")) |> ignore
        File.WriteAllText(
            Path.Combine(domDir, "obj/GeneratedClone.g.fs"),
            "namespace Controls.Domain\nmodule GeneratedClone =\n    let copy limit request =\n        let rounded = System.Decimal.Round(request, 2)\n        if rounded <= 0m || rounded > limit then -1m else limit - rounded\n")

        File.WriteAllText(Path.Combine(tstDir, "Controls.Tests.fsproj"), controlTestsProjTemplate)
        File.WriteAllText(Path.Combine(tstDir, "coverlet.mtp.appsettings.json"), controlCoverletConfigTemplate)
        File.WriteAllText(Path.Combine(tstDir, "Program.fs"), controlTestsProgramTemplate)

        let workCtx = { ctx with Directory = work }
        runOk workCtx (Path.Combine(outputDir, "controls-restore.log")) [ "dotnet"; "restore"; "tests/Controls.Tests/Controls.Tests.fsproj" ]
        runOk workCtx (Path.Combine(outputDir, "controls-build.log")) [ "dotnet"; "build"; "tests/Controls.Tests/Controls.Tests.fsproj"; "--no-restore"; "-c"; "Release" ]

        let partialDir = Path.Combine(outputDir, "partial")
        Directory.CreateDirectory(partialDir) |> ignore
        runOk workCtx (Path.Combine(outputDir, "partial.log"))
            ([ "dotnet"; "run"; "--project"; "tests/Controls.Tests/Controls.Tests.fsproj"; "--no-build"; "-c"; "Release" ]
             @ reportArgs "tests.trx" partialDir
             @ [ "--filter"; "FullyQualifiedName~partial-left-selection"; "--coverlet"; "--coverlet-output-format"; "cobertura" ])
        let partialCob = findSingleCobertura partialDir

        let fullDir = Path.Combine(outputDir, "full")
        Directory.CreateDirectory(fullDir) |> ignore
        runOk workCtx (Path.Combine(outputDir, "full.log"))
            ([ "dotnet"; "run"; "--project"; "tests/Controls.Tests/Controls.Tests.fsproj"; "--no-build"; "-c"; "Release" ]
             @ reportArgs "tests.trx" fullDir
             @ [ "--coverlet"; "--coverlet-output-format"; "cobertura" ])
        let fullCob = findSingleCobertura fullDir

        let partialReport = analyzeProject work "src/Controls.Domain/Controls.Domain.fsproj" (Some partialCob) []
        let fullReport = analyzeProject work "src/Controls.Domain/Controls.Domain.fsproj" (Some fullCob) []
        let partialPath = Path.Combine(outputDir, "partial-metrics.json")
        let fullPath = Path.Combine(outputDir, "full-metrics.json")
        writeJson partialPath partialReport
        writeJson fullPath fullReport

        let pJson = readJson partialPath
        let fJson = readJson fullPath
        let pSyms = property "symbols" pJson |> elements
        let fSyms = property "symbols" fJson |> elements
        let findSym (name: string) (arr: System.Text.Json.JsonElement array) =
            arr |> Array.find (fun s -> (stringProperty "symbol" s).Contains(name, StringComparison.Ordinal))

        // 1. Collector branch qualification: branchProbe goes from 1/2 to 2/2
        let pBranch = findSym "branchProbe" pSyms |> property "coverage"
        let fBranch = findSym "branchProbe" fSyms |> property "coverage"
        if intProperty "branchesCovered" pBranch <> 1 || intProperty "branchesValid" pBranch <> 2
           || intProperty "branchesCovered" fBranch <> 2 || intProperty "branchesValid" fBranch <> 2 then
            invalidOp "F# Coverlet collector branch qualification failed on branchProbe."

        let reviewWarnings json =
            let review = property "fileReview" json
            if stringProperty "authority" review <> "advisory" then
                invalidOp "F# file review must be advisory."
            property "files" review |> elements |> Array.collect (property "warnings" >> elements)
        let partialWarnings = reviewWarnings pJson
        let fullWarnings = reviewWarnings fJson
        let hasWarning (symbol: string) warnings =
            warnings |> Array.exists (fun warning -> (stringProperty "symbol" warning).Contains(symbol, StringComparison.Ordinal))
        if not (hasWarning "branchProbe" partialWarnings)
           || hasWarning "branchProbe" fullWarnings
           || hasWarning "linearNoBranch" partialWarnings
           || hasWarning "ceAsyncControl" partialWarnings then
            invalidOp "F# file review must warn on observed gaps and preserve unknown and zero-branch observations."

        // 2. Curried function arity & guarded match + FS0025 incomplete-pattern diagnostic preserved
        let curried = findSym "curriedRule" pSyms
        let guarded = findSym "guardedClassify" pSyms
        let hasFs0025 =
            property "compilerDiagnostics" pJson |> elements
            |> Array.exists (fun d -> stringProperty "code" d = "FS0025")
        if intProperty "curriedArity" curried <> 3
           || (property "complexity" guarded |> intProperty "guards") < 1
           || not hasFs0025 then
            invalidOp "F# curried arity, guarded match, or FS0025 diagnostic check failed."

        // 3. Measured 0% control & Unknown CE control & Zero-branch control
        let zeroCtrl = findSym "uncalledZeroControl" pSyms
        let unkCtrl = findSym "ceAsyncControl" pSyms
        let linCtrl = findSym "linearNoBranch" pSyms
        if stringProperty "status" (property "coverage" zeroCtrl) <> "reconciled"
           || intProperty "branchesCovered" (property "coverage" zeroCtrl) <> 0
           || intProperty "branchesValid" (property "coverage" zeroCtrl) <= 0
           || stringProperty "status" (property "crap" zeroCtrl) <> "measured" then
            invalidOp "F# measured 0% control failed."
        if stringProperty "status" (property "coverage" unkCtrl) <> "unknown"
           || stringProperty "status" (property "crap" unkCtrl) <> "unavailable" then
            invalidOp "F# computation-expression unknown coverage control failed."
        if stringProperty "status" (property "coverage" linCtrl) <> "zero-branches"
           || stringProperty "status" (property "crap" linCtrl) <> "unavailable" then
            invalidOp "F# zero-branch CRAP unavailability control failed."

        // 4. CRAP CC = 4 reference checks (20, 6, 4 at 0%, 50%, 100%)
        let scoreAt cov valid =
            match computeCrap 4 (Reconciled({ Covered = 4; Valid = 4 }, { Covered = cov; Valid = valid })) with
            | Measured(s, _) -> s
            | Unavailable r -> failwithf "Unexpected unavailable CRAP: %s" r
        let c0, c50, c100 = scoreAt 0 4, scoreAt 2 4, scoreAt 4 4
        if c0 <> 20.00m || c50 <> 6.00m || c100 <> 4.00m then
            invalidOp "F# CRAP CC=4 reference formula check failed."

        // 5. Clone controls: ExactNormalized duplicate, StructuralNearMiss (>=), and obj/ generated exclusion
        let clones = property "clones" pJson
        let excluded = property "excludedGeneratedSources" pJson |> elements |> Array.map (fun e -> e.GetString())
        if intProperty "exactCount" clones <> 1
           || intProperty "nearMissCount" clones < 1
           || not (excluded |> Array.exists (fun p -> p.EndsWith("GeneratedClone.g.fs", StringComparison.Ordinal))) then
            invalidOp "F# normalized clone controls or generated-source exclusion failed."

        let summary =
            {| schema = "assay-fsharp-metrics-clones-qualification/1.0"
               status = "Passed"
               fcsVersion = stringProperty "fcsVersion" pJson
               branchCollectorControl = {| partialBranches = "1/2"; fullBranches = "2/2" |}
               fs0025DiagnosticRetained = hasFs0025
               crapReferenceCc4 = {| at0Percent = c0; at50Percent = c50; at100Percent = c100 |}
               measuredZeroSymbol = stringProperty "symbol" zeroCtrl
               unknownSymbol = stringProperty "symbol" unkCtrl
               unknownReason = stringProperty "reason" (property "coverage" unkCtrl)
               zeroBranchSymbol = stringProperty "symbol" linCtrl
               exactCloneCount = intProperty "exactCount" clones
               nearMissCloneCount = intProperty "nearMissCount" clones
               excludedGeneratedCount = excluded.Length |}
        writeJson (Path.Combine(outputDir, "qualification-summary.json")) summary
        summary
    finally
        if Directory.Exists work then Directory.Delete(work, true)
