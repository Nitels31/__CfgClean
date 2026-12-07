# CfgClean v3

Console utility that safely unflattens obfuscated C# code (control-flow flattening) and removes constant/dead
code. It targets decompiled KSP 1.12.5 code (Unity 2019.4, C# 7.3), but works with any C# 7.3.

## Project layout

```
CfgClean.sln                  # entry point for the IDE / dotnet build
Directory.Build.props         # redirects all build output to build/ (out-of-source)
assets/                       # en.json, uk.json, de.json, pl.json (UI translations, editable)
build/                        # generated: bin/ and obj/ (git-ignored)
src/                          # code only
  CfgClean.csproj
  Program.cs                  # CLI, file/folder picker, workers, report
  Localization.cs             # JSON translation loader (embedded -> lang/ -> %APPDATA%)
  Settings.cs                 # persisted language, cleaning defaults, Unity mode, filters
  SettingsDialog.cs           # the settings window (tabs: general, functions, Unity, performance, filters)
  Theme.cs                    # light/dark colors for the WinForms windows
  UnityDetector.cs            # Unity project auto-detection and .meta coverage
  Model.cs                    # Verdict / Decision
  ConstEval.cs                # constant expression evaluation
  RangeFold.cs                # value-range propagation for branch folding
  Rewriter.cs                 # basic syntactic transforms
  RewriterAdvanced.cs         # state machines, constant locals, proxies, folding
  RewriterCleanup.cs          # this./else/trailing-jump/goto/bool cleanup
  Diff.cs                     # unified diff for --diff
tests/
  samples/                    # manual test inputs (see tests/samples/README.md)
.gitignore
```

No generated `bin/`, `obj/` or `cleaned/` ever appears in the source tree.

## Quick start (Windows Explorer)

Run `CfgClean.exe` **with no arguments** (double-click):

1. A small window asks **what to clean**: `Single file...` or `Folder...`.
2. **Single file**: pick the `.cs` file, then where to save the cleaned file.
   **Folder**: pick the folder containing the code, then the destination folder.
3. In folder mode the tree is mirrored completely: changed `.cs` files are rewritten, every other file
   (`.asmdef`, `.json`, shaders, textures, etc.) is copied as-is. Service directories `.git`, `bin`, `obj` are skipped.
   In single-file mode only the chosen file is written.
4. When finished it shows a summary and the path to `_cfgclean_report.txt`; a machine-readable
   `_cfgclean_report.json` is written next to it (disable with `--no-json`).

Every dialog title states the step and what is expected. Source files are never modified.

Built executable: `build\CfgClean.exe`.

## Settings

The picker window has a **Settings...** button (or run `CfgClean.exe settings`). Settings are saved in
`%APPDATA%\CfgClean\settings.json` and reused on the next start:

| Setting | Values | Effect |
|---|---|---|
| Language | Auto (system), English, Ukrainian, German, Polish | all windows, console messages and the report |
| Theme | Light, Dark | colors of the picker and settings windows |
| Speed | Fast (unflatten only), Full | `Fast` only unwraps loops; `Full` runs the selected passes |
| Log detail | Off, Errors only, Normal, Verbose (each file) | what gets written to the console and `_cfgclean_report.txt` |
| Progress output | Every file, Every 100, Every 1000, Only at the end | how often the console prints a progress line |
| Show console window | on / off | hides the console in picker mode (the summary dialog still appears) |
| Output and reports | Verify / JSON / Diff / Compact / Copy unchanged | what the run writes besides the cleaned `.cs` files |
| Rewrite passes | State machines, Const folding, Const locals, Proxies, Readability cleanup, Range folding, Dead code | which transforms run at Full speed |
| Unity project | Auto-detect, Force Unity, Force not Unity | selects the Unity profile (see below) |
| Remove dead code in Unity | on / off | allow dead-code removal for detected Unity projects (off by default) |
| Threads / Timeout / Max file | numbers | performance limits (`Threads = 0` means auto) |
| Include / Exclude | glob list | only process (or skip) matching `.cs` paths |

The same options can be overridden for one CLI run with the flags below. Settings are not written by CLI runs —
only the Settings dialog saves them.

### Localization files

UI strings live in `assets/*.json` at the repository root and are copied next to the executable as
`lang/*.json` (`build\lang\`), as well as embedded into the assembly. Each file is a
small JSON document:

```json
{
  "_code": "uk",
  "_name": "Українська",
  "strings": { "common.ok": "OK", "settings.title": "Налаштування" }
}
```

The loader merges, in order: the embedded copy inside `CfgClean.exe`, `lang/<code>.json` next to the
executable, then `%APPDATA%\CfgClean\lang\<code>.json`. A translation can therefore be edited or overridden
without a rebuild; a malformed file is reported as `[LANG] ...` on stderr and the next source is used. Missing
keys fall back to English. Code, comments and this README stay in English.

### Unity projects

`--unity auto` (the default) treats a tree as a Unity project when it has a Unity marker
(`ProjectSettings/`, `Library/`, `Packages/manifest.json`, or `Assets/` under such a root) or when at least
95% of the entries have a sibling `.meta` file (minimum 5 entries), including single `.cs` files with a
`.cs.meta` sidecar. Detection prints `unity=on|off source=… meta=<with>/<total>` and is stored in both reports.

In the Unity profile:

- dead-code removal is **off** unless `--dead-code` (or the dialog option) enables it;
- `Library/`, `Temp/`, `Logs/`, `UserSettings/`, `MemoryCaptures/`, `Recordings/`, `Build/` and `Builds/` are
  skipped while collecting and mirroring files;
- `.meta` files and every asset are preserved — use `--copy-unchanged` so the output is a complete project.
  The folder picker always passes `--copy-unchanged`, and a warning is printed when a Unity run does not.

## Command line

```
dotnet run --project src/CfgClean.csproj -- analyze   <root> [options]
dotnet run --project src/CfgClean.csproj -- transform <root> [options]
dotnet run --project src/CfgClean.csproj -- validate  [root]
```

Or use the built exe directly:

```
build\CfgClean.exe transform <root> --out <dir>
build\CfgClean.exe transform File.cs --out-file cleaned.cs
```

Options:

| Option | Description |
|---|---|
| `--out <dir>` | output directory (default `.\cleaned`) |
| `--out-file <path>` | single-file mode: write the cleaned file to this exact path |
| `--threads <n>` | worker threads (default = CPU cores, max 16) |
| `--timeout <sec>` | per-file parse timeout (default 40) |
| `--max-mb <n>` | skip files larger than n MB (default 20) |
| `--copy-unchanged` | also copy unchanged files (full mirror) |
| `--fast` | only unflatten `while(true)/switch` (fastest) |
| `--proxy` / `--no-proxy` | inline trivial proxy methods (enabled by default) |
| `--const-locals` / `--no-const-locals` | constant local substitution |
| `--state-machine` / `--no-state-machine` | state-machine and loop unflattening |
| `--const-fold` / `--no-const-fold` | constant/boolean expression folding |
| `--cleanup` / `--no-cleanup` | readability cleanup (`this.`, `else`, goto, empty blocks) |
| `--range-fold` / `--no-range-fold` | value-range branch folding |
| `--dead-code` / `--no-dead-code` | force dead-code removal on / off (otherwise the Unity profile decides) |
| `--theme <light\|dark>` | theme of the picker/settings windows for this run |
| `--unity <auto\|on\|off>` | Unity detection for this run (`auto` is the default) |
| `--include <globs>` | only process matching `.cs` paths (comma separated, repeatable) |
| `--exclude <globs>` | skip matching `.cs` paths (comma separated, repeatable) |
| `--opportunities` | render and report what would change, but write no `.cs` files |
| `--diff` | write `_cfgclean_diff.txt` (unified diff of every changed file) |
| `--no-json` | do not write `_cfgclean_report.json` |
| `--no-verify-idempotent` | skip the automatic "second pass changes nothing" check |
| `--compact` | remove blank lines (contents of strings and comments are preserved) |
| `--lang <auto\|en\|uk\|de\|pl>` | UI language for this run |
| `--log <off\|errors\|normal\|verbose>` | log detail for this run |
| `--progress <1\|100\|1000\|0>` | console progress interval (`0` = only at the end) |
| `--no-console` | hide the console window in picker mode |

`analyze` and `opportunities` never write `.cs` files. `--opportunities` additionally renders the result so the
reported size is the real one. Pressing **Ctrl+C** stops scheduling new files, lets active files finish, and still
writes both reports.

For `analyze`/`validate` the report is written to `%TEMP%\cfgclean_report.txt`; for `transform` it goes to the
output directory (`_cfgclean_report.txt`). The project directory is never polluted.

## What gets transformed

### Safe (syntactic) transforms
- constant `if` / `?:` (`if (true) A else B` → `A`, `cond ? a : b` with a constant `cond`);
- a full integer constant calculator: `+ - * / % << >> & | ^ < > <= >=`, `==`, `!=`, unary operators,
  casts; division by zero and overflow are checked;
- `while (false)`, `do { … } while (false)` → a block (unless there is a `break/continue` bound to that loop);
- `switch` with a constant selector **outside** `while(true)` — replaced by its taken branch;
- dead code after `return/throw/break/continue/goto` (local functions and the targets of `goto` are preserved);
- empty `;`, `{}`, `else {}`, `if (cond) {}` with a side-effect-free condition;
- constant arithmetic on literals: `int x = (3 * 7) ^ 5;` → `int x = 16;` (int only, no overflow).

### Low-risk readability cleanup
- **redundant `this.`** is removed when no local/parameter anywhere in the member shadows the name. Invocations keep
  `this.` unless the method is declared in the same type, so an extension method like `this.Ext()` cannot stop binding;
- **`else` after a terminating branch**: `if (c) { … return; } else { … }` → `if (c) { … return; } { … }`
  (the block keeps declarations scoped);
- trailing `continue;` at the end of a loop body and trailing `return;` at the end of a `void` body are removed;
- `while (true) { …; break; }` and `while (true) { …; return/throw; }` are unwrapped when no `break/continue/goto`
  targets the loop. A real loop is left alone;
- a label nobody jumps to is dropped; `goto L;` immediately followed by `L:` is removed as a fall-through;
- `if (c) return true; return false;` → `return c;` (and the mirrored `return !(c);`), `!!b` → `b`, `b == true` → `b`,
  `b != false` → `b`. The multi-read forms (`!!b`, `b & b`) only apply to locals/parameters, never properties.

### Medium (conservative)
- **constant locals**: `int n = 5;` with no writes, no `ref/out`, no lambda captures and no shadowing → the value is
  substituted and the declaration removed. Field/type/named-argument names (`this.n`, `T x`, `F(n: …)`) are not touched;
- **constant fields**: `private const int K = 5;` uses inside the declaring type are replaced by `(5)`. The declaration is
  kept, and a name that is shadowed anywhere in the type is skipped entirely;
- **arithmetic identities**: `x + 0`, `x - 0`, `x | 0`, `x ^ 0`, `x << 0`, `x >> 0`, `x * 1`, `x / 1`, `x & -1` → `x`
  (only for `int`/`uint`/`long`/`ulong` locals, parameters and fields), and `x = x;` is removed;
- **value-range branch folding**: an `int` local/parameter is tracked through constant assignments, non-negative
  additions and branch merges. A guard implied by the surrounding guards is folded:
  `if (v >= 8) { v += 9; if (v >= 10) … }` loses the inner `if`. Upper bounds (`v <= 5`) work as well;
- **consecutive additions**: `v = v + 9; v = v + 11;` → `v = v + (20);` (non-negative deltas only);
- **trivial proxies** (enabled by default, `--no-proxy` to disable): `static int A(int x) => B(x);` → calls to `A(v)` are
  rewritten to `B(v)`; identity helpers like `static bool B(bool b) => b;` are inlined as well.

All passes repeat until nothing changes, so inlining `BP1 → BP2 → … → b` exposes the next constant condition and folds it.

### The main feature: state-machine simulation
Pattern

```csharp
int num = 0;
while (true) {
    switch (num) {
        case 0: /* … */ num = 1; continue;
        case 1: /* … */ return 42;
    }
    break;
}
```

is unrolled into straight-line code and the `num` variable disappears. Deterministic transitions
(`state = <constant>; continue;`) are followed. A **conditional transition** is supported when the state graph stays
acyclic and every path ends in `return`/`throw`:

```csharp
case 0: result = 1; state = flag ? 1 : 2; continue;
case 1: … return a;
case 2: … return b;
```

becomes `result = 1; if (flag) { … return a; } else { … return b; }` (`SafeStateMachineBranch`). Loops, re-entered
states, a state read before/after the loop, and states that share locals across sibling sections are **skipped** with
a matching verdict in the report. Unreachable states naturally disappear.

## Safety guarantees

- source files are never modified — writes go only to `--out`;
- a file is written only if both input and output parse as C# 7.3 without errors;
- after writing, every file is **read back from disk** and validated again;
- the declaration count and the `#if/#region` directive count are checked for invariance;
- nodes containing `#if/#region` are not transformed;
- dead code after `return/throw/break/continue/goto` is removed unless the Unity profile is active and
  `--dead-code` was not given (Unity's serialized/invoked members are not visible without a build);
- code with labels targeted by `goto` is not removed;
- after rendering, the output is parsed again and a fresh pass must report **zero** changes
  (`idempotent: checked=… nonIdempotent=0`); `--no-verify-idempotent` skips this check;
- `_cfgclean_report.txt`, `_cfgclean_report.json` and `_cfgclean_diff.txt` are never mirrored into the output;
- protection against escaping the output directory, skipping `<auto-generated>`, and a per-file transform limit;
- any doubt = `Skip...` in the report instead of a risky change.

## Limitations

There is no full semantic model (so the whole project never has to be built). Therefore:
- proxy inlining is enabled by default (`--no-proxy` disables it); it applies only under strict conditions:
  a unique method name, identical parameter/return types, a call within the same type, and pure call arguments for
  expression-body proxies;
- expression-body proxies may only contain parameters, literals, shifts and bitwise/comparison/logical operators —
  no arithmetic or casts — so moving them into a `checked { }` call site cannot change overflow behaviour;
- constant locals are substituted only for `int`/`bool`, constant fields only for `int`/`bool`, and only when there are no
  shadowing conflicts;
- value-range folding assumes that `int` arithmetic does not overflow. A value driven near `int.MaxValue` wraps in real
  code and could take the other branch; the transform is intended for ordinary-sized game values. Conditions with
  calls, properties or assignments are never folded, and a variable captured by a lambda or passed by `ref`/`out` is not
  tracked at all;
- `this.` removal is deliberately conservative: a name mentioned by any local/parameter anywhere in the member keeps
  the qualifier, and inherited members keep it too (extension-method safety);
- a conditional state machine duplicates a shared tail when both branches converge; the expansion is capped by a
  statement budget, and any cycle still falls back to `SkipStateMachineCycle`.

## Build

```
dotnet build CfgClean.sln -c Release
```

The executable is placed directly in `build/` (`build\CfgClean.exe`, with `build\lang\` next to it) and
intermediate files under `build/obj/` (see `Directory.Build.props`), never in `src/`.

## Tests

```
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out --copy-unchanged
dotnet run --project src/CfgClean.csproj -- validate samples_out
```

`tests/samples/README.md` describes what should change and what should stay the same.
