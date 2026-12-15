# Regression suite

```powershell
# from work/companion
dotnet test tests
```

Requires the .NET 9 SDK. The suite never starts the game and never touches Steam; it reads the shipped
binaries as data. **105 cases in 17 test classes** (0 failed, 0 skipped in the final 2.3.0 gate run on 2026-12-15; ledger 37/37).

## What it checks

| Test class | Cases | What it pins down | Needs |
|------------|-------|-------------------|-------|
| `BreakpointRegressionTests` | 12 | The shipped `sts2_lan_connect` **0.6.4** DLL has no unresolvable member references against the installed game **except** the two documented 0.115 ABI shifts (`CardModel::UpgradeInternal`, `RunHistoryUtilities::CreateRunHistoryEntry`). A break is tolerated only when the game declares the new signature, no longer declares the old one, and the matching companion fix is registered and built in the patch DLL — never by name alone. The six breaks 0.6.3 had are still asserted gone, so an upstream regression re-opens the old fix. Also proves the generic-instantiation entries are probe artefacts. | game + official 0.6.4 DLL + built patch |
| `GameApiShapeTests` | 9 | What 0.113 actually changed, read from `sts2.dll` metadata: the six old shapes are gone and the new ones are present. Game-side facts only — no remaining fix binds to them. | game |
| `BuiltPatchTests` | 2 | The patch DLL itself resolves completely against the installed game and declares `[ModInitializer("Init")]`; the built DLL is not older than its newest source. | built patch (+ game for the scan) |
| `GameOverLayoutTests` | 12 | The pure geometry of `GameOverLayout.cs` (linked-compiled, i.e. the shipping file): injected rects stay inside both viewports, never overlap, the two buttons keep a 16 px gap, the caption follows the button, and the client layout has no button. This is the only class that runs everywhere. | nothing |
| `ReleasePackageTests` | 14 | The Workshop workspace is uploadable: `image.png` is a square PNG under 1 MiB, `workshop.json` is valid and depends on item `3749766330`, `content/` holds only this project's files, the packaged DLL is byte-identical to the current build, **the release zip in `dist/` is byte-identical to `content/`**, and the documentation set is complete. | nothing; 5 cases call `Assert.Skip` when `image.png` / `content/` / `dist/` / the upstream licence is missing |
| `TailRosterContractTests` | 4 | The tail-roster epoch reset (`TailRoster`) contract against the shipped **0.6.4** binary: the five reflection anchors the reset depends on. | game + official 0.6.4 DLL |
| `RosterEpochRegressionTests` | 4 | Why the roster must be rebaselined: an authority that accepted the old epoch rejects the new one, `Reset` makes the next epoch acceptable again, repeating the bytes still passes, and the host peer id survives the reset. Drives the real host types with the real serializers. | game + official 0.6.4 DLL |
| `FixRegistryTests` | 1 | The **inventory** of repairs: `CompatFixes.Build()` yields exactly the expected **20** ids in the expected order (so deleting a line cannot stay green). | nothing (source-level) |
| `GameDependentCoverageTests` | 1 | The anti-false-green gate: fails when an input that makes one of the 37 game-dependent cases skip is missing, and fails when the cases that ran are not exactly the expected list — naming the ones that are missing or unexpected, so a green run always means they executed. | nothing (probes the inputs) |
| `PoolAddressLogicTests` | 2 | The two pure helpers behind the pool's room key and its "same version" filter: address equality ignores case and a trailing slash only, and a version key ignores a leading `v` and surrounding space only. | game + built patch |
| `ChatGestureRegressionTests` | 9 | The phone tap rule (400 ms / 16 px, drag never a tap, no elapsed-time escape — a hold past 5 s is still a long press); the invite meta prefix applies that gate before the join question and before the copy; touch tracking records hold and travel and gives the gesture to the first finger (a second finger cancels it; a new press with the same index, or an old gesture past 5 s, replaces a lost-release leftover); the hint repair drives hover every `RefreshFromSource` from `viewport.GuiGetHoveredControl()` + an `IsUnder` parent walk into the host's `SetPanelHovered(bool)` only when the host has no native hover (Stop rows / buttons count); the copy flash keeps the original colour; invite-join carries the switch / lease guards, the token-filtered cancellation message, the post-await cancellation checks and the settings-field refresh; busy confirm and missing join anchors are not silent; the chat/hint anchors still resolve on the official 0.6.4 host. | built patch + game; the anchor case also the official 0.6.4 DLL; some checks are source scans |
| `CreateGuardBypassTests` | 14 | The create-guard decision helpers: 7 rows for "only applies=true + status=block is taken over", 4 rows for the 0.6.4 legacy default-protocol rule, all 16 combinations of the four concurrency signals yield the bypass (`GuardBypassMustYield`), one case that the new Create-scope guard anchors are captured on both real host binaries, and one source-order test that the JOIN gate sits after the lease / non-pooled early returns and before the same-server early return (`TheGuardBypassGateComesBeforeTheSameServerEarlyReturnInBeginJoinPrefix`). | built patch + game; the anchor case also the 0.6.4 and 0.6.5-alpha.1 host DLLs |
| `Game0115CompatTests` | 5 | The built patch binds neither changed game signature (`UpgradeInternal` / `CreateRunHistoryEntry` / `GetDreadStreak`) directly; the breakpoint tolerance stays conditional on the new game signature, the old one being absent, the declaring type and failure kind matching, and the compat fix being registered and built — not a name whitelist; the 0.115 safe-abandon flow reads the Dread streak before `UpdateProgress` (`read → update → history`) while the legacy four-parameter branch never reads it. These 5 are in the 37-name ledger. | built patch + game |
| `PoolRefreshCoreTests` | 7 | The pure decisions: a manual refresh fetches cooling servers while an automatic round skips them; an all-cooling round is never a success; the failure streak resets only on success; the manual receipt text names servers / rooms / silent servers; the configured tokens go only to the server the config points at; a sealed round accepts nothing more; a successful round clears the failure streak before `RebuildRoomStage` / `UpdateHealthIndicator` read it (source-order assertion, no later reset). | game + built patch |
| `PoolServerCatalogTests` | 3 | 0 ms latency is stored from a `/rooms` answer and from a metrics probe; a failed `/rooms` fetch drops the old room sample and probe stamp so the next create decision re-probes; only a real `/peers/metrics` answer restores the guard. | game + built patch |
| `Protocol065CompatibilityTests` | 4 | The 0.6.5 effective-protocol rule (explicit selectable choice wins, otherwise the availability default, none when nothing is available); PoolAnchors capture the legacy getter on 0.6.4 and the availability API on 0.6.5; `new-protocol-only` recognises availability mode and does not force a choice; the availability record has the probed shape. | game + built patch + 0.6.4 and 0.6.5-alpha.1 host DLLs |
| `RosterRebaseline065Tests` | 2 | Drives the Accept prefix against the real 0.6.5 authority: with the verified-departure gate, `someoneGone` steps aside and the host gate decides (reject without evidence, accept with it), while revision gap and repeated mutation still re-baseline; a host without the gate keeps the old `someoneGone` behaviour. | game + built patch + 0.6.4 and 0.6.5-alpha.1 host DLLs |

## Missing inputs: skipped *and* reported

`GameDependentCoverageTests` is the reason a missing input can no longer be silent. 37 of the
cases need the game DLL, an official LAN Connect DLL or the built patch, and 5 more in `ReleasePackageTests`
need the packaging workspace, a release zip or the upstream licence; all of them call `Assert.Skip` when their input is absent, and a
skip still exits 0, so a green run on a machine without them used to prove nothing. The gate:

* checks every input that can trigger one of those skips and **fails**, listing the missing inputs, when any of
  them is absent;
* compares the game-dependent cases that actually reached their assertions in this run (`TestRunLedger`, one
  entry per case including each theory row) with `TestRunLedger.ExpectedGameDependentTests`, and names the cases
  that are missing or unexpected. A bare count could not say which case went missing, or tell a new case from a
  skipped one. The fact may run before the cases it counts, so it waits for them (bounded at 60 s) instead of
  asserting the runner's order.

The ledger grew from 32 to **37** names when `Game0115CompatTests` (5 cases) was wired in. The other newer
classes (`PoolRefreshCoreTests / PoolServerCatalogTests / ChatGestureRegressionTests / CreateGuardBypassTests /
Protocol065CompatibilityTests / RosterRebaseline065Tests`) are **not** in that ledger. Several of them call
`Assert.Skip` when the built patch, the game, or the optional 0.6.5-alpha.1 host DLL is missing; the final gate
run had every input and ran 105/105.

Set `STS2_ALLOW_MISSING_GAME_INPUTS=1` to downgrade a missing input to a skip (for a developer
without the game). The skip message still lists every missing input, so the exception is never silent.

| Variable | Default | Meaning |
|----------|---------|---------|
| `STS2_GAME_DATA_DIR` | auto-detected Steam libraries | folder containing `sts2.dll` |
| `STS2_LAN_CONNECT_DLL` | the 0.6.4 bundle under `../lobby/upstream-064/src/*/releases/...` | official DLL (0.6.3 is out of support since 2.0.0, so this slot resolves to 0.6.4 too) |
| `STS2_LAN_CONNECT_064_DLL` | `../lobby/upstream-064/src/*/releases/sts2_lan_connect/sts2_lan_connect.dll` | official 0.6.4 DLL (the build this mod requires) |
| `STS2_LAN_CONNECT_065_DLL` | `../lobby/upstream-065/release/sts2_lan_connect/sts2_lan_connect.dll` | optional 0.6.5-alpha.1 DLL for the dual-host capability / roster tests |
| `STS2_COMPANION_ROOT` | two levels above this file | companion project root |
| `STS2_PACKAGING_DIR` | `<companion>/packaging` | Workshop workspace to validate |
| `STS2_ALLOW_MISSING_GAME_INPUTS` | unset | `1` turns a missing game/build input into a skip instead of a failure |

A file that *is* present but wrong (a different official build, a stale DLL in `content/`, a stale zip in
`dist/`) fails loudly: those are the mistakes the suite exists to catch.

## Source-level assertions, and what they cannot prove

`FixRegistryTests` reads the patch's **source**; it does not build or run it. It can prove that a repair
was not deleted, renamed or reordered. `TailRosterContractTests` goes one step further and reflects over
the shipped 0.6.4 binary, but it only reads metadata — no member is invoked. Neither can prove the patch
behaves correctly in a game.

Runtime evidence lives in `tools/smoke-test`, which loads the shipped
`packaging/content/sts2_lobby_enhance.dll` (not the source), calls `Entry.RunSilently()`
reflectively, and asserts both the applied id list and **at least one real Harmony seam per repair**
(30 seams on 0.6.4; 29 on 0.6.5-alpha.1, where `new-protocol-only` has no `GetSelectedCreateProtocolId`
to require). The two layers are complementary: the tests run on a machine without the game,
the tool cannot be fooled by a stale build.

## How the scan works

`Scan/BreakpointScanner.cs` loads the assembly and asks the CLR itself whether each metadata token
resolves (`Module.ResolveMember`), exactly as the JIT would when it first compiles a method that uses
it. Three tables are scanned — `MemberReferences`, `FieldDefinitions`, `MethodDefinitions` — because a
broken *signature* in any of them is fatal for the assembly, not just a broken call site.

Two details make the result trustworthy:

- **Generic instantiations.** `Module.ResolveMember` cannot resolve `List<Player>::Add` without being
  handed the generic arguments, so those references always look broken. Instead of filtering them out,
  the scanner decodes the declaring `TypeSpecification`, resolves the declaring type, and checks that
  the member name really exists on it. Anything it cannot explain lands in `Unexplained` and fails the
  test.
- **No filtering by exception type.** Classification is by *what* failed, not by which exception the
  runtime happened to throw, so a runtime upgrade cannot silently change the answer.

## Adding a break

If a future game build breaks the patch:

1. Re-run the scan and read `GenuineBreaks`.
2. Add the new break to `HistoricalBreaks` in `BreakpointRegressionTests` **and** to the tables in
   `../docs/README.md` and `../docs/CHANGELOG.md`.
3. Re-derive the fix. The suite will fail until the documentation and the code agree again.

Adding or removing a repair additionally requires editing `FixRegistryTests.ExpectedFixIds` and
`tools/smoke-test/Program.cs`'s `expectedFixIds` — three copies on purpose.
