# CfgClean v3

Console utility that safely unflattens obfuscated C# code (control-flow flattening) and removes constant/dead
code. It works with decompiled C# sources and has no required game-engine dependency (an optional Unity
profile only adjusts detection and defaults). It can parse any language version supported by the bundled
Roslyn (C# 6 through C# 14). C# 7.3 remains the default.

## Project layout

```
CfgClean.sln                  # entry point for the IDE / dotnet build (app, Core, tests)
Directory.Build.props         # redirects all build output to build/ (out-of-source); analyzers on
.github/workflows/build.yml   # CI: build + tests + sample smoke check (Windows)
assets/
  lang/                       # en.json, uk.json, de.json, pl.json (UI translations, editable)
build/                        # generated: exe/dlls, publish/, obj/ (git-ignored)
src/                          # the application (net10.0-windows, WinForms picker/dialog)
  CfgClean.csproj
  Properties/PublishProfiles/
    WinX64SingleFile.pubxml   # self-contained single-file publish profile
  App/                        # process entry point and persisted settings (Program is partial)
    Program.cs                # entry point, run orchestration, Options/run statistics
    Picker.cs                 # interactive file/folder picker windows
    CliParser.cs              # argument tables, usage text, --help/--version handling
    FileCollection.cs         # tree walk with service-dir pruning, glob filters
    Processing.cs             # per-file pipeline: parse, passes, render, guards, write
    TextProcessing.cs         # parse helpers, blank-line compaction, mirroring, paths
    SemanticGuard.cs          # differential CS0103/CS0117/... compilation guard
    Validation.cs             # read-back validation of written files
    ParallelRunner.cs         # worker pool with hung-file watchdog
    Reporting.cs              # console stats, text/JSON reports, logging
    Settings.cs               # persisted language, C# version, cleaning defaults, filters
  Core/                       # deobfuscation engine library (CfgClean.Core, plain net10.0)
    CfgClean.Core.csproj
    Model.cs                  # Verdict / Decision / TransformOptions
    ConstEval.cs              # constant expression evaluation
    RangeFold.cs              # value-range propagation for branch folding
    Rewriter.cs               # basic syntactic transforms
    RewriterAdvanced.cs       # state machines, constant locals, proxies, folding
    RewriterCleanup.cs        # this./else/trailing-jump/goto/bool cleanup
    SemanticDeep.cs           # Roslyn SemanticModel deep clean + runtime optimizations
    Support/                  # small cross-cutting helpers (no app dependencies)
      CSharpLanguage.cs       # C# language version names and Roslyn mapping
      UnityDetector.cs        # Unity project auto-detection and .meta coverage
      Diff.cs                 # multi-hunk unified diff for --diff
      AssignmentChainFlattener.cs # pre-parse lexer for deep assignment chains
      SourceTextReader.cs     # BOM-aware source reading with Latin1 fallback
  Ui/                         # WinForms presentation layer
    Localization.cs           # JSON translation loader (embedded -> lang/ -> %APPDATA%)
    SettingsDialog.cs         # the settings window (tabs: general, functions, project, performance, filters)
    Theme.cs                  # light/dark colors for the WinForms windows
tests/
  CfgClean.Tests/             # xUnit tests: engine units, CLI, samples end-to-end (dotnet test)
  samples/                    # manual/golden test inputs (see tests/samples/README.md)
.gitignore
.editorconfig
.gitattributes
```

No generated `bin/`, `obj/` or `cleaned/` ever appears in the source tree.

## Quick start (Windows Explorer)

Run `CfgClean.exe` **with no arguments** (double-click):

1. A small window asks **what to clean**: `Single file...` or `Folder...`.
2. **Single file**: pick the `.cs` file, then where to save the cleaned file.
   **Folder**: pick the folder containing the code, then the destination folder.
   In both modes, after the files are chosen the console asks `Is this a Unity project? [Y/N]:`
   (Enter = auto-detect). Answering `Y`/`N` selects the Unity profile for this run (see below);
   there is no Unity choice in Settings, because the user is asked directly.
3. In folder mode the tree is mirrored completely: changed `.cs` files are rewritten, every other file
   (`.asmdef`, `.json`, shaders, textures, `.meta`, etc.) is copied as-is. Service directories `.git`, `bin`, `obj`
   are skipped, and in a Unity project also `Library`, `Temp`, `Logs`, `UserSettings`, `MemoryCaptures`,
   `Recordings`, `Build` and `Builds`.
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
| Language | Auto (system), English, Ukrainian, German, Polish | language of the picker, settings and summary windows |
| C# version | 6, 7, 7.1, 7.2, 7.3, 8, 9, 10, 11, 12, 13, 14, latest, preview | parser/validator target language; default 7.3 |
| Special dead code in Unity | on / off | unreachable-statement removal for Unity projects, declarations/labels preserved (on by default) |
| Unity preset | Safe / Deep / Release / Preserve / Hot paths | bundle applied to Unity projects (see CLI `--unity-preset`); Safe is the default |
| Show file stage | on / off | print parse/passes/render/semantic/idempotent stage times per file in the console |
| Theme | Light, Dark | colors of the picker and settings windows |
| Speed | Fast (unflatten only), Full | `Fast` only unwraps loops; `Full` runs the selected passes |
| Log detail | Off, Errors only, Normal, Verbose (each file) | what gets written to the console and `_cfgclean_report.txt` |
| Progress output | Every file, Every 100, Every 1000, Only at the end | how often the console prints a progress line |
| Show console window | on / off | hides the console in picker mode (the summary dialog still appears) |
| Output and reports | Verify / JSON / Diff / Compact / Preserve formatting / Copy unchanged | what the run writes besides the cleaned `.cs` files; Preserve formatting keeps the input layout instead of normalizing the whole output |
| Rewrite passes | State machines, Const folding, Const locals, Proxies, Readability cleanup, Range folding, Dead code, Merge declarations, Semantic deep, Semantic check | which transforms run at Full speed |
| Threads / Timeout / Max file | numbers | performance limits (`Threads = 0` means auto) |
| Stage timeouts | seconds per stage, 0 = global | separate budgets for parse, passes, render, semantic guard, semantic deep, idempotency, final validation |
| C# documentation mode / preprocessor symbols | none/parse/diagnose, symbol list | XML comment handling and `#if` symbols passed to the parser |
| Protected members / types | name lists | semantic-deep never removes these members/types (in addition to Unity-mode protection) |
| Include / Exclude | glob list | only process (or skip) matching `.cs` paths |

The UI language only affects the windows. Console output, log lines and both reports are always in English,
independent of the selected language.

The same options can be overridden for one CLI run with the flags below. Settings are neither written nor
read by CLI runs (only the interactive picker uses the persisted dialog settings), so a scripted run always
starts from the documented defaults plus its own flags; only the Settings dialog saves them. Every control on the page has a tooltip describing it in the
selected UI language, section headers group related options, and the Reset button restores all
values to defaults (applied only when OK is pressed).

### Localization files

UI strings live in `assets/lang/*.json` at the repository root and are copied next to the executable as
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

In the picker, after the source and destination are chosen, the console asks
`Is this a Unity project? [Y/N]:` before anything is processed. `Y` forces the Unity profile, `N` disables
it, and Enter (or a hidden console) falls back to auto-detection. The CLI never asks: `--unity auto`
(the default) detects the project silently. `auto` treats a tree
as Unity when it has a Unity marker (`ProjectSettings/`, `Library/`, `Packages/manifest.json`, or `Assets/`
under such a root) or when at least 95% of the entries have a sibling `.meta` file (minimum 5 entries),
including single `.cs` files with a `.cs.meta` sidecar. Detection prints
`unity=on|off source=... meta=<with>/<total>` and is stored in both reports.

In the Unity profile:

- dead-code removal runs in **special** mode: only statements unreachable after a terminator are removed,
  and declarations/labels after a terminator are preserved. `--no-dead-code` (or unchecking the dialog option)
  turns it off; `--dead-code` forces the normal pass;
- `Library/`, `Temp/`, `Logs/`, `UserSettings/`, `MemoryCaptures/`, `Recordings/`, `Build/` and `Builds/` are
  skipped while collecting and mirroring files;
- `.meta` files and every asset are preserved - use `--copy-unchanged` so the output is a complete project.
  The folder picker always passes `--copy-unchanged`, and a warning is printed when a Unity run does not.

`--unity on` / `--unity off` (or `--unity-auto` / `--no-unity`) force the profile for one run.

On top of the profile, Unity runs understand the preset bundles and passes from the CLI table
(`--unity-preset`, `--strip-debug-log`, `--unity-remove-empty-callbacks`, `--unity-safe-deep`,
`--unity-protect-yaml`, `--unity-strip-editor`, `--unity-il2cpp`, `--unity-hotpaths`). With
`--semantic-deep`, identifiers found in `.unity`/`.prefab`/`.asset`/`.controller`/`.anim` YAML are
protected from member removal by default (UnityEvents and animation events call methods by name
from assets, not from C#); `--unity-safe-deep` re-enables unused-private-member removal under
those protections.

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
| `--semantic-check` / `--no-semantic-check` | differential semantic guard for new `CS0103`/`CS0131` errors (enabled by default) |
| `--state-machine` / `--no-state-machine` | state-machine and loop unflattening |
| `--const-fold` / `--no-const-fold` | constant/boolean expression folding |
| `--cleanup` / `--no-cleanup` | readability cleanup (`this.`, `else`, goto, empty blocks) |
| `--range-fold` / `--no-range-fold` | value-range branch folding |
| `--dead-code` / `--no-dead-code` | force dead-code removal on / off for this run |
| `--merge-declarations` / `--no-merge-declarations` | merge consecutive same-type local declarations into one (max 7 declarators; off by default) |
| `--semantic-deep` / `--no-semantic-deep` | SemanticModel deep clean: redundant casts, cross-type const values, unused private members (RAM-heavy; off by default) |
| `--[no-]const-condition`, `--[no-]const-switch`, `--[no-]identity-fold`, `--[no-]bool-fold`, `--[no-]const-fields`, `--[no-]empty-removal`, `--[no-]this-removal`, `--[no-]else-flatten`, `--[no-]trailing-jumps`, `--[no-]goto-cleanup`, `--[no-]unwrap-loops` | granular sub-passes under the Const folding / Readability / State machine masters |
| `--timeout-parse`, `--timeout-passes`, `--timeout-render`, `--timeout-semantic`, `--timeout-deep`, `--timeout-idempotent`, `--timeout-validate` `<sec>` | per-stage time budget in seconds (0 = global timeout) |
| `--csharp-docmode <none\|parse\|diagnose>`, `--csharp-symbols <list>`, `--protected-members <list>`, `--protected-types <list>` | detailed C# parse options (documentation comments, `#if` symbols) and semantic-deep exclusions |
| `--hot-path-cache`, `--hoist-invariants`, `--foreach-to-for`, `--reduce-allocations` (with `--no-` forms) | runtime optimizations of the cleaned code (off by default; semantic-deep required) |
| `--theme <light\|dark>` | theme of the picker/settings windows for this run |
| `--csharp <version>` | parser target: `6`, `7`, `7.1`, `7.2`, `7.3`, `8`, `9`, `10`, `11`, `12`, `13`, `14`, `latest`, `preview` (default `7.3`) |
| `--unity <auto\|on\|off>` | Unity profile: auto-detect (default), force on, force off (`--unity-auto` / `--no-unity` also work) |
| `--unity-preset <safe\|deep\|release\|preserve\|hotpaths>` | Unity preset bundle (implies `--unity on`): `deep` = semantic-deep; `hotpaths` = deep + hot-path cache + hoisting; `release` = deep + debug-log stripping + empty-callback removal; `preserve` = preserve formatting + copy-unchanged. Flags given after it still win |
| `--strip-debug-log` / `--no-strip-debug-log` | remove `Debug.Log*` statements whose arguments are pure |
| `--unity-remove-empty-callbacks` | remove empty Unity lifecycle methods (`Awake`, `Update`, …) on `MonoBehaviour`/`ScriptableObject` types |
| `--unity-safe-deep` | allow semantic-deep to remove unused private members in Unity projects (under lifecycle/attribute/YAML protections) |
| `--unity-protect-yaml` / `--no-unity-protect-yaml` | scan `.unity/.prefab/.asset/.controller/.anim` YAML for member names and protect them from semantic-deep (on by default in Unity runs) |
| `--unity-strip-editor` | strip `UnityEditor` usings and `#if UNITY_EDITOR` regions (keeping `#else` branches); a pre-parse pass, off by default |
| `--unity-il2cpp` | skip IL2CPP/DummyDll stub files (≥90% empty method bodies) |
| `--unity-hotpaths` | shorthand for `--semantic-deep --hot-path-cache --hoist-invariants` |
| `--include <globs>` | only process matching `.cs` paths (comma separated, repeatable) |
| `--exclude <globs>` | skip matching `.cs` paths (comma separated, repeatable) |
| `--opportunities` | render and report what would change, but write no `.cs` files |
| `--diff` | write `_cfgclean_diff.txt` (unified diff of every changed file) |
| `--no-json` | do not write `_cfgclean_report.json` |
| `--no-verify-idempotent` | skip the automatic "second pass changes nothing" check |
| `--compact` | remove blank lines (contents of strings and comments are preserved) |
| `--preserve-formatting` / `--no-preserve-formatting` | keep the input file's formatting instead of normalizing the whole output (`--normalize-whitespace` is the inverse) |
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
- chained assignments of plain identifiers: `a = (b = (c = expr));` → `c = expr; b = c; a = b;`
  (same right-to-left order and conversions, distinct names only);
- merging consecutive same-type local declarations (optional, `--merge-declarations`, off by default):
  `int a = Foo(); int b = Bar();` → `int a = Foo(), b = Bar();`, at most 7 declarators per declaration;
  const/var declarations, constant int/bool initializers and groups whose initializers reference
  each other are never merged;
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
  (only for `long` locals/parameters/fields and `int` ones with an `int` literal, so the static type never
  changes), and `x = x;` is removed;
- **value-range branch folding**: an `int` local/parameter is tracked through constant assignments, non-negative
  additions and branch merges. A guard implied by the surrounding guards is folded when the known range is
  carried through the intervening additions without any chance of wrapping past `int.MaxValue`:
  `if (v <= 5) { v += 2; if (v <= 10) … }` loses the inner `if`, while a lone lower bound
  (`if (v >= 8) { v += 9; if (v >= 10) … }`) does not, because `v` near `int.MaxValue` would wrap;
- **consecutive additions**: `v = v + 9; v = v + 11;` → `v = v + (20);` (non-negative deltas only);
- **trivial proxies** (enabled by default, `--no-proxy` to disable): `static int A(int x) => B(x);` → calls to `A(v)` are
  rewritten to `B(v)`; identity helpers like `static bool B(bool b) => b;` are inlined as well;
- **semantic deep clean** (optional, `--semantic-deep`, RAM-heavy): binds the file with a Roslyn
  `SemanticModel` and cuts what syntax alone cannot prove - casts to the expression's own type
  (`(int)x` → `x`), const references replaced by literals of the same type (`Consts.Answer` → `42`),
  and private methods/fields with zero references in the file. Unity lifecycle names, attributed
  members, `[Serializable]` fields, partial-type members and names occurring in string literals
  are never removed; in Unity mode unused-member removal is disabled entirely (the engine invokes
  members by name), while casts and const replacement still apply; the differential semantic guard
  still vets the result.
- **runtime optimizations** (optional, all off by default, need semantic-deep): cache repeated
  expensive Unity expressions (`transform`, `GetComponent`, `Camera.main`) in locals on straight-line
  code, hoist loop-invariant member reads out of `for` loops, convert `foreach` over arrays/Lists to
  indexed `for`, and replace `Count()` / `string.ToString()` / single-placeholder `string.Format`
  allocation patterns.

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
- a file is written only if both input and output parse as the selected C# version without errors;
- when a transform can remove or rewrite a declaration (constant locals/fields, state machines, proxies), the
  original and the rewritten tree are compiled against the same framework references and the output is rejected if
  it introduces a new `CS0103`, `CS0117`, `CS0128`, `CS0131` or `CS0229` error (`--no-semantic-check` skips this);
- after writing, every file is **read back from disk** and validated again;
- the declaration count and the `#if/#region` directive count are checked for invariance;
- nodes containing `#if/#region` are not transformed;
- dead code after `return/throw/break/continue/goto` is removed unless `--no-dead-code` is given;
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
- body-based proxy inlining requires built-in parameter and return types and inserts the original implicit
  parameter/return conversions as explicit casts, so `static long F(int x) => x + 1;` stays `long` at the call site;
- constant locals are substituted only for `int`/`bool`, constant fields only for `int`/`bool`, and only when there are no
  shadowing conflicts;
- value-range folding never shifts a range by a non-negative constant unless the whole known range provably
  cannot wrap past `int.MaxValue`; a lone lower bound therefore does not justify folding after `v += c`.
  Conditions with calls, properties or assignments are never folded, and a variable captured by a lambda or
  passed by `ref`/`out` is not tracked at all;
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

For a distributable single file (self-contained, no .NET runtime prerequisite; the languages are
embedded, so the loose `lang/` folder is optional):

```
dotnet publish src/CfgClean.csproj -p:PublishProfile=WinX64SingleFile
rem produces build\publish\CfgClean.exe
```

`CfgClean.exe --help` and `CfgClean.exe --version` work in every mode; unknown options, missing
values and bad numbers are reported by name (exit code 1) instead of falling back to generic usage.

## Tests

Automated tests (xUnit; engine unit tests, CLI surface, end-to-end runs over the sample corpus
including validate + second-run idempotency, localization key parity):

```
dotnet test CfgClean.sln -c Release
```

The same checks run in CI (`.github/workflows/build.yml`, Windows) plus a sample smoke check.
Manual sample inputs and their expected outcomes are described in `tests/samples/README.md`:

```
dotnet run --project src/CfgClean.csproj -- transform tests/samples --out samples_out --copy-unchanged
dotnet run --project src/CfgClean.csproj -- validate samples_out
```
