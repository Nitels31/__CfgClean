using System.Collections.Generic;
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
