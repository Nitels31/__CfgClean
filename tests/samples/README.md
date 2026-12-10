# CfgClean test inputs

These files are a manual test corpus. They live outside `src/`, so they are not part of the build.

## Running through the GUI

1. Start `build\CfgClean.exe` with no arguments.
2. Pick `Single file...` to clean one `.cs` file, or `Folder...` to process a whole tree.
   - Single file: choose the input file, then where to save the cleaned file.
   - Folder: choose the source folder, then the destination folder.
3. The tool rewrites changed `.cs` files and copies the rest (folder mode).

The picker's **Settings...** button changes the interface language (Auto / English / Ukrainian / German / Polish),
the C# parser version, the log detail, the console progress interval, whether the console window is shown, the
transform defaults, performance limits and include/exclude filters. The same values are available from the CLI as
`--lang`, `--csharp`, `--log`, `--progress`, `--no-console`, `--dead-code`/`--no-dead-code`, `--include` and
`--exclude`; individual transforms can be toggled with `--fast`, `--[no-]proxy`, `--no-const-locals`, `--diff`,
`--compact`, `--json`/`--no-json` and `--verify-idempotent`/`--no-verify-idempotent`.

The UI language only affects the windows; console output, logs and reports are always English.

The translations themselves are plain JSON files in `assets/lang/` at the repository root (copied next to the exe as
`lang/*.json` and embedded into the assembly).
Editing one does not require a rebuild: restart the tool, or use `--lang` to pick another file. An override can be
placed in `%APPDATA%\CfgClean\lang\`; a broken file prints a `[LANG]` warning and the embedded copy is used.

The input files in `tests\samples` are never modified.

## Running from the command line

```
dotnet run --project src/CfgClean.csproj -- analyze   tests/samples
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out --copy-unchanged
dotnet run --project src/CfgClean.csproj -- validate  samples_out
```

## What is being checked

### `DecompiledSample.cs` - positive and negative cases

Should be transformed:
- `FlattenMe` — a deterministic state machine (even when other locals sit between `int state` and the loop);
- `Conditional` — an acyclic conditional transition (`state = flag ? 1 : 2` or `if/else state = …`) is structured into `if/else`;
- `ConstIf`, `ConstTernary`, `ConstSwitch`, `Dead`, `EmptyLoops`, `ConstLocals`;
- `VarConst`, `BoolLoop`, `LocalSwitch` (see `SafetyEdge.cs`).

Should remain unchanged:
- `RealLoop` — `while(true)` with a `switch` on a variable;
- `DoContinue` — `do/while(false)` with `continue`;
- `WithGoto` — a label targeted by `goto`;
- `NameOfLocal` — `nameof(n)`;
- `Captured` — captured by a lambda;
- `RefUse` — `ref`;
- `NonLeadingSwitch` — a `switch` not at the start of `while(true)`.

### `CleanupPatterns.cs` — readability transforms

Should be transformed:
- `IsPositive` / `IsNegative` → `return value > 0;` / `return !(value < 0);`;
- `WithThis` → `return _field + local;` (no shadowing);
- `LoopOnce` / `LoopReturn` — single-pass `while(true)` disappears;
- `TrailingContinue` — the trailing `continue` disappears;
- `ElseAfterReturn` — the `else` is flattened after `return`;
- `GotoFallthrough` — `goto next; next:` collapses to plain fall-through;
- `Machine` / `MachineIfElse` — conditional state transitions become `if/else`;
- `MachineNested` — two-level conditional transitions become nested `if/else`.

Should remain unchanged:
- `GotoKept` — its label is reached from inside an `if`, so the `goto` stays.

### `CleanupGuards.cs` — negative cases for the cleanup pass

Must stay:
- `this.Twice(x)` — an extension method; removing `this.` would stop it binding;
- `this.value` — the parameter `value` shadows the field;
- `continue` inside a nested `if` (`KeepContinue`);
- the real `while(true)` loop in `RealLoop`;
- `goto done` in `KeepLabel` (the label is targeted).

May be transformed:
- `DoubleNegation` — `!!flag` → `flag` (a known bool parameter).

### `SafetyEdge.cs` — protection against false transforms

Should remain:
- a local that is reassigned / incremented / passed via `out`;
- a state machine with a loop, with the state read before/after the loop;
- `int` overflow (not folded);
- a label after `return` that is targeted by `goto`;
- an instance (non-`static`) proxy;
- a local captured by a lambda.

Should be transformed:
- a state machine where other locals sit between the state declaration and the loop;
- a `switch` with a constant selector that contains a local variable;
- `var n = 42; return n * 2;` → `return 84;`;
- `bool run = false; while (run) ...` → the loop disappears;
- `int k = 2; switch (k) ...` → the taken branch.

### `MemberNames.cs` — colliding field/type names

A local variable must not replace:
- `this.n` (a field name) → stays `this.n`;
- a named-argument name `F(n: ...)`;
- a type name `T x = ...`.

The local's value is still substituted: `this.n + n` → `this.n + (5)`.

### `RangeGuards.cs` — value-range branch folding

A local/parameter can be tracked through simple assignments, so guards implied by earlier guards are folded — but only when a positive shift provably cannot wrap past `int.MaxValue`:

- `if (v <= 5) { v = v + 2; if (v <= 10) ... }` → folded (the upper bound +2 cannot wrap);
- `if (v >= 8) { v = v + 9; if (v >= 10) ... }` → **stays**: with no upper bound, `v == int.MaxValue` would wrap negative after `+= 9`, so the inner guard is not implied;
- both branches of an `if` may merge their ranges: if every branch leaves `v > 50`, the next test folds;
- consecutive additions are merged: `v = v + 9; v = v + 11;` → `v = v + (20);`.

Must stay (the tool must not guess):
- `v = v + 1` when the next threshold needs +2;
- a loop that writes `v` (the range is forgotten);
- `v--` (subtraction does not raise the lower bound);
- a variable captured by a lambda or passed by `ref`/`out`;
- a condition containing a property/method call — dropping it would drop a side effect.

### `SoundnessEdge.cs` — regressions for unsound folds

Every case here must keep its meaning:

- `EmptyThen` may become `if (!c) { r = 7; }`, never an unconditional `r = 7;`;
- `UnsignedBits` / `UnsignedSub` must stay: `~0u` is `4294967295u` and `0u - 1u` wraps to `4294967295u`;
- `IntOverflow` may lose the const local, but the `if` must not be folded: `k + 1` wraps at runtime;
- `ThrowingCondition` must stay: the condition can throw (division by zero);
- `PropertySideEffect` must stay: a property getter has side effects;
- `FloatChain` must stay unmerged: `(d + 1) + 2` is not always `d + 3` for `double`.

### `RegressionCritical.cs` — crashes, wrong code and lost types

Cases added while fixing the soundness pass:

- `NeverReturns` keeps the empty `while (true)` (removing it turns non-termination into a return);
- `TupleDeconstruction` must forget the old range after `(a, b) = …`;
- `TupleTarget` keeps the deconstruction targets as writes;
- `GotoLabel` must not replace the `goto` target with the constant local of the same name;
- `VarChar` / `VarShort` must not substitute a `var` whose inferred type is `char`/`short` with an `int` literal;
- `IdentityUInt` must keep `x & -1`, which promotes `uint` to `long`;
- `ProxyConversion` must keep the proxy's `int` → `long` return conversion;
- `OperatorSideEffect` must keep the empty `if`: user-defined `==` may have side effects;
- `StateSelfRef` must not unroll a state machine whose transition condition reads the state local.

### `Ultra_test.cs` — proxy chains, const fields and the cursed sandwich

A larger synthetic sample (≈83 KB, 2185 lines) with `BP1..BP20` / `IP1..IP20` / `VP1..VP10` proxy chains, `K0..K100`
constant fields, dead code and deeply nested `if/else` guards.

Expected after a normal `transform` (proxy inlining is on by default):
- proxy chains collapse (`BP1(true)` → `true`, `IP1(r)` → `r`, `VP1()` disappears);
- `K0..K100` are substituted, so `K1 != K2` and similar comparisons fold;
- the nested `if` sandwich in `Main` becomes straight-line `r = r + S1(r); …`;
- in each `S1..S20` the proxy-wrapped guards collapse to plain comparisons, but the
  nested guards themselves stay: `v` is a runtime parameter bounded only from below,
  so `v += c` could wrap past `int.MaxValue` and the inner guards are not provably
  implied (value-range folding is deliberately conservative there);
- dead code after `return` is removed.

The outermost `if (v >= N)` of every `S` method stays: `v` is a runtime parameter, so the first branch really is
conditional. Removing it would change behaviour.

Result for the current sample: 83.2 KB → 42.3 KB (about 49% smaller), still valid under the selected parser (default 7.3).

## Verification helpers

```
# what would change, without writing any .cs file
dotnet run --project src/CfgClean.csproj -- transform tests/samples --opportunities

# full run + unified diff + idempotency check
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out --copy-unchanged --diff

# additionally strip blank lines (a blank line inside a verbatim string is preserved)
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out --compact

# the second run must report changed=0 written=0
dotnet run --project src/CfgClean.csproj -- transform samples_out --out samples_out2

# only a subset of the tree
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out \
    --include "**/Cleanup*.cs" --exclude "**/Ultra_test.cs"
```

`_cfgclean_report.json` contains per-verdict counts, timing, skip reasons and the top-20 reductions.
`_cfgclean_report.txt` and `_cfgclean_diff.txt` are never mirrored into the output tree.


