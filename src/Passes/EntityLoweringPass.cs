using Builder.Declaration;
using Builder.Lowering;
using Builder.Lowering.Passes;
using SyntaxTree;
using TypeModel.Enums;
using TypeModel.Symbols;
using TypeModel.Types;

namespace Mielia.Passes;

/// <summary>
/// Mielia-only lowering: an MI <c>entity</c> is a <c>Roamed[E]</c> biased-refcounted handle, not a
/// bare single-owner entity. This pass runs at the START of Phase 7 (before
/// <c>RoutineReachabilityPass</c>) so that once entity-typed
/// bindings carry a <c>Roamed[E]</c> resolved type, reachability seeds the roam/promote/lock/cycle
/// machinery off the live wrapper type (the existing <c>Roamed</c>-base seeding), and the Phase-8 RC
/// lifecycle passes (retain-on-copy, release-on-scope-exit) apply — with NO codegen-site changes.
///
/// <para>STAGE 1 (this cut): construction + aliasing + scope-exit release. For every MI construction
/// <c>E(...)</c> (a <see cref="CreatorExpression"/> whose resolved type is a bare
/// <see cref="EntityTypeSymbol"/>) the value is rewritten to <c>E(...).roam()</c> and retyped to
/// <c>Roamed[E]</c>; locals bound to such a value (or aliased from one) are tracked so their
/// identifier references retype to <c>Roamed[E]</c>. The entity's own field layout and memberRoutine
/// receivers (<c>me</c>) stay bare <c>E</c> — the controller is peeled by the wrapper forwarder.
/// Lock-wrapped access, promote-at-boundary, and cycle collection ride on later stages.</para>
/// </summary>
internal sealed class EntityLoweringPass
{
    private readonly TypeRegistry _registry;

    // Per-routine scope: local name -> the Roamed[E] type it now carries. Reset per routine body.
    private readonly Dictionary<string, TypeSymbol> _roamedLocals = new();

    // Per-routine scope: names that are BORROWED Roamed handles (`me` + Roamed parameters). Returning
    // one hands a fresh reference to the caller while the borrow itself is NOT released at scope exit
    // (ScopeTeardownLoweringPass skips `me` and MI Roamed params), so the return must RETAIN — otherwise
    // the caller's binding and the original owner both release the same controller (double free). An
    // owned local returned by move is NOT in this set, so it is correctly left alone.
    private readonly HashSet<string> _borrowNames = new();

    // Per-routine scope: the locals a constructor returns by name (`var r = E(...)` ... `return r`).
    private readonly HashSet<string> _returnedCreateLocals = new();

    /// <summary>Records every local a <c>return name</c> statement under <paramref name="node"/> hands back.</summary>
    private void CollectReturnedNames(object node)
    {
        switch (node)
        {
            case ReturnStatement { Value: IdentifierExpression id }:
                _returnedCreateLocals.Add(item: id.Name);
                return;
            case BlockStatement block:
                foreach (Statement s in block.Statements)
                {
                    CollectReturnedNames(node: s);
                }

                return;
            case IfStatement ifs:
                CollectReturnedNames(node: ifs.ThenStatement);
                if (ifs.ElseStatement != null)
                {
                    CollectReturnedNames(node: ifs.ElseStatement);
                }

                return;
            case LoopStatement loop:
                CollectReturnedNames(node: loop.Body);
                return;
            case WhileStatement w:
                CollectReturnedNames(node: w.Body);
                return;
            case DangerStatement d:
                CollectReturnedNames(node: d.Body);
                return;
            case WhenStatement whenStatement:
                foreach (WhenClause clause in whenStatement.Clauses)
                {
                    CollectReturnedNames(node: clause.Body);
                }

                return;
        }
    }

    // True while lowering a `create` constructor body. A constructor returns the BARE entity by
    // convention (the caller roams it — see the class doc's carve-out + stdlib), so its return
    // construction must NOT be roamed here, or the value is roamed twice (once inside `create`, once at
    // the call site) → the outer controller's `data` points at the inner controller → wrong-value read
    // (scalar field) or AccessViolation (pointer field). Reset per routine.
    private bool _inCreateRoutine;

    // True while lowering a routine of the standard library (see LowerDeclarationStatement).
    private bool _inLibraryRoutine;

    public EntityLoweringPass(TypeRegistry registry)
    {
        _registry = registry;
    }

    public void Run(Program program)
    {
        for (int i = 0; i < program.Declarations.Count; i++)
        {
            switch (program.Declarations[index: i])
            {
                case RoutineDeclaration r:
                    program.Declarations[index: i] = LowerRoutine(r: r);
                    break;
                case EntityDeclaration e:
                    LowerMemberList(members: e.Members);
                    break;
                case RecordDeclaration rec:
                    LowerMemberList(members: rec.Members);
                    break;
                case CrashableDeclaration cr:
                    LowerMemberList(members: cr.Members);
                    break;
            }
        }
    }

    /// <summary>
    /// Post-resolve invariant (the "unification tail" guard): after <see cref="Builder.Declaration.TypeResolver"/>
    /// centralized entity→<c>Roamed[E]</c> substitution at every signature slot
    /// (<see cref="Builder.Declaration.TypeResolver.RoamSharedEntitySlot"/>), NO parameter or return in a
    /// MIELIA USER routine may still be a BARE <see cref="EntityTypeSymbol"/> — an entity is always the
    /// <c>Roamed[E]</c> handle. A bare entity here means a resolution site slipped the choke point (the
    /// class of bug the centralization was meant to eliminate), so fail LOUDLY at build time rather than
    /// mis-codegen a raw controller access at runtime.
    /// <para>Carve-outs: the stdlib is borrowed Revare source (bare single-owner entities — correct);
    /// a <c>create</c> constructor legitimately builds and returns the bare entity before any controller
    /// exists (its <c>me</c>/return stay bare per <see cref="SignatureResolver"/>), so its RETURN is
    /// exempt — but its PARAMETERS (passed-in entity values) must still be <c>Roamed</c>.</para>
    /// </summary>
    private void AssertNoBareEntityInSignature(RoutineDeclaration r)
    {
        string? file = r.Location.FileName;
        if (file == null ||
            Builder.Frontends.Languages.OfFile(fileName: file) != Language.Mielia ||
            IsStdlibPath(file: file))
        {
            return;
        }

        foreach (Parameter p in r.Parameters)
        {
            if (p.Type?.ResolvedType is EntityTypeSymbol bareParam)
            {
                throw new InvalidOperationException(
                    message:
                    $"MI representation-unification invariant violated: parameter '{p.Name}' of routine " +
                    $"'{r.Name}' ({file}:{r.Location.Line}) resolved to a BARE entity '{bareParam.Name}' " +
                    "instead of Roamed[E]. An entity slot slipped TypeResolver.RoamSharedEntitySlot.");
            }
        }

        if (r.ResolvedInfo is not { IsCreator: true } &&
            r.ReturnType?.ResolvedType is EntityTypeSymbol bareReturn)
        {
            throw new InvalidOperationException(
                message:
                $"MI representation-unification invariant violated: return type of routine '{r.Name}' " +
                $"({file}:{r.Location.Line}) resolved to a BARE entity '{bareReturn.Name}' instead of " +
                "Roamed[E]. An entity slot slipped TypeResolver.RoamSharedEntitySlot.");
        }
    }

    /// <summary>Whether <paramref name="file"/> is a `.rvr` module of the program (not the standard library's).</summary>
    private bool IsRevareModuleFile(string? file)
    {
        return file != null && Builder.Frontends.Languages.HasSourceExtension(fileName: file) &&
               Builder.Frontends.Languages.OfFile(fileName: file) == Language.Revare && !IsStdlibPath(file: file);
    }

    private bool IsStdlibPath(string file)
    {
        string? root = _registry.StdlibPath;
        return root != null &&
               file.StartsWith(value: root, comparisonType: StringComparison.OrdinalIgnoreCase);
    }

    private void LowerMemberList(List<SyntaxTree.Declaration> members)
    {
        for (int i = 0; i < members.Count; i++)
        {
            if (members[index: i] is RoutineDeclaration mr)
            {
                members[index: i] = LowerRoutine(r: mr);
            }
        }
    }

    internal RoutineDeclaration LowerRoutine(RoutineDeclaration r)
    {
        AssertNoBareEntityInSignature(r: r);
        // A `using` becomes its `enter`/`exit` calls first: its hidden resource local and the name the body sees are
        // then ordinary locals, which this pass turns into shared handles like any other.
        if (r.Body != null)
        {
            r = r with { Body = UsingLoweringPass.LowerBody(body: r.Body, registry: _registry) };
        }

        // A routine of a `.rvr` module the program imports is Revare code: an entity it makes has one original and
        // is handed back as it is (a `List` its `squares` returns), so nothing in it becomes a shared handle.
        if (IsRevareModuleFile(file: r.Location.FileName))
        {
            return r;
        }

        _roamedLocals.Clear();
        _bareEntityCarriers.Clear();
        _bareEntityArms.Clear();
        _borrowNames.Clear();
        _inLibraryRoutine = IsStdlibPath(file: r.Location.FileName);
        _borrowNames.Add(item: "me");
        // A constructor is the `routine T(...) -> T` form (named after the type it builds). It returns
        // the bare entity by convention; the caller roams. (The routine is mangled to `T.create` at
        // codegen, but its declaration name is the type name here.) A member routine that happens to be
        // named after the type it returns (`Iterable[T].List()`) is no constructor.
        _inCreateRoutine = r.ResolvedInfo is { Kind: RoutineKind.Creator, IsRecoveryVariant: false } ||
                           r.ResolvedInfo == null && r.ReturnType is { Name: var rn } && r.Name == rn;
        _returnedCreateLocals.Clear();
        if (_inCreateRoutine && r.Body != null)
        {
            CollectReturnedNames(node: r.Body);
        }
        foreach (Parameter p in r.Parameters.Where(predicate: p =>
                     p.Type?.ResolvedType is RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed }))
        {
            _borrowNames.Add(item: p.Name);
        }

        Statement newBody = LowerStatement(stmt: r.Body);
        return ReferenceEquals(objA: newBody, objB: r.Body)
            ? r
            : r with { Body = newBody };
    }

    /// <summary>
    /// Lowers the body of a recovery variant of a routine written in Mielia: the builder copied it from the base
    /// routine before the base was lowered, so a construction in it still builds a bare entity. A variant is never
    /// a creator, and its parameters that are handles are borrowed as the base's are.
    /// </summary>
    internal Statement LowerVariantBody(Statement body, RoutineInfo routine)
    {
        if (IsRevareModuleFile(file: routine.Location?.FileName))
        {
            return body;
        }

        _roamedLocals.Clear();
        _bareEntityCarriers.Clear();
        _bareEntityArms.Clear();
        _borrowNames.Clear();
        _inLibraryRoutine = routine.Location?.FileName is { } variantFile && IsStdlibPath(file: variantFile);
        _borrowNames.Add(item: "me");
        _inCreateRoutine = false;
        _returnedCreateLocals.Clear();
        foreach (ParamInfo p in routine.Parameters.Where(predicate: p => IsRoamedType(t: p.Type)))
        {
            _borrowNames.Add(item: p.Name);
        }

        return LowerStatement(stmt: body);
    }

    // ---- Statements -----------------------------------------------------------------------------

    private Statement LowerStatement(Statement stmt)
    {
        return stmt switch
        {
            BlockStatement block => LowerBlockStatement(block: block),
            DeclarationStatement
            {
                Declaration: VariableDeclaration { Initializer: not null } vd
            } ds => LowerDeclarationStatement(stmt: stmt, ds: ds, vd: vd),
            AssignmentStatement assign => LowerAssignmentStatement(stmt: stmt, assign: assign),
            ReturnStatement { Value: not null } ret => LowerReturnStatement(stmt: stmt, ret: ret),
            VariantReturnStatement { Value: not null } vr => LowerVariantReturnStatement(stmt: stmt, vr: vr),
            ExpressionStatement
            {
                Expression: BinaryExpression { Operator: BinaryOperator.Assign } bin
            } es => LowerBinaryAssignStatement(stmt: stmt, es: es, bin: bin),
            ExpressionStatement es => LowerExpressionStatement(stmt: stmt, es: es),
            DropStatement dis => LowerDropStatement(stmt: stmt, dis: dis),
            IfStatement ifs => LowerIfStatement(stmt: stmt, ifs: ifs),
            WhileStatement w => LowerWhileStatement(stmt: stmt, w: w),
            LoopStatement loop => LowerLoopStatement(stmt: stmt, loop: loop),
            ForStatement f => LowerForStatement(stmt: stmt, f: f),
            WhenStatement whenStmt => LowerWhenStatement(stmt: stmt, whenStmt: whenStmt),
            UsingStatement u => LowerUsingStatement(stmt: stmt, u: u),
            DangerStatement d => LowerDangerStatement(stmt: stmt, d: d),
            _ => stmt
        };
    }

    private Statement LowerExpressionStatement(Statement stmt, ExpressionStatement es)
    {
        Expression e = LowerExpression(expr: es.Expression);
        return ReferenceEquals(objA: e, objB: es.Expression)
            ? stmt
            : es with { Expression = e };
    }

    private Statement LowerDropStatement(Statement stmt, DropStatement dis)
    {
        Expression e = LowerExpression(expr: dis.Expression);
        return ReferenceEquals(objA: e, objB: dis.Expression)
            ? stmt
            : dis with { Expression = e };
    }

    private Statement LowerWhileStatement(Statement stmt, WhileStatement w)
    {
        Expression c = LowerExpression(expr: w.Condition);
        Statement b = LowerStatement(stmt: w.Body);
        return !ReferenceEquals(objA: c, objB: w.Condition) ||
               !ReferenceEquals(objA: b, objB: w.Body)
            ? w with { Condition = c, Body = b }
            : stmt;
    }

    private Statement LowerLoopStatement(Statement stmt, LoopStatement loop)
    {
        Statement b = LowerStatement(stmt: loop.Body);
        return ReferenceEquals(objA: b, objB: loop.Body)
            ? stmt
            : loop with { Body = b };
    }

    private Statement LowerForStatement(Statement stmt, ForStatement f)
    {
        Statement b = LowerStatement(stmt: f.Body);
        return ReferenceEquals(objA: b, objB: f.Body)
            ? stmt
            : f with { Body = b };
    }

    private Statement LowerUsingStatement(Statement stmt, UsingStatement u)
    {
        Statement b = LowerStatement(stmt: u.Body);
        return !ReferenceEquals(objA: b, objB: u.Body)
            ? u with { Body = b }
            : stmt;
    }

    private Statement LowerDangerStatement(Statement stmt, DangerStatement d)
    {
        Statement b = LowerStatement(stmt: d.Body);
        return ReferenceEquals(objA: b, objB: d.Body)
            ? stmt
            : d with { Body = (BlockStatement)b };
    }

    private BlockStatement LowerBlockStatement(BlockStatement block)
    {
        bool changed = false;
        var list = new List<Statement>(capacity: block.Statements.Count);
        foreach (Statement s in block.Statements)
        {
            // An emitter adapter made here keeps the collection it walks alive (KeepSourcesOf).
            if (!_inLibraryRoutine && KeepSourcesOf(stmt: s) is { } withKeeps)
            {
                list.AddRange(collection: withKeeps.Select(selector: LowerStatement));
                changed = true;
                continue;
            }

            Statement ns = LowerStatement(stmt: s);
            list.Add(item: ns);
            if (!ReferenceEquals(objA: ns, objB: s))
            {
                changed = true;
            }
        }

        return changed
            ? block with { Statements = list }
            : block;
    }

    private int _keepCount;

    /// <summary>
    /// An emitter adapter made from a collection (<c>xs.where(...)</c>: a value of a type holding a member variable
    /// <c>Hijacked[S]</c>, <c>S</c> one of its type parameters that obeys <c>Emittable</c>) holds only a pointer to
    /// it. So the adapter itself keeps the collection alive: right after it is made, <c>adapter.keep(source:
    /// xs.controller_address())</c> gives the adapter's controller one more handle to the collection, let go when
    /// the adapter's last handle goes. The adapter is then safe wherever it ends up: a variable given another
    /// collection later, a member variable, a returned value, an argument. An adapter made over another adapter keeps
    /// that one, and so on to the collection.
    /// <para>The adapter a variable is declared with or given (<c>var big = xs.where(...)</c>, <c>big = ...</c>) is
    /// kept through the variable, after the statement. One made anywhere else (<c>Holder(big: xs.where(...))</c>,
    /// <c>return xs.where(...)</c>, the inner link of a chain) is first put in a hidden variable of its own. A
    /// collection made in the statement (<c>make().where(...)</c>) is put in a hidden variable first, so it is made
    /// once. An adapter a terminal uses up in the same statement (<c>xs.where(...).to[List]()</c>) needs nothing.
    /// Adapters inside a lambda, a conditional, or the right side of <c>and</c> / <c>or</c> are left as they are, since
    /// moving them out would change what runs.</para>
    /// Returns the statements to put in place of <paramref name="stmt"/>, or null when it makes no adapter to keep.
    /// </summary>
    private List<Statement>? KeepSourcesOf(Statement stmt)
    {
        var keeper = new AdapterKeeper(pass: this, location: stmt.Location);
        Statement rewritten;
        switch (stmt)
        {
            // The adapter a recovery variant takes out of the carrier a recovered call gave (`var it =
            // __anv_prop_1.value`) keeps the collection the call was made over. One the library gives as the entity
            // itself is put in a handle when the declaration is lowered, so the keep goes through that handle.
            case DeclarationStatement { Declaration: VariableDeclaration { Initializer: { } unwrap } taken }
                when CarriedAdapterHandle(unwrap: unwrap) is { } takenHandle &&
                     CarrierRead(expr: unwrap) is { } carrierName &&
                     _carrierSources.TryGetValue(key: carrierName, value: out Expression? carriedSource) &&
                     KeepCall(adapter: new IdentifierExpression(Name: taken.Name, Location: stmt.Location)
                     {
                         ResolvedType = takenHandle
                     }, source: carriedSource) is { } carriedKeep:
                return [stmt, carriedKeep];
            case DeclarationStatement { Declaration: VariableDeclaration { Initializer: { } init } vd } ds:
            {
                Expression value = keeper.Keep(expr: init, keptBy: vd.Name);
                rewritten = ReferenceEquals(objA: value, objB: init)
                    ? stmt
                    : ds with { Declaration = vd with { Initializer = value } };
                break;
            }
            case AssignmentStatement { Value: { } value } assign:
            {
                Expression kept = keeper.Keep(expr: value,
                    keptBy: assign.Target is IdentifierExpression named ? named.Name : null);
                rewritten = ReferenceEquals(objA: kept, objB: value)
                    ? stmt
                    : assign with { Value = kept };
                break;
            }
            case ExpressionStatement
            {
                Expression: BinaryExpression { Operator: BinaryOperator.Assign, Right: { } right } bin
            } es:
            {
                Expression kept = keeper.Keep(expr: right,
                    keptBy: bin.Left is IdentifierExpression named ? named.Name : null);
                rewritten = ReferenceEquals(objA: kept, objB: right)
                    ? stmt
                    : es with { Expression = bin with { Right = kept } };
                break;
            }
            case ExpressionStatement es:
            {
                Expression kept = keeper.Keep(expr: es.Expression, keptBy: null);
                rewritten = ReferenceEquals(objA: kept, objB: es.Expression)
                    ? stmt
                    : es with { Expression = kept };
                break;
            }
            case ReturnStatement { Value: { } value } ret:
            {
                Expression kept = keeper.Keep(expr: value, keptBy: null);
                rewritten = ReferenceEquals(objA: kept, objB: value)
                    ? stmt
                    : ret with { Value = kept };
                break;
            }
            default:
                return null;
        }

        if (keeper.Before.Count == 0 && keeper.After.Count == 0)
        {
            return null;
        }

        return [.. keeper.Before, rewritten, .. keeper.After];
    }

    /// <summary>The handle type of the adapter <paramref name="unwrap"/> takes out of a recovery carrier: its own type
    /// when it is a handle already, the handle it is put in when the library gave the entity itself, or null.</summary>
    private TypeSymbol? CarriedAdapterHandle(Expression unwrap)
    {
        if (IsRoamedType(t: unwrap.ResolvedType))
        {
            return unwrap.ResolvedType;
        }

        return unwrap.ResolvedType is EntityTypeSymbol entity && PointsAtSource(type: entity) &&
               HeldThroughHandle(entity: entity)
            ? _registry.GetOrCreateWrapperType(wrapperName: RuntimeContract.Roamed, innerType: entity, isReadOnly: false)
            : null;
    }

    /// <summary>The collections the adapters held in recovery carriers were made over, by the carrier's variable
    /// (see <see cref="AdapterKeeper"/>).</summary>
    private readonly Dictionary<string, Expression> _carrierSources = new(comparer: StringComparer.Ordinal);

    /// <summary>The variable whose carried value <paramref name="expr"/> reads (<c>__anv_prop_1.value</c> or the name a
    /// check carrier's success arm binds, also stolen or shared), or null.</summary>
    private static string? CarrierRead(Expression expr)
    {
        return expr switch
        {
            MemberExpression { Object: IdentifierExpression carrier, MemberName: RuntimeContract.Carrier.ValueField } =>
                carrier.Name,
            // The name a check carrier's success arm binds (`else as __rc_ok_1`), which reads its payload.
            IdentifierExpression arm when arm.Name.StartsWith(value: "__rc_ok_", comparisonType: StringComparison.Ordinal) =>
                arm.Name,
            StealExpression { Operand: var operand } => CarrierRead(expr: operand),
            CallExpression { Callee: MemberExpression { Object: var shared, MemberName: RuntimeContract.Duplication.Share } } =>
                CarrierRead(expr: shared),
            _ => null
        };
    }

    /// <summary>The adapter a recovery carrier (<c>Optional[A]</c>, <c>Check[A]</c>) holds, or null.</summary>
    internal static TypeSymbol? CarriedAdapter(TypeSymbol? type)
    {
        TypeSymbol? definition = type switch
        {
            VariantTypeSymbol { GenericDefinition: { } variantDef } => variantDef,
            RecordTypeSymbol { GenericDefinition: { } recordDef } => recordDef,
            _ => null
        };
        return definition?.Name is "Optional" or "Check" && type!.TypeArguments is [var carried] &&
               PointsAtSource(type: carried)
            ? carried
            : null;
    }

    /// <summary>
    /// Finds the adapters one statement makes and arranges for each to keep its collection (see
    /// <see cref="KeepSourcesOf"/>): <see cref="Before"/> gets the hidden variables and their keeps, <see cref="After"/>
    /// the keep of the adapter the statement's variable is given.
    /// </summary>
    private sealed class AdapterKeeper(EntityLoweringPass pass, SourceLocation location) : AstRewriter
    {
        public List<Statement> Before { get; } = [];
        public List<Statement> After { get; } = [];

        // The variable the whole value is given to, while the value itself is visited.
        private string? _keptBy;
        private Expression? _whole;

        /// <summary>The statement's value <paramref name="expr"/> with its adapters kept. <paramref name="keptBy"/> is
        /// the variable the value is given to, if any.</summary>
        public Expression Keep(Expression expr, string? keptBy)
        {
            _keptBy = keptBy;
            _whole = expr;
            return VisitExpression(expr: expr);
        }

        protected override Expression VisitCall(CallExpression e)
        {
            bool whole = ReferenceEquals(objA: e, objB: _whole);
            // A recovered call that makes an adapter (`__anv_prop_1 = xs.select[try](...)` in a recovery variant) gives
            // it inside a carrier: the collection is kept in a hidden variable, and the adapter taken out of the
            // carrier keeps it (KeepSourcesOf).
            if (e.Callee is MemberExpression { Object: var carriedReceiver } carriedMember &&
                CarriedAdapter(type: e.ResolvedType) != null && IsEntityValue(type: carriedReceiver.ResolvedType))
            {
                Expression carriedSource = VisitExpression(expr: carriedReceiver);
                if (!IsReadPath(expr: carriedSource))
                {
                    carriedSource = Hide(value: carriedSource, prefix: "__emitter_source");
                }

                if (whole && _keptBy != null)
                {
                    pass._carrierSources[key: _keptBy] = carriedSource;
                }

                return ReferenceEquals(objA: carriedSource, objB: carriedReceiver)
                    ? e
                    : e with { Callee = carriedMember with { Object = carriedSource } };
            }

            if (e.Callee is not MemberExpression { Object: var receiver } member ||
                !PointsAtSource(type: e.ResolvedType) || !IsEntityValue(type: receiver.ResolvedType))
            {
                // A terminal on an adapter (`xs.where(...).sum()`) uses it up in the statement, while everything
                // the statement made is still alive: the chain it walks is left as it is.
                return MakesAdapter(expr: CalleeReceiver(callee: e.Callee))
                    ? e with { Arguments = e.Arguments.Select(selector: VisitExpression).ToList() }
                    : base.VisitCall(e: e);
            }

            // The adapters it is made over first: each keeps its own collection, and this one keeps it.
            Expression source = VisitExpression(expr: receiver);
            if (!IsReadPath(expr: source))
            {
                source = Hide(value: source, prefix: "__emitter_source");
            }

            CallExpression made = ReferenceEquals(objA: source, objB: receiver)
                ? e
                : e with { Callee = member with { Object = source } };
            if (whole && _keptBy != null)
            {
                if (pass.KeepCall(adapter: Reference(name: _keptBy, like: made), source: source) is { } keep)
                {
                    After.Add(item: keep);
                }

                return made;
            }

            IdentifierExpression adapter = Hide(value: made, prefix: "__emitter_adapter");
            if (pass.KeepCall(adapter: adapter, source: source) is { } hiddenKeep)
            {
                Before.Add(item: hiddenKeep);
            }

            return adapter;
        }

        protected override Expression VisitConditional(ConditionalExpression e)
        {
            return e;
        }

        protected override Expression VisitGenericMemberRoutineCall(GenericMemberRoutineCallExpression e)
        {
            // A bracket terminal (`xs.where(...).to[List]()`) uses the chain up in the statement, as above.
            return MakesAdapter(expr: e.Object)
                ? e
                : base.VisitGenericMemberRoutineCall(e: e);
        }

        /// <summary>The receiver of a call's callee (<c>xs</c> of <c>xs.f</c> or <c>xs.f[T]</c>), or null.</summary>
        private static Expression? CalleeReceiver(Expression callee)
        {
            return callee switch
            {
                MemberExpression { Object: var receiver } => receiver,
                GenericMemberExpression { Object: var receiver } => receiver,
                _ => null
            };
        }

        /// <summary>Whether <paramref name="expr"/> is a call that makes an adapter over an entity.</summary>
        private static bool MakesAdapter(Expression? expr)
        {
            return expr is CallExpression { Callee: MemberExpression { Object: var receiver } } call &&
                   PointsAtSource(type: call.ResolvedType) && IsEntityValue(type: receiver.ResolvedType);
        }

        protected override Expression VisitBinary(BinaryExpression e)
        {
            return e.Operator is BinaryOperator.And or BinaryOperator.Or
                ? e with { Left = VisitExpression(expr: e.Left) }
                : base.VisitBinary(e: e);
        }

        /// <summary>A hidden variable declared before the statement with <paramref name="value"/>, and a reference to
        /// it typed as the value.</summary>
        private IdentifierExpression Hide(Expression value, string prefix)
        {
            string name = $"{prefix}_{pass._keepCount++}";
            Before.Add(item: new DeclarationStatement(
                Declaration: new VariableDeclaration(Name: name,
                    Type: null,
                    Initializer: value,
                    Visibility: VisibilityModifier.Secret,
                    Location: location),
                Location: location));
            return Reference(name: name, like: value);
        }

        private static IdentifierExpression Reference(string name, Expression like)
        {
            return new IdentifierExpression(Name: name, Location: like.Location) { ResolvedType = like.ResolvedType };
        }

        /// <summary>Whether reading <paramref name="expr"/> twice reads the same value: a variable, or a member
        /// variable path from one (<c>me.items</c>).</summary>
        private static bool IsReadPath(Expression expr)
        {
            return expr switch
            {
                IdentifierExpression => true,
                MemberExpression { Object: var inner } => IsReadPath(expr: inner),
                _ => false
            };
        }

        private static bool IsEntityValue(TypeSymbol? type)
        {
            return type is EntityTypeSymbol || IsRoamedType(t: type);
        }
    }

    /// <summary>
    /// <c>adapter.keep(source: source.controller_address())</c>: the adapter's controller holds one more handle to
    /// <paramref name="source"/>'s entity. Null when either is not a shared entity.
    /// </summary>
    private ExpressionStatement? KeepCall(Expression adapter, Expression source)
    {
        if (HandleOf(type: adapter.ResolvedType) is not { } adapterHandle ||
            HandleOf(type: source.ResolvedType) is not { } sourceHandle ||
            _registry.LookupType(name: AddressTypeName) is not { } address)
        {
            return null;
        }

        RoutineInfo? controllerAddress = _registry.LookupMemberRoutineOverload(type: sourceHandle,
            memberRoutineName: ControllerAddressRoutineName,
            argTypes: []);
        RoutineInfo? keep = _registry.LookupMemberRoutineOverload(type: adapterHandle,
            memberRoutineName: RuntimeContract.RoamedMemberRoutine.Keep,
            argTypes: [address]);
        if (controllerAddress == null || keep == null)
        {
            return null;
        }

        var addressCall = new CallExpression(
            Callee: new MemberExpression(Object: source, MemberName: ControllerAddressRoutineName,
                Location: source.Location) { ResolvedType = address },
            Arguments: [],
            Location: source.Location) { ResolvedRoutine = controllerAddress, ResolvedType = address };
        var keepCall = new CallExpression(
            Callee: new MemberExpression(Object: adapter, MemberName: RuntimeContract.RoamedMemberRoutine.Keep,
                Location: adapter.Location) { ResolvedType = keep.ReturnType },
            Arguments: [new NamedArgumentExpression(Name: "source", Value: addressCall, Location: source.Location)],
            Location: adapter.Location) { ResolvedRoutine = keep, ResolvedType = keep.ReturnType };
        return new ExpressionStatement(Expression: keepCall, Location: adapter.Location);
    }

    /// <summary>The shared handle a value of <paramref name="type"/> is held as: the handle itself, or
    /// <c>Roamed[E]</c> for an entity this pass has not made a handle of yet. Null for anything else.</summary>
    private TypeSymbol? HandleOf(TypeSymbol? type)
    {
        return type switch
        {
            _ when IsRoamedType(t: type) => type,
            EntityTypeSymbol entity when _registry.LookupType(name: RuntimeContract.Roamed) is { } roamedDef =>
                _registry.GetOrCreateResolution(genericDef: roamedDef, typeArguments: [entity]),
            _ => null
        };
    }

    private const string AddressTypeName = "Addr";
    private const string ControllerAddressRoutineName = "controller_address";

    /// <summary>Whether a value of <paramref name="type"/> is an adapter that keeps only a pointer to the emittable
    /// it was made from.</summary>
    internal static bool PointsAtSource(TypeSymbol? type)
    {
        TypeSymbol? def = type switch
        {
            EntityTypeSymbol { GenericDefinition: { } entityDef } => entityDef,
            RecordTypeSymbol { GenericDefinition: { } recordDef } => recordDef,
            _ => null
        };
        List<MemberVariableInfo>? fields = def switch
        {
            EntityTypeSymbol e => e.MemberVariables,
            RecordTypeSymbol r => r.MemberVariables,
            _ => null
        };
        if (def?.GenericConstraints is not { } constraints || fields == null)
        {
            return false;
        }

        HashSet<string> sourceParams = constraints
                                       .Where(predicate: c => c.ConstraintType == ConstraintKind.Obeys &&
                                                              (c.ConstraintTypes ?? []).Any(predicate: t =>
                                                                  t.Name == EmittableProtocolName))
                                       .Select(selector: c => c.ParameterName)
                                       .ToHashSet(comparer: StringComparer.Ordinal);
        return fields.Any(predicate: f => f.Type.BareName == RuntimeContract.Hijacked &&
                                          f.Type.TypeArguments is [GenericParameterTypeSymbol held] &&
                                          sourceParams.Contains(item: held.Name));
    }

    /// <summary>The protocol of what can be walked.</summary>
    private const string EmittableProtocolName = "Emittable";

    private Statement LowerDeclarationStatement(Statement stmt, DeclarationStatement ds,
        VariableDeclaration vd)
    {
        Expression lowered = LowerExpression(expr: vd.Initializer!);
        // A constructor's local that it returns holds the bare entity its construction makes: the
        // constructor returns the bare entity and the caller roams it, so a roamed local returned here
        // would be roamed twice.
        if (_returnedCreateLocals.Contains(item: vd.Name) &&
            TryUnwrapRoamConstruction(expr: lowered, inner: out Expression? bare) && bare != null)
        {
            return ds with { Declaration = vd with { Initializer = bare } };
        }

        // An entity taken out of a tuple a call gave (`var (tx, rx) = make_channel[S64](capacity: 8)` reads
        // `_ld_tmp.item1`) is moved into a handle here: the routine that made the tuple built it bare, and every
        // slot of the program that names it (a parameter `rx: Receiver[S64]`) holds a handle.
        // The library's own Mielia code names the Revare types it keeps (`RV::System.Transmitter[T]`), so it
        // keeps them bare.
        if (!_inLibraryRoutine &&
            lowered is MemberExpression { Object.ResolvedType: TupleTypeSymbol, ResolvedType: EntityTypeSymbol element } &&
            HeldThroughHandle(entity: element))
        {
            lowered = WrapInRoam(inner: lowered, entity: element);
        }

        // A recovery variant takes the entity a Revare routine gave out of its carrier (`var x = steal
        // __anv_prop_1.value`): the call was made bare, so the value is moved into a handle here, as the call's result
        // is where the call stands alone. A program's routine does this for every name (an adapter it returns is held
        // through a handle like any other), while the library's own code keeps what it names bare.
        if ((!_inLibraryRoutine || vd.Name.StartsWith(value: "__anv_", comparisonType: StringComparison.Ordinal)) &&
            CarriedEntityToWrap(expr: lowered) is { } carriedEntity)
        {
            lowered = WrapInRoam(inner: lowered, entity: carriedEntity);
        }
        else
        {
            NoteCarrierCall(name: vd.Name, init: vd.Initializer!);
        }

        // A name a pattern binds (a `for` element, a `when` arm) reads the matched value, which still holds it, and
        // scope teardown never releases it. A share here would be a hold nothing gives back.
        Expression init = vd.IsPatternBinding
            ? lowered
            : MaybeRoamCopy(expr: lowered);
        // Track the local as Roamed[E] when its initializer resolved to a Roamed wrapper, so
        // later references (aliasing / access) retype consistently. `var` locals infer their
        // type from the initializer at codegen, so no declared-type rewrite is needed here.
        if (IsRoamedType(t: init.ResolvedType))
        {
            _roamedLocals[key: vd.Name] = init.ResolvedType!;
        }

        return ReferenceEquals(objA: init, objB: vd.Initializer)
            ? stmt
            : ds with { Declaration = vd with { Initializer = init } };
    }

    /// <summary>The calls a recovery variant keeps in a carrier (<c>var __anv_prop_1 = recv.f()</c>, an
    /// <c>Optional[E]</c> or <c>Check[E]</c> of a bare entity), by the carrier's variable.</summary>
    private readonly Dictionary<string, Expression> _bareEntityCarriers = new(comparer: StringComparer.Ordinal);

    /// <summary>The variables a <c>when</c> arm binds to the bare entity a carrier in
    /// <see cref="_bareEntityCarriers"/> holds.</summary>
    private readonly Dictionary<string, Expression> _bareEntityArms = new(comparer: StringComparer.Ordinal);

    /// <summary>Remembers <paramref name="init"/> when it is a call whose carrier holds an entity that Mielia code
    /// holds through a handle.</summary>
    private void NoteCarrierCall(string name, Expression init)
    {
        if (init is CallExpression or GenericMemberRoutineCallExpression &&
            init.ResolvedType is { TypeArguments: [EntityTypeSymbol entity, ..] } &&
            CarrierCallProducesBareEntity(call: init, entity: entity))
        {
            _bareEntityCarriers[key: name] = init;
        }
    }

    private bool CarrierCallProducesBareEntity(Expression call, EntityTypeSymbol entity)
    {
        (Expression? callee, RoutineInfo? routine) = call switch
        {
            CallExpression c => (c.Callee, c.ResolvedRoutine),
            GenericMemberRoutineCallExpression g => (g.Object, g.ResolvedRoutine),
            _ => (null, null)
        };
        return callee != null && HeldThroughHandle(entity: entity) &&
               (IsMieliaRealmEntity(entity: entity) || !IsRvRealmRef(callee: callee, routine: routine)) &&
               !IsRevareEntity(entity: entity);
    }

    /// <summary>The entity <paramref name="expr"/> takes out of a carrier whose call made it bare, or null.</summary>
    private EntityTypeSymbol? CarriedEntityToWrap(Expression expr)
    {
        Expression inner = expr is StealExpression { Operand: var operand } ? operand : expr;
        if (inner.ResolvedType is not EntityTypeSymbol entity)
        {
            return null;
        }

        bool fromCarrier = inner is MemberExpression
                           {
                               Object: IdentifierExpression carrier, MemberName: RuntimeContract.Carrier.ValueField
                           } && _bareEntityCarriers.ContainsKey(key: carrier.Name);
        bool fromArm = inner is IdentifierExpression arm && _bareEntityArms.ContainsKey(key: arm.Name);
        return fromCarrier || fromArm ? entity : null;
    }

    private Statement LowerAssignmentStatement(Statement stmt, AssignmentStatement assign)
    {
        Expression v = LowerExpression(expr: assign.Value);
        // MI implicit share: a borrowed Roamed RHS bound into a LOCAL slot retains so the slot owns
        // its own count. FIELD-target writes (`o.inner = x`) are NOT handled here — MI entity field
        // REASSIGNMENT has a separate pre-existing codegen crash (baseline AVs with or without the
        // former RoamBump), so the share placement for that path is deferred until that bug is fixed.
        // The former RcRetainLoweringPass.RoamBump auto-share for field targets is removed (it was the
        // builder hand-simulating the refcount; RV now spells the co-owner explicitly `x.share()`).
        if (assign.Target is IdentifierExpression)
        {
            v = MaybeRoamCopy(expr: v);
        }

        return ReferenceEquals(objA: v, objB: assign.Value)
            ? stmt
            : assign with { Value = v };
    }

    // A statement-level assignment `target = value` parses as an ExpressionStatement wrapping a
    // BinaryExpression{Assign} (NOT an AssignmentStatement — the parser only emits BinaryExpression
    // for `=`). MI implicit share: a borrowed Roamed RHS bound into a persistent slot (local var OR a
    // Roamed entity FIELD) must retain so the slot owns its own count. The former RcRetainLoweringPass
    // .RoamBump only fired for RV BARE-entity field writes (its `IsRoamedEntityField` requires the
    // object to be a bare EntityTypeSymbol) — it NEVER fired for MI's `roamed_obj.field = x` (object is
    // Roamed), so MI field reassignment had NO retain-new: the field aliased the RHS handle without a
    // count → double-free at teardown. Inserting the share HERE (the MI lowering, the home of implicit
    // sharing) fixes it. MaybeRoamCopy self-gates on a Roamed borrow value; a fresh rvalue / non-Roamed
    // is untouched. The release-old on field overwrite stays in codegen (reassignment ≠ scope exit).
    private Statement LowerBinaryAssignStatement(Statement stmt, ExpressionStatement es,
        BinaryExpression bin)
    {
        Expression left = LowerExpression(expr: bin.Left);
        Expression right = LowerExpression(expr: bin.Right);
        if (bin.Left is IdentifierExpression or MemberExpression)
        {
            right = MaybeRoamCopy(expr: right);
        }

        return ReferenceEquals(objA: left, objB: bin.Left) &&
               ReferenceEquals(objA: right, objB: bin.Right)
            ? stmt
            : es with { Expression = bin with { Left = left, Right = right } };
    }

    private Statement LowerIfStatement(Statement stmt, IfStatement ifs)
    {
        Expression c = LowerExpression(expr: ifs.Condition);
        Statement t = LowerStatement(stmt: ifs.ThenStatement);
        Statement? el = ifs.ElseStatement != null
            ? LowerStatement(stmt: ifs.ElseStatement)
            : null;
        return !ReferenceEquals(objA: c, objB: ifs.Condition) ||
               !ReferenceEquals(objA: t, objB: ifs.ThenStatement) ||
               !ReferenceEquals(objA: el, objB: ifs.ElseStatement)
            ? ifs with { Condition = c, ThenStatement = t, ElseStatement = el }
            : stmt;
    }

    private Statement LowerWhenStatement(Statement stmt, WhenStatement whenStmt)
    {
        bool changed = false;
        Expression subj = LowerExpression(expr: whenStmt.Expression);
        if (!ReferenceEquals(objA: subj, objB: whenStmt.Expression))
        {
            changed = true;
        }

        var clauses = new List<WhenClause>(capacity: whenStmt.Clauses.Count);
        foreach (WhenClause cl in whenStmt.Clauses)
        {
            // The name an arm binds (`is Dict as d`, `else as item`, a `for` loop's element) reads the value the
            // subject holds, so it is borrowed like a parameter: returning it hands the caller a holder of its own.
            string? bound = ArmBindingName(pattern: cl.Pattern);
            if (bound != null && cl.Pattern is ElsePattern && whenStmt.Expression is IdentifierExpression carrierSubject &&
                _bareEntityCarriers.TryGetValue(key: carrierSubject.Name, value: out Expression? carrierCall))
            {
                _bareEntityArms[key: bound] = carrierCall;
            }

            if (bound != null && cl.Pattern is ElsePattern && whenStmt.Expression is IdentifierExpression armCarrier &&
                _carrierSources.TryGetValue(key: armCarrier.Name, value: out Expression? armSource))
            {
                _carrierSources[key: bound] = armSource;
            }

            bool added = bound != null && _borrowNames.Add(item: bound);
            Statement nb = LowerStatement(stmt: cl.Body);
            if (added)
            {
                _borrowNames.Remove(item: bound!);
            }

            clauses.Add(item: ReferenceEquals(objA: nb, objB: cl.Body)
                ? cl
                : cl with { Body = nb });
            if (!ReferenceEquals(objA: nb, objB: cl.Body))
            {
                changed = true;
            }
        }

        return changed
            ? whenStmt with { Expression = subj, Clauses = clauses }
            : stmt;
    }

    /// <summary>The one name a `when` arm binds to the subject's value, or null when it binds none.</summary>
    private static string? ArmBindingName(Pattern pattern)
    {
        return pattern switch
        {
            TypePattern { VariableName: { } typed } => typed,
            ElsePattern { VariableName: { } rest } => rest,
            IdentifierPattern { Name: var name } => name,
            GuardPattern { InnerPattern: var inner } => ArmBindingName(pattern: inner),
            _ => null
        };
    }

    /// <summary>A recovery variant's return of its value (or of the error it fails with) hands the value over as
    /// a plain return does.</summary>
    private Statement LowerVariantReturnStatement(Statement stmt, VariantReturnStatement vr)
    {
        var asReturn = new ReturnStatement(Value: vr.Value, Location: vr.Location);
        return LowerReturnStatement(stmt: asReturn, ret: asReturn) is ReturnStatement { Value: { } lowered } &&
               !ReferenceEquals(objA: lowered, objB: vr.Value)
            ? vr with { Value = lowered }
            : stmt;
    }

    private Statement LowerReturnStatement(Statement stmt, ReturnStatement ret)
    {
        Expression v = LowerExpression(expr: ret.Value!);
        // A `create` constructor returns the BARE entity — the caller roams it (documented
        // convention; stdlib's generic constructors already return bare). If lowering roamed the
        // return construction, peel that top `Roamed(from: X)` back off so the value isn't roamed
        // AGAIN at the call site (the double-roam bug: outer controller.data → inner controller).
        if (_inCreateRoutine &&
            TryUnwrapRoamConstruction(expr: v, inner: out Expression? bareInner))
        {
            return ReferenceEquals(objA: bareInner, objB: ret.Value)
                ? stmt
                : ret with { Value = bareInner };
        }

        // A creator that returns an entity already behind a handle (what a routine built, a local holding one, a
        // parameter, a field) takes the entity out of that handle, since its caller makes the handle itself. A
        // borrowed handle is shared first, so the hand-off finds a second holder and crashes: an entity that
        // something else reaches is not new.
        if (_inCreateRoutine && IsRoamedType(t: v.ResolvedType) && RoamedInnerEntity(t: v.ResolvedType) is { } handed)
        {
            if (v is IdentifierExpression bid && _borrowNames.Contains(item: bid.Name) || v is MemberExpression)
            {
                v = MaybeRoamCopy(expr: v);
            }

            return ret with { Value = ReleaseInner(handle: v, entity: handed) };
        }

        // Returning a BORROW (`me` / a Roamed param) or a Roamed FIELD read hands a fresh
        // reference to the caller; retain so the caller owns its own count. The borrow itself is
        // not released at scope exit (teardown skips `me` + MI Roamed params), so without the
        // retain the caller's binding and the original owner both release one shared count →
        // double free. An owned local returned by MOVE is not a borrow and is left as-is.
        if (v is IdentifierExpression rid && _borrowNames.Contains(item: rid.Name) ||
            v is MemberExpression)
        {
            v = MaybeRoamCopy(expr: v);
        }

        return ReferenceEquals(objA: v, objB: ret.Value)
            ? stmt
            : ret with { Value = v };
    }

    // ---- Expressions ----------------------------------------------------------------------------

    private Expression LowerExpression(Expression expr)
    {
        return expr switch
        {
            // A creator that yields a bare MI entity -> `.roam()` : Roamed[E].
            // Its member values are lowered first: `Outer(inner: Inner(...))` makes the inner entity's
            // handle for the field, and a handle read from elsewhere gets its own holder there.
            CreatorExpression creator when creator.ResolvedType is EntityTypeSymbol ce => WrapInRoam(
                inner: LowerCreatorMembers(creator: creator),
                entity: ce),
            // A collection literal (`[1,2,3]` / `{…}`) is an entity rvalue just like a constructor call —
            // it resolves to a bare `System.List`/`Set`/`Dict` entity, so an MI entity slot must `.roam()` it
            // (else a bare-list pointer is bound to a `Roamed` handle and reinterpreted as a controller →
            // AccessViolation on first access). ExpressionLoweringPass later expands the literal to a
            // `create + add_last` temp; the `.roam()` wraps that temp reference.
            // Its elements are lowered first: `[Plain(x: 1)]` constructs each entity into its own handle,
            // or the list would hold bare entity pointers where it expects Roamed handles.
            ListLiteralExpression list when expr.ResolvedType is EntityTypeSymbol le => WrapLiteralInRoam(
                inner: list with { Elements = list.Elements.Select(selector: LowerExpression).ToList() },
                entity: le),
            // The pack of a variadic call (`take(Step(...), Step(...))`) is a list literal of an array type, not an entity:
            // its elements are lowered the same way, so each entity argument reaches the routine in its own handle.
            ListLiteralExpression pack when expr.ResolvedType is not EntityTypeSymbol && pack.Elements.Count > 0 => pack with
            {
                Elements = pack.Elements.Select(selector: LowerExpression).ToList()
            },
            // A tuple's items are values like any other: `(seen[k], i)` reaches the dict through its handle.
            TupleLiteralExpression tuple => LowerTupleItems(tuple: tuple),
            SetLiteralExpression set when expr.ResolvedType is EntityTypeSymbol se => WrapLiteralInRoam(
                inner: set with { Elements = set.Elements.Select(selector: LowerExpression).ToList() },
                entity: se),
            DictLiteralExpression dict when expr.ResolvedType is EntityTypeSymbol de => WrapLiteralInRoam(
                inner: dict with
                {
                    Pairs = dict.Pairs
                                .Select(selector: p => (LowerExpression(expr: p.Key), LowerExpression(expr: p.Value)))
                                .ToList()
                },
                entity: de),
            // Reference to a local we've retyped to Roamed[E] -> flip its resolved type so aliasing
            // and access see the wrapper.
            IdentifierExpression id when _roamedLocals.TryGetValue(key: id.Name,
                                             value: out TypeSymbol? w) &&
                                         id.ResolvedType is EntityTypeSymbol => RetypeIdentifier(
                id: id,
                w: w),
            MemberExpression m => LowerMemberExpression(m: m),
            // The member of a call with a bracket (`s.to[List]()`): its receiver retypes like any other.
            GenericMemberExpression gm when LowerExpression(expr: gm.Object) is var bracketObject &&
                                            !ReferenceEquals(objA: bracketObject, objB: gm.Object) =>
                gm with { Object = bracketObject },
            // `d[i]` on a Roamed container: recurse into the receiver so its identifier retypes to
            // Roamed[E] (else the getitem receiver stays bare-typed and OperatorLoweringPass lowers it
            // to `Dict.getitem` with the raw RoamManager handle — RoamedProjectionLoweringPass then
            // can't see it's Roamed and skips the `raw_inner()` projection, crashing at runtime).
            IndexExpression ix => LowerIndexExpression(ix: ix),
            // `x is None` / `x isnot None` on a nullable entity reference (`E?` = Roamed[E]): rewrite
            // to `x.is_none()` (negated -> `not x.is_none()`). Done HERE (before reachability) so the
            // Roamed[E].is_none() instance gets seeded/instantiated for the concrete entity; codegen has
            // no direct IsPattern lowering for a Roamed handle. The frontend already narrowed the flow.
            IsPatternExpression ipe when ipe.Pattern is NonePattern or TypePattern
            {
                Type.Name: "None"
            } => LowerNoneIsPattern(ipe: ipe),
            // A call — INCLUDING a constructor call `E(...)`, which is a CallExpression (not a
            // CreatorExpression) at this phase — that produces a bare MI entity: recurse into its
            // parts, then `.roam()` the whole value.
            // A handle this pass already made (`Roamed(from: E(...))`) stays as it is, so lowering a routine
            // again changes nothing.
            CallExpression made when TryUnwrapRoamConstruction(expr: made, inner: out _) => made,
            // So does a look through a handle at its entity (`h.control()`, `h.raw_inner()`): the entity it
            // yields is the handle's, not a new one.
            CallExpression look when look.Callee is MemberExpression { MemberName: var verb } &&
                                     (RuntimeContract.ViewVerbs.Contains(item: verb) ||
                                      verb == RuntimeContract.RoamedMemberRoutine.RawInner) => look,
            CallExpression call => LowerCallExpression(call: call),
            // A generic-instance construction like `List[Node]()` stays a GenericMemberRoutineCallExpression
            // through codegen (the explicit `[T]` args keep it out of CallExpression form), so it must
            // be promoted here too — else a bare MI container never gets a RoamManager and cycle
            // collection reads its raw buffer as a controller and crashes. Mirror the CallExpression
            // construction path: recurse args, retain Roamed-field args, then `.roam()` (promote).
            GenericMemberRoutineCallExpression gmce => LowerGenericMemberRoutineCall(gmce: gmce),
            // f-string: recurse into each embedded `{ expr }` so entity references inside it retype
            // (else e.g. `f"{b.size}"` reads `b` as a bare entity — actually the RoamManager — and
            // returns the refcount instead of the field).
            InsertedTextExpression fstr => LowerInsertedText(fstr: fstr),
            BinaryExpression bin => LowerBinaryExpression(bin: bin),
            // `b.n += d`: the target is reached through the handle like any other place (else `b` stays bare-typed
            // and its field is read off the handle itself), and the value like any other value.
            CompoundAssignmentExpression compound when LowerExpression(expr: compound.Target) is var target &&
                                                       LowerExpression(expr: compound.Value) is var value &&
                                                       (!ReferenceEquals(objA: target, objB: compound.Target) ||
                                                        !ReferenceEquals(objA: value, objB: compound.Value)) =>
                compound with { Target = target, Value = value },
            UnaryExpression un => LowerUnaryExpression(un: un),
            // `0 til cells.count()`: the bounds and the step are values like any other, so a handle in them is
            // reached through the handle (else `cells` stays bare-typed and `count` reads the handle itself).
            RangeExpression range => LowerRangeExpression(range: range),
            // `a < b.count() < c` and `if ... then x.f() else y.g()`: each part is lowered the same way.
            ChainedComparisonExpression chain => LowerChainedComparison(chain: chain),
            ConditionalExpression conditional => LowerConditionalExpression(conditional: conditional),
            NamedArgumentExpression namedArg => LowerNamedArgumentExpression(namedArg: namedArg),
            // An analyzed `try`/`check`/`lookup` is its recovery-variant call: lower that call in its place
            // (as AstRewriter splices it) so a Roamed receiver inside it retypes.
            RecoveryExpression recovery => recovery.LoweredCall is { } lowered
                ? LowerExpression(expr: lowered)
                : recovery with { Inner = LowerExpression(expr: recovery.Inner) },
            _ => expr
        };
    }

    private RangeExpression LowerRangeExpression(RangeExpression range)
    {
        Expression start = LowerExpression(expr: range.Start);
        Expression end = LowerExpression(expr: range.End);
        Expression? step = range.Step is { } written
            ? LowerExpression(expr: written)
            : null;
        return ReferenceEquals(objA: start, objB: range.Start) && ReferenceEquals(objA: end, objB: range.End) &&
               ReferenceEquals(objA: step, objB: range.Step)
            ? range
            : range with { Start = start, End = end, Step = step };
    }

    private ChainedComparisonExpression LowerChainedComparison(ChainedComparisonExpression chain)
    {
        List<Expression> operands = chain.Operands.Select(selector: LowerExpression).ToList();
        return operands.Where(predicate: (o, i) => !ReferenceEquals(objA: o, objB: chain.Operands[index: i])).Any()
            ? chain with { Operands = operands }
            : chain;
    }

    private ConditionalExpression LowerConditionalExpression(ConditionalExpression conditional)
    {
        Expression condition = LowerExpression(expr: conditional.Condition);
        Expression whenTrue = LowerExpression(expr: conditional.TrueExpression);
        Expression whenFalse = LowerExpression(expr: conditional.FalseExpression);
        return ReferenceEquals(objA: condition, objB: conditional.Condition) &&
               ReferenceEquals(objA: whenTrue, objB: conditional.TrueExpression) &&
               ReferenceEquals(objA: whenFalse, objB: conditional.FalseExpression)
            ? conditional
            : conditional with
            {
                Condition = condition, TrueExpression = whenTrue, FalseExpression = whenFalse
            };
    }

    private CreatorExpression LowerCreatorMembers(CreatorExpression creator)
    {
        bool changed = false;
        var members = new List<(string Name, Expression Value)>(capacity: creator.MemberVariables.Count);
        foreach ((string name, Expression value) in creator.MemberVariables)
        {
            Expression lowered = RetainConstructionArg(arg: LowerExpression(expr: value));
            changed |= !ReferenceEquals(objA: lowered, objB: value);
            members.Add(item: (name, lowered));
        }

        return changed
            ? creator with { MemberVariables = members }
            : creator;
    }

    private static IdentifierExpression RetypeIdentifier(IdentifierExpression id,
        TypeSymbol w)
    {
        id.ResolvedType = w;
        return id;
    }

    private MemberExpression LowerMemberExpression(MemberExpression m)
    {
        Expression obj = LowerExpression(expr: m.Object);
        return ReferenceEquals(objA: obj, objB: m.Object)
            ? m
            : m with { Object = obj };
    }

    // An index that makes a bare entity (`nums[1 til 3]`, a slice: a new list) is an rvalue like a call: it is
    // promoted to a handle, or a bare list pointer would be bound where a `Roamed` handle is expected.
    private Expression LowerIndexExpression(IndexExpression ix)
    {
        Expression o = LowerExpression(expr: ix.Object);
        Expression ii = LowerExpression(expr: ix.Index);
        IndexExpression lowered = !ReferenceEquals(objA: o, objB: ix.Object) ||
                                  !ReferenceEquals(objA: ii, objB: ix.Index)
            ? ix with { Object = o, Index = ii }
            : ix;
        return ix.ResolvedType is EntityTypeSymbol made && !IsRevareEntity(entity: made)
            ? WrapInRoam(inner: lowered, entity: made)
            : lowered;
    }

    private BinaryExpression LowerBinaryExpression(BinaryExpression bin)
    {
        Expression l = LowerExpression(expr: bin.Left);
        Expression r = LowerExpression(expr: bin.Right);
        return !ReferenceEquals(objA: l, objB: bin.Left) ||
               !ReferenceEquals(objA: r, objB: bin.Right)
            ? bin with { Left = l, Right = r }
            : bin;
    }

    private UnaryExpression LowerUnaryExpression(UnaryExpression un)
    {
        Expression o = LowerExpression(expr: un.Operand);
        return ReferenceEquals(objA: o, objB: un.Operand)
            ? un
            : un with { Operand = o };
    }

    private NamedArgumentExpression LowerNamedArgumentExpression(NamedArgumentExpression namedArg)
    {
        Expression v = LowerExpression(expr: namedArg.Value);
        return ReferenceEquals(objA: v, objB: namedArg.Value)
            ? namedArg
            : namedArg with { Value = v };
    }

    // f-string: recurse into each embedded `{ expr }` so entity references inside it retype
    // (else e.g. `f"{b.size}"` reads `b` as a bare entity — actually the RoamManager — and
    // returns the refcount instead of the field).
    private InsertedTextExpression LowerInsertedText(InsertedTextExpression fstr)
    {
        bool changed = false;
        var parts = new List<InsertedTextPart>(capacity: fstr.Parts.Count);
        foreach (InsertedTextPart part in fstr.Parts)
        {
            if (part is ExpressionPart ep)
            {
                Expression ne = LowerExpression(expr: ep.Expression);
                parts.Add(item: ReferenceEquals(objA: ne, objB: ep.Expression)
                    ? ep
                    : ep with { Expression = ne });
                if (!ReferenceEquals(objA: ne, objB: ep.Expression))
                {
                    changed = true;
                }
            }
            else { parts.Add(item: part); }
        }

        return changed
            ? fstr with { Parts = parts }
            : fstr;
    }

    // `x is None` / `x isnot None` on a nullable entity reference (`E?` = Roamed[E]): rewrite to
    // `x.is_hollow()` (negated -> `not x.is_hollow()`). Done before reachability so the Roamed[E].is_hollow()
    // instance gets seeded/instantiated for the concrete entity; codegen has no direct IsPattern
    // lowering for a Roamed handle. The frontend already narrowed the flow.
    private Expression LowerNoneIsPattern(IsPatternExpression ipe)
    {
        Expression inner = LowerExpression(expr: ipe.Expression);
        if (!IsRoamedType(t: inner.ResolvedType))
        {
            // Not a Roamed operand — leave the IsPattern as-is (Optional/variant handled downstream).
            return ReferenceEquals(objA: inner, objB: ipe.Expression)
                ? ipe
                : ipe with { Expression = inner };
        }

        TypeSymbol? boolType = _registry.LookupType(name: "Bool");
        var isNoneCall = new CallExpression(
            Callee: new MemberExpression(Object: inner,
                MemberName: RuntimeContract.RoamedMemberRoutine.IsHollow,
                Location: ipe.Location) { ResolvedType = boolType },
            Arguments: new List<Expression>(),
            Location: ipe.Location) { ResolvedType = boolType };
        if (!ipe.IsNegated)
        {
            return isNoneCall;
        }

        return new UnaryExpression(Operator: UnaryOperator.Not,
            Operand: isNoneCall,
            Location: ipe.Location) { ResolvedType = boolType };
    }

    // A call — INCLUDING a constructor call `E(...)`, which is a CallExpression (not a
    // CreatorExpression) at this phase — that produces a bare MI entity: recurse into its parts, then
    // `.roam()` the whole value.
    private CallExpression LowerCallExpression(CallExpression call)
    {
        Expression callee = LowerExpression(expr: call.Callee);
        bool changed = !ReferenceEquals(objA: callee, objB: call.Callee);

        callee = ProjectRoamedReceiverIntoBareMe(call: call, callee: callee, changed: ref changed);

        var args = new List<Expression>(capacity: call.Arguments.Count);
        foreach (Expression a in call.Arguments)
        {
            Expression na = LowerExpression(expr: a);
            args.Add(item: na);
            if (!ReferenceEquals(objA: na, objB: a))
            {
                changed = true;
            }
        }

        // A construction `E(...)` stores its args into fields; a borrowed Roamed arg going into a
        // Roamed field must retain (else the field + the source local both release → double free). Only the
        // memberwise construction stores fields: a member call that returns an entity (`s.union(other: t)`)
        // and a written creator (`List(from: s)`) take their arguments as parameters.
        bool constructs = call.ResolvedType is EntityTypeSymbol && call.Callee is not MemberExpression &&
                          call.ResolvedRoutine is null or { IsSynthesized: true };
        if (constructs)
        {
            for (int k = 0; k < args.Count; k++)
            {
                args[index: k] = RetainConstructionArg(arg: args[index: k]);
            }

            changed = true;
        }

        CallExpression lowered = changed
            ? call with { Callee = callee, Arguments = args }
            : call;

        // Project each Roamed argument that flows into a BARE-entity parameter through
        // `.raw_inner()`. MI routine/memberRoutine parameters are NOT Roamed-substituted, so their slot
        // is a bare `E` and must receive the real entity pointer — passing the RoamManager
        // handle makes the callee read the controller as the entity (`x.field` → crash). Borrow
        // semantics: no retain, the caller keeps ownership. Skips construction, whose args are field
        // stores needing a retained Roamed (handled above). Mirrors the memberRoutine-receiver `raw_inner`
        // interim below.
        if (!constructs && lowered.ResolvedRoutine is { } argRoutine)
        {
            lowered = HandleBindsTypeParameter(call: lowered, routine: argRoutine);
            lowered = ProjectRoamedArgsIntoBareParams(call: lowered, routine: lowered.ResolvedRoutine!);
        }

        // (The interim receiver `.raw_inner()` projection was removed with representation
        // unification: an MI entity memberRoutine's `me` now resolves as `Roamed[E]` — SignatureResolver
        // sets MeType — so the call passes the Roamed handle directly and `me.field` routes through
        // the Roamed access machinery. No projection needed.)

        return WrapCallResultInRoam(call: call, lowered: lowered);
    }

    // Receiver projection: a Roamed handle flowing as the RECEIVER into a BARE-`me` memberRoutine
    // must be projected through `.raw_inner()` to the real entity pointer. Stdlib entities
    // (analyzed in RV mode — e.g. an iterator's `emit!`/`emit`'s try variant) have a bare `me`
    // (MeType is NOT Roamed), so passing the RoamManager handle makes the callee read the
    // controller as the entity and crash. USER MI entity memberRoutines have MeType=Roamed and
    // correctly take the handle; memberRoutines declared on Roamed/RoamManager itself
    // (roam/raw_inner/is_none) own the handle too. Gate on the resolved routine owning a
    // bare entity with a non-Roamed MeType. Mirrors the argument projection.
    private static Expression ProjectRoamedReceiverIntoBareMe(CallExpression call,
        Expression callee, ref bool changed)
    {
        if (callee is MemberExpression { Object: { } recv } calleeMember &&
            call.ResolvedRoutine is { OwnerType: EntityTypeSymbol } resolvedCallee &&
            resolvedCallee.MeType is not RecordTypeSymbol
            {
                GenericDefinition.Name: RuntimeContract.Roamed
            } && RoamedInnerEntity(t: recv.ResolvedType) is { } recvEntity)
        {
            Expression rawRecv = ProjectRawInner(arg: recv, targetEntity: recvEntity);
            if (!ReferenceEquals(objA: rawRecv, objB: recv))
            {
                changed = true;
                return calleeMember with { Object = rawRecv };
            }
        }

        // A call with a bracket (`s.to[List]()`) reaches the entity the same way.
        if (callee is GenericMemberExpression { Object: { } bracketRecv } bracketed &&
            call.ResolvedRoutine is { OwnerType: EntityTypeSymbol } bracketRoutine &&
            bracketRoutine.MeType is not RecordTypeSymbol
            {
                GenericDefinition.Name: RuntimeContract.Roamed
            } && RoamedInnerEntity(t: bracketRecv.ResolvedType) is { } bracketEntity)
        {
            Expression rawRecv = ProjectRawInner(arg: bracketRecv, targetEntity: bracketEntity);
            if (!ReferenceEquals(objA: rawRecv, objB: bracketRecv))
            {
                changed = true;
                return bracketed with { Object = rawRecv };
            }
        }

        return callee;
    }

    // Wrap the lowered call's result in `.roam()` where the call produces a bare MI entity or a
    // parameterized MI constructor whose `create` body returns the bare entity.
    private CallExpression WrapCallResultInRoam(CallExpression call, CallExpression lowered)
    {
        // The routine the call is bound to says what comes back: a concrete routine that returns no entity hands
        // back no entity to wrap, whatever type a by-name lookup left on the call.
        // A shared routine Mielia shows (`Random.from_entropy()`) is declared to give the handle and gives the
        // entity itself, so a handle return type counts as an entity here.
        bool returnsNoEntity = call.ResolvedRoutine is { IsCreator: false, ReturnType: { } returned } &&
                               returned is not (EntityTypeSymbol or GenericParameterTypeSymbol) &&
                               RoamedInnerEntity(t: returned) == null;
        if (call.ResolvedType is EntityTypeSymbol callEntity && !returnsNoEntity &&
            (IsMieliaRealmEntity(entity: callEntity) || !IsRvRealmRef(callee: call.Callee, routine: call.ResolvedRoutine)) &&
            !IsRevareEntity(entity: callEntity))
        {
            return WrapInRoam(inner: lowered, entity: callEntity);
        }

        // A PARAMETERIZED MI constructor call (`Pt(v: x)`) is a CallExpression typed `Roamed[E]`
        // (SA roamed `create`'s declared return), but the `create` BODY returns the BARE entity
        // (create-returns-bare convention — see ReturnStatement lowering). So it still must be
        // wrapped once at the call site — otherwise a bare entity binds into a Roamed slot
        // (under-roamed → later destroyed as a controller → AccessViolation). The no-arg form
        // `Box()` is typed bare (handled above); this catches the arg-carrying form. Gated on
        // `create` (returns bare) so an ordinary routine returning a `Roamed[E]` value is NOT
        // re-wrapped, and on the MI realm (an RV entity stays bare).
        if (lowered.ResolvedRoutine is { IsCreator: true } &&
            RoamedInnerEntity(t: call.ResolvedType) is { } createEntity &&
            !IsRvRealmRef(callee: call.Callee))
        {
            lowered.ResolvedType = createEntity;
            return WrapInRoam(inner: lowered, entity: createEntity);
        }

        return lowered;
    }

    // A generic-instance construction like `List[Node]()` stays a GenericMemberRoutineCallExpression
    // through codegen (the explicit `[T]` args keep it out of CallExpression form), so it must be
    // promoted here too — else a bare MI container never gets a RoamManager and cycle collection
    // reads its raw buffer as a controller and crashes. Mirror the CallExpression construction path:
    // recurse args, retain Roamed-field args, then `.roam()` (promote).
    private Expression LowerGenericMemberRoutineCall(GenericMemberRoutineCallExpression gmce)
    {
        var gArgs = new List<Expression>(capacity: gmce.Arguments.Count);
        bool gChanged = false;
        foreach (Expression a in gmce.Arguments)
        {
            Expression na = LowerExpression(expr: a);
            gArgs.Add(item: na);
            if (!ReferenceEquals(objA: na, objB: a))
            {
                gChanged = true;
            }
        }

        // Only the memberwise construction stores fields; a written creator (`List[Int](from: s)`) takes
        // its arguments as parameters, projected like any call's.
        if (gmce.ResolvedType is EntityTypeSymbol && gmce.ResolvedRoutine is null or { IsSynthesized: true })
        {
            for (int k = 0; k < gArgs.Count; k++)
            {
                gArgs[index: k] = RetainConstructionArg(arg: gArgs[index: k]);
            }

            gChanged = true;
        }
        else if (gmce.ResolvedRoutine is { } gRoutine &&
                 ProjectRoamedArgs(arguments: gArgs, routine: gRoutine) is { } projectedArgs)
        {
            gArgs = projectedArgs;
            gChanged = true;
        }

        // The receiver of a member call with a bracket (`s.to[List]()`) retypes like any other, and a handle
        // reaches the entity when the routine takes the bare entity as `me`.
        Expression gObject = gmce.Object;
        if (gmce.ResolvedRoutine is { IsCreator: false, Kind: not RoutineKind.CommonRoutine } gMember)
        {
            Expression loweredObject = LowerExpression(expr: gmce.Object);
            if (gMember is { OwnerType: EntityTypeSymbol } &&
                gMember.MeType is not RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed } &&
                RoamedInnerEntity(t: loweredObject.ResolvedType) is { } receiverEntity)
            {
                loweredObject = ProjectRawInner(arg: loweredObject, targetEntity: receiverEntity);
            }

            if (!ReferenceEquals(objA: loweredObject, objB: gmce.Object))
            {
                gObject = loweredObject;
                gChanged = true;
            }
        }

        GenericMemberRoutineCallExpression loweredG = gChanged
            ? gmce with { Object = gObject, Arguments = gArgs }
            : gmce;
        if (gmce.ResolvedType is EntityTypeSymbol gEntity &&
            (IsMieliaRealmEntity(entity: gEntity) || !IsRvRealmRef(callee: gmce.Object)) &&
            !IsRevareEntity(entity: gEntity) && !AsksForRevareType(typeArguments: gmce.TypeArguments, entity: gEntity))
        {
            return WrapInRoam(inner: loweredG, entity: gEntity);
        }

        // A written creator called with explicit type arguments (`Memory[T](capacity: n)`) is typed by its
        // declared `Roamed[E]` return, but its body hands back the bare entity: wrap it once here, as the
        // CallExpression form does (WrapCallResultInRoam).
        if (gmce.ResolvedRoutine is { IsCreator: true } &&
            RoamedInnerEntity(t: gmce.ResolvedType) is { } createEntity &&
            !IsRvRealmRef(callee: gmce.Object))
        {
            loweredG.ResolvedType = createEntity;
            return WrapInRoam(inner: loweredG, entity: createEntity);
        }

        return loweredG;
    }

    // An entity handed to a parameter typed by a type parameter (`type_name(of: T)`) binds that parameter to the
    // handle, not to the bare entity: a Mielia entity is shared, so the routine gets one more holder of it. Bound
    // to the bare entity, the argument would have to give the entity up, which fails while another name holds it.
    // Left alone when the type parameter is also the routine's result (the caller then expects the bare entity).
    private CallExpression HandleBindsTypeParameter(CallExpression call, RoutineInfo routine)
    {
        if (routine.GenericDefinition is not { GenericParameters: { Count: > 0 } typeParameters } definition ||
            routine.TypeArguments is not { } typeArguments || typeArguments.Count != typeParameters.Count)
        {
            return call;
        }

        List<ParamInfo> written = BuildNonMeParams(routine: definition);
        List<TypeSymbol> bound = typeArguments.ToList();
        bool changed = false;
        int position = 0;
        foreach (Expression argument in call.Arguments)
        {
            ParamInfo? parameter = ResolveArgParam(a: argument, nonMe: written, posIdx: ref position);
            Expression value = argument is NamedArgumentExpression named ? named.Value : argument;
            int slot = parameter?.Type is GenericParameterTypeSymbol typed
                ? typeParameters.IndexOf(item: typed.Name)
                : -1;
            if (parameter?.Type is not GenericParameterTypeSymbol typeParameter || slot < 0 ||
                RoamedInnerEntity(t: value.ResolvedType) is not { } entity ||
                bound[index: slot] is not EntityTypeSymbol boundEntity || boundEntity.FullName != entity.FullName ||
                definition.ReturnType is GenericParameterTypeSymbol { } returned && returned.Name == typeParameter.Name)
            {
                continue;
            }

            bound[index: slot] = value.ResolvedType!;
            changed = true;
        }

        return changed
            ? call with
            {
                ResolvedRoutine = _registry.GetOrCreateRoutineResolution(genericDef: definition, typeArguments: bound)
            }
            : call;
    }

    // A tuple literal with its items lowered, or the tuple itself when none changed.
    private Expression LowerTupleItems(TupleLiteralExpression tuple)
    {
        List<Expression> items = tuple.Elements.Select(selector: LowerExpression).ToList();
        return items.Where(predicate: (item, i) => !ReferenceEquals(objA: item, objB: tuple.Elements[index: i])).Any()
            ? tuple with { Elements = items }
            : tuple;
    }

    // Rewrite each argument that lands in a BARE-entity parameter of `routine` from a Roamed handle to
    // `arg.raw_inner()` (the real entity pointer). Named args match by parameter name; positional args
    // map by order over the non-`me` parameters. Non-Roamed args and non-entity params are untouched.
    private static CallExpression ProjectRoamedArgsIntoBareParams(CallExpression call,
        RoutineInfo routine)
    {
        return ProjectRoamedArgs(arguments: call.Arguments, routine: routine) is { } projected
            ? call with { Arguments = projected }
            : call;
    }

    // The arguments with each Roamed one that lands in a bare-entity parameter projected, or null when none
    // does.
    private static List<Expression>? ProjectRoamedArgs(List<Expression> arguments, RoutineInfo routine)
    {
        List<ParamInfo> nonMe = BuildNonMeParams(routine: routine);

        bool changed = false;
        var newArgs = new List<Expression>(capacity: arguments.Count);
        int posIdx = 0;
        foreach (Expression a in arguments)
        {
            ParamInfo? param = ResolveArgParam(a: a, nonMe: nonMe, posIdx: ref posIdx);
            if (BareEntityOf(type: param?.Type) is { } entity)
            {
                // A bare entity parameter takes the entity over (a Revare routine's consuming parameter), so the
                // handle hands it over instead of lending it. A token parameter only borrows it.
                Expression projected = param!.Type is EntityTypeSymbol
                    ? HandOverInner(arg: a, targetEntity: entity)
                    : ProjectRawInner(arg: a, targetEntity: entity);
                newArgs.Add(item: projected);
                if (!ReferenceEquals(objA: projected, objB: a))
                {
                    changed = true;
                }
            }
            else
            {
                newArgs.Add(item: a);
            }
        }

        return changed
            ? newArgs
            : null;
    }

    // The bare entity a parameter takes: its own type, or the entity a `Viewing`/`Modifying` token over one
    // stands for (`eq(you: Viewing[List[T]])` reads the other list itself, not its handle).
    private static EntityTypeSymbol? BareEntityOf(TypeSymbol? type)
    {
        return type switch
        {
            EntityTypeSymbol entity => entity,
            RecordTypeSymbol { TypeArguments: [EntityTypeSymbol tokenEntity] } token
                when (token.GenericDefinition ?? token).BareName is RuntimeContract.Viewing
                    or RuntimeContract.Modifying => tokenEntity,
            _ => null
        };
    }

    // Builds the list of non-`me` parameters from a routine (the subset that call arguments map to).
    private static List<ParamInfo> BuildNonMeParams(RoutineInfo routine)
    {
        var nonMe = new List<ParamInfo>();
        foreach (ParamInfo p in routine.Parameters)
        {
            if (p.Name != "me")
            {
                nonMe.Add(item: p);
            }
        }

        return nonMe;
    }

    // Resolves which parameter an argument corresponds to — by name for NamedArgumentExpression,
    // positionally otherwise. Advances posIdx for positional arguments.
    private static ParamInfo? ResolveArgParam(Expression a, List<ParamInfo> nonMe,
        ref int posIdx)
    {
        if (a is NamedArgumentExpression named)
        {
            foreach (ParamInfo p in nonMe)
            {
                if (p.Name == named.Name)
                {
                    return p;
                }
            }

            return null;
        }

        ParamInfo? param = posIdx < nonMe.Count
            ? nonMe[index: posIdx]
            : null;
        posIdx++;
        return param;
    }

    // Wrap a Roamed-valued receiver/argument in `<value>.control()` : the inner bare entity, via the
    // Controlling marker-protocol deref (Roamed obeys Controlling[T]). A non-Roamed value (already a
    // bare entity, or a non-entity value) is returned unchanged. The access lock is applied around the
    // enclosing statement by RoamedLockBracketLoweringPass, which recognizes this control() coercion —
    // so reaching the inner through it stays serialized (unlike the old raw_inner, which was unlocked).
    // An argument for a parameter that takes the entity over: a handle made just for this call (`Roamed(from: x)`) is
    // not made at all and `x` goes in, and an existing handle gives its entity up (`release_inner`, which crashes
    // when another name still holds it). Lending the entity instead would let the handle free what the callee keeps.
    private static Expression HandOverInner(Expression arg, EntityTypeSymbol targetEntity)
    {
        Expression val = arg is NamedArgumentExpression na
            ? na.Value
            : arg;
        Expression handedOver;
        if (TryUnwrapRoamConstruction(expr: val, inner: out Expression? fresh) && fresh != null)
        {
            handedOver = fresh;
        }
        else if (IsRoamedType(t: val.ResolvedType))
        {
            handedOver = new CallExpression(
                Callee: new MemberExpression(Object: val,
                    MemberName: RuntimeContract.RoamedMemberRoutine.ReleaseInner,
                    Location: val.Location) { ResolvedType = targetEntity },
                Arguments: new List<Expression>(),
                Location: val.Location) { ResolvedType = targetEntity };
        }
        else
        {
            return arg;
        }

        return arg is NamedArgumentExpression named
            ? named with { Value = handedOver }
            : handedOver;
    }

    private static Expression ProjectRawInner(Expression arg, EntityTypeSymbol targetEntity)
    {
        Expression val = arg is NamedArgumentExpression na
            ? na.Value
            : arg;
        if (!IsRoamedType(t: val.ResolvedType))
        {
            return arg;
        }

        var inner = new CallExpression(
            Callee: new MemberExpression(Object: val,
                MemberName: RuntimeContract.Control,
                Location: val.Location) { ResolvedType = targetEntity },
            Arguments: new List<Expression>(),
            Location: val.Location) { ResolvedType = targetEntity };

        return arg is NamedArgumentExpression named
            ? named with { Value = inner }
            : inner;
    }

    // True if the type is a `Roamed[E]` handle (the standard library record's resolution).
    private static bool IsRoamedType(TypeSymbol? t)
    {
        return t is RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed };
    }

    // The bare entity `E` inside a `Roamed[E]` handle. Null when the type is not a Roamed handle over an
    // entity.
    private static EntityTypeSymbol? RoamedInnerEntity(TypeSymbol? t)
    {
        return t switch
        {
            RecordTypeSymbol
            {
                GenericDefinition.Name: RuntimeContract.Roamed,
                TypeArguments: [EntityTypeSymbol e]
            } => e,
            _ => null
        };
    }

    // A construction arg (a `NamedArgumentExpression` or bare value) whose value is a borrowed Roamed
    // reference must retain — it is stored into a Roamed field which the constructed entity now co-owns.
    private static Expression RetainConstructionArg(Expression arg)
    {
        if (arg is NamedArgumentExpression na)
        {
            Expression v = MaybeRoamCopy(expr: na.Value);
            return ReferenceEquals(objA: v, objB: na.Value)
                ? na
                : na with { Value = v };
        }

        return MaybeRoamCopy(expr: arg);
    }

    // A borrowed reference (identifier / field read) to a Roamed value in a COPY position (var-init or
    // assignment RHS) must retain — bump the biased refcount via `.roam()` — so the new binding owns its
    // own reference; otherwise the shared controller is released twice (double free). Fresh values (a
    // construct `E(...).roam()`, a call) are already owned and are left alone.
    private static Expression MaybeRoamCopy(Expression expr)
    {
        // The local a reassignment spilled its new value to already owns it and hands it over.
        if (expr is IdentifierExpression spill &&
            spill.Name.StartsWith(value: RuntimeContract.ReassignSpillPrefix, comparisonType: StringComparison.Ordinal))
        {
            return expr;
        }

        // The `.share()` copy verb retains the shared controller.
        if (expr is IdentifierExpression or MemberExpression && IsRoamedType(t: expr.ResolvedType))
        {
            TypeSymbol roamed = expr.ResolvedType!;
            // Copy a borrowed Roamed value by bumping its biased refcount via the RC copy verb `.share()`
            // (renamed from the old construction-masquerading `.roam()` — Roamed[T].share() is the real
            // same-strength co-owner mint).
            return new CallExpression(
                Callee: new MemberExpression(Object: expr,
                    MemberName: RuntimeContract.RefCount.Share,
                    Location: expr.Location) { ResolvedType = roamed },
                Arguments: new List<Expression>(),
                Location: expr.Location) { ResolvedType = roamed };
        }

        return expr;
    }

    // Wrap a bare-entity-valued expression in `<expr>.roam()`, retyped to Roamed[E].
    // An `RV::`-qualified construction/call deliberately opts OUT of the Mielia entity->Roamed
    // lowering: the realm tag reaches the bare Revare realm, so its bare-entity result must NOT be
    // `.roam()`-wrapped. This is what lets an MI wrapper entity hold a bare `RV::System.List` inside
    // without re-roaming it into a `Roamed[List]`. Mirrors TypeResolver.ResolveType's `Realm != "RV"`
    // gate on the type-annotation side; the realm survives on the construction callee's identifier
    // (Parser.Expressions parses `RV::System.List` into `IdentifierExpression { Realm = "RV" }`).
    // A Revare library entity (`RV::System.List`) keeps its single original in Mielia code, however it was
    // reached: by an `RV::` name or as what a routine hands back. An entity of a `.rvr` module the program imports is
    // held in Mielia code like a Mielia entity, by a shared handle.
    private bool IsRevareEntity(EntityTypeSymbol entity)
    {
        string? declaredIn = ((entity.GenericDefinition as EntityTypeSymbol) ?? entity).Location?.FileName;
        return Builder.Frontends.Languages.HasSourceExtension(fileName: declaredIn) &&
               Builder.Frontends.Languages.OfFile(fileName: declaredIn) == TypeModel.Enums.Language.Revare &&
               !IsRevareModuleFile(file: declaredIn);
    }

    /// <summary>Whether a Mielia slot naming <paramref name="entity"/> holds it through a handle: an entity of Mielia's
    /// realm, of a Mielia file, or of the standard library (a channel end). An entity of a Revare module the
    /// program imports keeps its single holder.</summary>
    private bool HeldThroughHandle(EntityTypeSymbol entity)
    {
        string? declaredIn = ((entity.GenericDefinition as EntityTypeSymbol) ?? entity).Location?.FileName;
        return IsMieliaRealmEntity(entity: entity) || !IsRevareEntity(entity: entity) ||
               declaredIn != null && IsStdlibPath(file: declaredIn);
    }

    // An entity of Mielia's own realm (`ME::System.List`) is always held through a handle, whichever world's value the
    // routine giving it back was called on (a Revare list's crossing `rf_list.to[List]()`).
    private static bool IsMieliaRealmEntity(EntityTypeSymbol entity)
    {
        return ((entity.GenericDefinition as EntityTypeSymbol) ?? entity).Realm != TypeModel.Realms.Shared;
    }

    // A call that names the Revare type it makes (`xs.to[RV::List]()`) hands back that world's value, which keeps
    // its single holder: wrapping it would hand a handle to code that expects the entity itself.
    private static bool AsksForRevareType(List<TypeExpression> typeArguments, EntityTypeSymbol entity)
    {
        string bareName = ((entity.GenericDefinition as EntityTypeSymbol) ?? entity).BareName;
        return entity.Realm == TypeModel.Realms.Shared && typeArguments.Any(predicate: t =>
            t.Realm == TypeModel.Realms.Shared &&
            (t.Name == bareName || t.Name.EndsWith(value: "." + bareName, comparisonType: StringComparison.Ordinal)));
    }

    private static bool IsRvRealmRef(Expression callee, RoutineInfo? routine = null)
    {
        return callee is IdentifierExpression { Realm: TypeModel.Realms.Shared } ||
               // A common routine called on a type written `RV::Name` hands back that world's value. Called on the
               // type as Mielia names it (`Random.from_entropy()`), it hands back a value Mielia holds by handle.
               callee is MemberExpression
               {
                   Object: IdentifierExpression { Realm: TypeModel.Realms.Shared } or
                   TypeExpression { Realm: TypeModel.Realms.Shared }
               } ||
               // A routine called on a Revare entity held as such (`RV::System.List`) hands back that
               // world's value too.
               routine is not { Kind: RoutineKind.CommonRoutine } && callee is MemberExpression
               {
                   Object.ResolvedType: EntityTypeSymbol { Realm: TypeModel.Realms.Shared }
               };
    }

    // Recognizes the `Roamed(from: X)` wrapper construction that <see cref="WrapInRoam"/> builds and
    // yields the inner (pre-roam) construction X. Used to peel a redundant roam off a `create` return.
    private static bool TryUnwrapRoamConstruction(Expression expr, out Expression? inner)
    {
        if (expr is CallExpression
            {
                LoweringKind: CallLoweringKind.WrapperConstruction,
                Callee: IdentifierExpression { Name: RuntimeContract.Roamed },
                Arguments: [NamedArgumentExpression { Name: "from", Value: { } from }]
            })
        {
            inner = from;
            return true;
        }

        inner = null;
        return false;
    }

    // A collection literal is built by its type's `from_literal`. A library written in this language makes the
    // handle there itself (the routine returns `Roamed[E]`), so the literal is only retyped to it. Otherwise
    // the literal is a bare entity and is wrapped like any construction.
    private Expression WrapLiteralInRoam(Expression inner, EntityTypeSymbol entity)
    {
        if (_registry.LookupMemberRoutine(type: entity, memberRoutineName: "from_literal")?.ReturnType is
            RecordTypeSymbol { GenericDefinition.Name: RuntimeContract.Roamed } handle)
        {
            inner.ResolvedType = handle;
            return inner;
        }

        return WrapInRoam(inner: inner, entity: entity);
    }

    // `handle.release_inner()`: the entity taken out of its only handle, which ends (Roamed[T].release_inner).
    private CallExpression ReleaseInner(Expression handle, EntityTypeSymbol entity)
    {
        return new CallExpression(
            Callee: new MemberExpression(Object: handle,
                MemberName: RuntimeContract.RoamedMemberRoutine.ReleaseInner,
                Location: handle.Location) { ResolvedType = entity },
            Arguments: new List<Expression>(),
            Location: handle.Location)
        {
            ResolvedType = entity,
            ResolvedRoutine = _registry.LookupMemberRoutineOverload(type: handle.ResolvedType!,
                memberRoutineName: RuntimeContract.RoamedMemberRoutine.ReleaseInner,
                argTypes: [])
        };
    }

    private CallExpression WrapInRoam(Expression inner, EntityTypeSymbol entity)
    {
        TypeSymbol roamed = _registry.GetOrCreateWrapperType(
            wrapperName: RuntimeContract.Roamed,
            innerType: entity,
            isReadOnly: false);
        // Build the resolved `Roamed[E](from: inner)` CONSTRUCTOR call (routes to `Roamed[T].create(from:T)`)
        // instead of the construction-masquerading `inner.roam()` — mirrors what the SA path produces for a
        // bare `Roamed(from: n)` (Calls.cs). `inner` is a FRESH entity rvalue (creator/literal/call), so it
        // moves into the handle with no `steal`. Callee is the type-name identifier; codegen constructs via
        // ConstructedType + ResolvedRoutine (see GenericCallLoweringPass wrapper-construction lowering).
        // Resolve the creator on the concrete `Roamed[E]` record instance: looked up on the wrapper symbol
        // it binds the generic definition's `Roamed.create(from:)`, which the emitter used to rebind.
        TypeSymbol creatorOwner = _registry.LookupType(name: RuntimeContract.Roamed) is
            { IsGenericDefinition: true } roamedDef
            ? _registry.GetOrCreateResolution(genericDef: roamedDef, typeArguments: [entity])
            : roamed;
        RoutineInfo? create = _registry.LookupCreatorOverload(type: creatorOwner, argTypes: [entity]);
        return new CallExpression(
            Callee:
            new IdentifierExpression(Name: RuntimeContract.Roamed, Location: inner.Location)
            {
                ResolvedType = roamed
            },
            Arguments:
            [new NamedArgumentExpression(Name: "from", Value: inner, Location: inner.Location)],
            Location: inner.Location)
        {
            LoweringKind = CallLoweringKind.WrapperConstruction,
            ConstructedType = roamed,
            ResolvedRoutine = create,
            ResolvedType = roamed
        };
    }
}
