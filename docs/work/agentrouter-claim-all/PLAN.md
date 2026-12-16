# Agent Router — Claim all drives the row Claim path

Date: 2026-12-13

Status: complete on 2026-12-13. Phases 1–2 passed: module build 0 errors,
`tests/Module.Agentrouter.Tests` 36/36, architecture guard 9/9. Release 3.2.3
built and packaged (full, delta, portable, setup); `Citadel.Shell.exe` reports
3.2.3 and the deployed module contains the change. The bump script's build and
package stage passed at 3.2.3, but its temp cleanup (`Remove-Item` under
`C:\Windows\TEMP`) threw access-denied after packaging, so the script exited 1
before saving the version or launching. The version was saved as 3.2.3 and the
published exe launched (PID 7136) by hand. No live `Claim all` run was performed:
it mutates real accounts, so the operator should exercise it when ready. No push
has happened yet at the time this paragraph was written.

Follow-up 2026-12-17: the pause between rows is now a random 2–3 minutes
(120–180 seconds, inclusive) instead of 10–30 seconds. Placement, Stop
cancellation, and everything else are unchanged.

## 1. Result and scope

`Claim all` stops being its own claim pipeline and becomes a queue driver over the
row's existing Claim behavior.

Rules, exactly as agreed:

1. Read the table. Build a temporary queue of rows whose Login cell is **not**
   `✓` (`—` and `✗` both count as not checked). Queue order is table order.
2. Take the next row from the queue and run the **same** claim the row's `Claim`
   button runs: claim → check login → check balance → refresh.
3. When that row ends, read its cell again:
   - `✓` → row is done, cross it off.
   - `✗` or `—` → row stays "not checked"; continue to the next row.
4. When more rows remain, wait a random 10–30 seconds, then run the next row.
5. The run ends when the queue is empty or Stop is pressed.

No retry inside the same run. A row that ends `✗`/`—` is picked up by the next
`Claim all` run, because it is still "not checked".

Out of scope: XAML/columns, `flow.py`, claim services, proxy pool, OpenCode and
Claude writes, `Check all balance`, `Check all login`, persistence formats,
commits of unrelated work.

## 2. Verified starting evidence

- `ShortcutsView.xaml:54-64` — `Claim all` and `Stop claim` buttons.
- `ShortcutsView.xaml.cs:193-252` — today's `AutoClaimButton_Click`:
  - `:203` rows filtered by `Exists` only;
  - `:204` random shuffle;
  - `:223` own `_claims.ClaimAsync(...)` call — claim only, never a login check,
    so this path can never produce `✓`;
  - `:225-236` `succeeded`/`failed` counters and a swallowing `catch`;
  - `:248` second `FinishBatch` in `finally`.
- `ShortcutsView.xaml.cs:357-416` — `ClaimButton_Click`:
  - `:393` `ClaimAndVerifyAsync` (claim + login check + balance check — the
    behavior that writes the login result);
  - `:359` refuses to run while `_claimAllRunning` is true;
  - `:415` `Refresh()` after the row ends.
- `ShortcutsView.xaml.cs:64-110` — `Refresh()` clears `_rows` and rebuilds every
  row, so a held row reference goes stale; rows must be re-found by `ProfileId`.
- `ShortcutsView.xaml.cs:317-351` — `BeginBatch`/`FinishBatch` own progress,
  button disabling, and Stop enablement.
- `ShortcutsView.xaml.cs:418-429` — Stop sets `_claimStopRequested` and aborts
  pyhost; it currently returns unless `_claimRunning` is true.
- `ShortcutRow.cs:77-87` — `LoginDisplay` is the cell symbol: `✓` only when
  `Verified` and `LocalDate` is today, else `✗` when verified today, else `—`.
  It is the only success symbol in the table.
- `ShortcutsView.xaml.cs:38,82-86` — Login header is `dd-MM-yyyy`, so the column
  is already date-scoped by the row's `LocalDate`.
- `module/agentrouter/tests/test_agentrouter_architecture.py:269-286` — every
  feature folder must keep a source file and a view; adding an internal source
  file to `Features/Shortcuts/` is allowed. Feature internals stay in the folder.
- `tests/Module.Agentrouter.Tests/Module.Agentrouter.Tests.csproj:11-25` — the
  test project compiles selected source files directly (no `ProjectReference`),
  so any new production file under test must be added to that list.
- `version.props` is committed at `3.2.2`; the worktree contains only untracked
  Comix plan files owned by the parallel session.

## 3. Behavior contract

Cell symbol (`ShortcutsView` Login column):

| Cell | Meaning | Queue |
|---|---|---|
| `—` | not verified for today | **in** |
| `✗` | verified today, no check-in row found | **in** |
| `✓` | verified today, check-in row found | out |

Loop:

```
queue = rows where Exists and cell != ✓        // table order
total = queue.Count
for each id in queue:
    if stop: break
    row = current row with id                   // re-found after every Refresh
    status: "n/total selesai · mengklaim <account>"
    await ClaimRowAsync(row, headless)          // the row button's own behavior
    done = n+1
    status: "done/total · <account> ✓" or "done/total · <account> masih belum checked"
    if not stop and more rows:
        wait random 10..30 seconds              // "Random.Shared.Next(10, 31)"
    n = done
finish batch
```

"Wait and watch" is the existing await: `ClaimAndVerifyAsync` writes the login
snapshot, and `Refresh()` renders it before `ClaimRowAsync` returns. The symbol
read after the await is the finished verdict. No polling loop is needed because
the cell cannot become `✗` while that row's claim is still running.

Finish signal (aligned guard, not extra logic): Stop is enabled for the whole
batch, including the delay, so Stop interrupts both the claim and the wait. The
row's own button stays disabled only while that row runs.

## 4. Owner, files, and changes

```
module/agentrouter/Features/Shortcuts/
  ShortcutsView.xaml.cs     shared row claim + queue loop + delay + stop (edit)
  ShortcutRow.cs            IsCheckedToday; LoginDisplay/tooltip delegate (edit)
  LoginCell.cs              NEW, internal: the today symbol rule (source)
  ShortcutsView.xaml        unchanged

tests/Module.Agentrouter.Tests/
  LoginCellTests.cs         NEW: ✓ / ✗ / — and date rollover
  Module.Agentrouter.Tests.csproj  add one Compile Include (edit)
```

`LoginCell` is the smallest seam that makes the rule testable without WPF or the
profile vault:

```csharp
internal static class LoginCell
{
    public const string Success = "✓";
    public const string Failure = "✗";
    public const string Unknown = "—";
    public static bool IsToday(LoginSnapshot? login, DateTime now);
    public static string Symbol(LoginSnapshot? login, DateTime now);
    public static bool IsCheckedToday(LoginSnapshot? login, DateTime now)
        => Symbol(login, now) == Success;
}
```

`ShortcutRow.LoginDisplay` and `LoginToolTip` call it instead of repeating the
date check; `ShortcutRow.IsCheckedToday => LoginCell.IsCheckedToday(Login, DateTime.Now)`.

### Changes in `ShortcutsView.xaml.cs`

- Extract the body of `ClaimButton_Click` into
  `private async Task ClaimRowAsync(ShortcutRow row, bool headless)`:
  resolves the proxy, runs `ClaimAndVerifyAsync` with `() => _claimStopRequested`,
  reports the existing outcome/failure text, refreshes, and owns `_claimRunning`.
- `ClaimButton_Click` becomes: guard on `_disposed || _batchRunning`, reset
  `_claimStopRequested`, disable its own button, `await ClaimRowAsync(...)`.
- `AutoClaimButton_Click` becomes the loop in section 3. It builds its queue once,
  looks rows up by `ProfileId` after each refresh, reads the cell for the progress
  line, and never calls `_claims` directly.
- Remove: `_claimAllRunning`, the random shuffle, `succeeded`/`failed` counters,
  the per-row swallowing `catch` that changes the row's own report, the duplicate
  `FinishBatch` in `finally`, and the final `Refresh()`.
- Keep: `BeginBatch`/`FinishBatch`, the progress bar, the `Show browser` toggle
  read once per run, per-row proxy resolution, the client's `_inFlight` busy guard.
- Add `CancellationTokenSource? _delayCancellation`: created per run, cancelled by
  Stop and by `Dispose`, used for `Task.Delay(delay, token)` between rows.
- Stop guard becomes `_disposed || (!_claimRunning && !_batchRunning)` so it works
  during the delay; `ClaimRowAsync` leaves Stop enabled while `_batchRunning`.

## 5. Phases and gates

### Phase 1 — cell rule and row predicate

Add `LoginCell.cs`, delegate `LoginDisplay`/`LoginToolTip`, add
`ShortcutRow.IsCheckedToday`, add `LoginCellTests.cs` and the csproj include.

Gate: `dotnet test tests/Module.Agentrouter.Tests -c Release` passes, including
new tests for `✓`, `✗`, `—`, and yesterday's result.

### Phase 2 — shared row claim and queue loop

Extract `ClaimRowAsync`; rewrite `AutoClaimButton_Click`; remove the superseded
batch logic; add the interruptible delay; align the Stop guard.

Gate: `dotnet build module/agentrouter/Module.Agentrouter.csproj -c Release`
0 errors; `python -m unittest module.agentrouter.tests.test_agentrouter_architecture -v`
passes; `git diff --stat` touches only the declared files.

### Phase 3 — live verification in the running app

Run the app and exercise `Claim all` with the operator's authorized profile(s):

- rows already `✓` are skipped;
- only un-checked rows run, one at a time;
- a row ending `✗`/`—` does not stop the queue;
- 10–30 seconds pass between rows, with none after the last;
- Stop interrupts a claim and the delay;
- `Check all balance` can only start after the batch ends.

Gate: observed behavior recorded from the running app. A live claim mutates a real
account, so the run uses only a profile the operator authorizes; if none is
authorized, record exactly which parts were observed and which were not.

### Phase 4 — completion

1. `tools/Bump-Build-Run.ps1` — bumps `version.props`, builds, packages, and
   launches the new build.
2. Update the single **Latest change** line in `AGENTS.md`.
3. Commit only: `ShortcutsView.xaml.cs`, `ShortcutRow.cs`, `LoginCell.cs`,
   `LoginCellTests.cs`, `Module.Agentrouter.Tests.csproj`, `AGENTS.md`,
   `version.props`, and this plan file.
4. Push `main` to `origin`.

Gate: `version.props`, published exe metadata, and `Releases` packages agree;
the commit contains only the listed files; the push result is reported. Never
`git add -A`; never stage the parallel session's Comix plan files.

## 6. Preservation boundaries

- Do not modify `agentrouter_claim/flow.py`, claim/login/balance services, the
  proxy pool, the XAML table, or any other column.
- Do not change `Check all balance` / `Check all login` behavior.
- Do not print, log, or commit API keys, PATs, or proxies.
- Preserve all unrelated uncommitted work, including the untracked Comix plan
  files under `docs/work/comix-downloader-fix/` and
  `docs/work/downloader-provider-flow/`.
- Do not commit generated output (`bin`, `obj`, `artifacts`, `Releases`) or
  `.agents-temp`.

## 7. Completion criteria

- `Claim all` builds its queue from the cell symbol and no longer calls the claim
  service itself.
- The row's Claim button and `Claim all` run the same `ClaimRowAsync` body.
- `✓` rows are skipped; `✗`/`—` rows are attempted and, if still not `✓`, left for
  the next run without stopping the queue.
- The delay is random 10–30 seconds between rows, absent after the last row, and
  interruptible by Stop.
- Unit tests for the cell rule, module build, and architecture guard pass.
- The release bump, commit scope, and push are reported exactly as they happened;
  built, packaged, and published are reported separately.
