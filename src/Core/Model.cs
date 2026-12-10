using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal enum Verdict
{
    None = 0,
    // ---- safe transforms ----
    SafeNoOp,
    SafeUnwrap,
    SafeStateMachine,
    SafeConstSwitch,
    SafeConstCondition,
    SafeConstTernary,
    SafeDoWhileFalse,
    SafeConstFold,
    SafeDeadCode,
    SafeEmpty,
    SafeConstLocal,
    SafeConstField,
    SafeIdentityFold,
    SafeRangeFold,
    SafeAddChain,
    SafeProxyInline,
    SafeThisRemoval,
    SafeBoolFold,
    SafeElseAfterExit,
    SafeTrailingContinue,
    SafeTrailingReturn,
    SafeWhileOnce,
    SafeGotoCleanup,
    SafeStateMachineBranch,
    SafeChainSplit,
    SafeMergeDecl,
    SafeRedundantCast,
    SafeUnusedMember,
    SafeSemanticConst,
    SafeHotCache,
    SafeHoist,
    SafeForeachFor,
    SafeAllocReduce,
    SafeStripDebugLog,
    SafeEmptyUnityCallback,
    SafeStripEditor,
    // ---- while(true) skips ----
    SkipNotSwitch,
    SkipVariable,
    SkipUnknownLabel,
    SkipLabelOrGoto,
    SkipInfinite,
    SkipComplexJump,
    SkipNoExit,
    SkipScope,
    SkipDirectives,
    // ---- state machine skips ----
    SkipStateMachineComplex,
    SkipStateMachineCycle,
    SkipStateMachineEntry,
    SkipStateMachineUse,
}

internal sealed class Decision
{
    public Verdict Verdict;
    public readonly List<StatementSyntax> Replacement = new List<StatementSyntax>();
    public bool WrapInBlock;
    public bool ConsumePrevious; // state machine: remove the "int state = <const>;" line before the loop
    public string? ConsumeLocal; // state machine: remove the declaration of this local (it may be earlier in the block)

    public static Decision Of(Verdict v) => new Decision { Verdict = v };
}

/// <summary>
/// Every switch that controls <c>CfgRewriter</c>, bundled into one object.
/// Previously the constructor took 24 positional <c>bool</c> parameters -
/// easy to transpose at a call site and impossible to extend without
/// touching every caller. The rewriter derives the effective sub-switches
/// (master && sub-toggle, fast-mode exclusions) from these raw values in
/// exactly one place, its constructor.
/// </summary>
internal sealed class TransformOptions
{
    public bool Advanced = true;
    public bool Fast;
    public bool Proxy = true;
    public bool ConstLocals = true;
    public bool DeadCode = true;
    public bool StateMachine = true;
    public bool ConstFolding = true;
    public bool Cleanup = true;
    public bool RangeFolding = true;
    public bool UnitySpecialDeadCode;
    public bool MergeDeclarations;

    // Granular sub-toggles under the ConstFolding / Cleanup masters.
    public bool ConstCondition = true;
    public bool ConstSwitch = true;
    public bool IdentityFold = true;
    public bool BoolFold = true;
    public bool ConstFields = true;
    public bool EmptyRemoval = true;
    public bool ThisRemoval = true;
    public bool ElseFlatten = true;
    public bool TrailingJumps = true;
    public bool GotoCleanup = true;
    public bool UnwrapLoops = true;

    // Unity-specific syntactic passes (opt-in).
    public bool StripDebugLog;
    public bool RemoveEmptyUnityCallbacks;

    /// <summary>Safety budget against runaway fixed-point loops (kept in the
    /// options so the engine depends neither on the CLI nor on globals).</summary>
    public int MaxTransformsPerFile = 500000;

    public string Eol = "\n";
    public CancellationToken CancellationToken;
    public Action<Verdict, SyntaxNode>? OnVerdict;
}
