# Agent Router proxy implementation plan — items 1–4

Date: 2026-12-02

Status: complete on 2026-12-02. Tasks A–H, focused verification, final review and task-owned temporary-file cleanup are complete. No commits or pushes.
The earlier planning turn changed only this Markdown file. Implementation and
focused verification now proceed within this plan; no commits or pushes.

This is the active plan and task checklist for this work. It follows the existing
`docs/work/<topic>/PLAN.md` convention; do not create a duplicate tracker elsewhere.

## 1. Result and scope

Agent Router will own a persistent proxy pool with two independent sources:

1. A local copy of Citadel Proxy's committed pool, refreshed explicitly by the
   Agent Router **Reload** button.
2. Manually pasted entries, saved through **Add proxy → paste → Save** and kept
   when Reload replaces the copied portion.

Both sources supply the Launcher row's Proxy choices. Claim, Check login, and
Check balance use the row's resolved choice. Support the user's 58 authenticated
HTTP gateway entries without collapsing different credentials at one host/port.

| Requirement | Starting state | Planned treatment |
|---|---|---|
| R1. Checks follow the row's Proxy column | Implemented earlier in this discussion; uncommitted | Preserve and verify; close only selection-preservation gaps required by local pools |
| R2. Local pool and explicit Reload from Citadel | Current screen reads the producer files directly | Save an Agent Router snapshot; separate local refresh from explicit source import |
| R3. Add proxy paste/save dialog | No Add proxy action or dialog | Reuse shared UI, validate a multiline batch, append manual entries atomically |
| R4. Authenticated residential HTTP entries | C# has HTTP credential support; browser passes the full URL as `server` | Accept both input formats and pass separate server/username/password to the browser |

Preserve the established behavior: Claim → existing login check → existing
balance check, including after claim failure; login-check failure still permits
balance; Stop skips remaining checks; one combined result line; four concurrent
check slots; successful balance storage and reward parsing remain unchanged.
Claim All remains its existing plain-Claim sequence and gains only the same
authenticated-proxy launch support used by all claims.

Out of scope: SOCKS repairs or protocol conversions, new proxy health scanning,
provider acquisition, file-picker/import-watcher features, deletion/editing UI,
claim workflow rewrites, new dependencies, runtime upgrades, release/version
changes, commits, pushes, and changes to Citadel Proxy's implementation or data.

## 2. Verified starting evidence

- `Features/Claim/IAgentRouterClaimService.cs` passes the same resolved proxy
  through ClaimAndVerifyAsync and both check methods. The old independent proxy
  manager is removed; `AgentRouterCheckLimiter.cs` retains the four-slot limit.
- `Features/Claim/AgentRouterProxyHttpHandler.cs` explicitly disables system
  proxies for No proxy; HTTP(S) endpoints use `WebProxy` plus `NetworkCredential`.
- `sharedLogic/AgentProxyPool.cs:72` directly reads the shared pool, health, and
  origin contracts. It has no Agent Router persistence yet.
- `Features/Proxy/ProxyView.xaml.cs` uses the same Reload method from its
  constructor, tab activation, and button click. These paths need different
  meanings once Reload writes a local snapshot.
- `Features/Shortcuts/ShortcutsView.xaml.cs:65` refreshes choices from the pool;
  an absent saved endpoint currently becomes No proxy. Its Random resolver also
  returns a direct route for an empty pool. Both require attention when the
  local pool starts empty or an explicit Reload removes a copied endpoint.
- `Features/Claim/agentrouter_claim/flow.py:347` passes a proxy URL as only
  `{"server": proxy}` to Camoufox. The inspected runtime contains Camoufox 0.5.5
  and Playwright 1.51.0; use their existing proxy option contract.
- `setting/Components/Field.xaml(.cs)` owns the existing input primitive but
  exposes only Text/Placeholder, with no multiline or scrolling option. No
  existing multiline primitive/style was found in `setting/` or current XAML
  consumers. `SettingDialog`, `SettingButton`, and the existing field remain
  the UI owners; extend the field rather than copy its template into the module.
- `tests/Module.Agentrouter.Tests` contains four routing tests; the citizen's
  Python guard contains seven architecture checks. Earlier successful runs are
  historical evidence, not fresh verification of this plan.
- Prior read-only inspection found 58 authenticated HTTP URLs at one gateway on
  port 8080, and 58 raw `host:port:username:password` lines. The two raw files are
  byte-identical; their usernames differ from the URL file on corresponding
  rows. No endpoint health or residential exit behavior was established.

## 3. Folders, owners, and boundaries

Proposed files are marked NEW. Keep existing folders and composition; no catalog,
DI framework, event bus, or module-wide restructuring is needed.

```text
module/agentrouter/
├── AgentrouterView.xaml.cs                     Existing mechanical composition
├── sharedLogic/
│   ├── AgentProxyPool.cs                       Combined local read model
│   └── AgentProxyPoolStore.cs             NEW  Versioned local persistence
├── Features/
│   ├── Proxy/
│   │   ├── ProxyView.xaml(.cs)                 Reload/Add actions and table
│   │   ├── ProxyPoolRow.cs                     Table labels and metadata
│   │   ├── AgentProxyImportService.cs     NEW  Explicit source/paste operations
│   │   └── AddProxyDialog.xaml(.cs)       NEW  Draft input, Save, Cancel
│   ├── Shortcuts/
│   │   ├── ShortcutsView.xaml(.cs)             Choices and resolved-route wiring
│   │   └── ShortcutRow.cs                     Canonical selection/display state
│   └── Claim/
│       ├── IAgentRouterClaimService.cs         Preserve R1 sequence/contract
│       ├── AgentRouterProxyHttpHandler.cs      Reuse existing HTTP auth transport
│       └── agentrouter_claim/
│           ├── _lib.py                         Pure browser-proxy option helper
│           └── flow.py                         Use helper at existing launch
└── tests/
    ├── test_agentrouter_architecture.py        Extend current boundary guards
    └── test_proxy_options.py              NEW  Pure Python option tests

setting/Components/Field.xaml(.cs)               Opt-in multiline field capability
tests/Module.Agentrouter.Tests/                 Store/import/routing tests
tests/Citadel.Uia/SharedComponentBehaviorTests.cs Shared field regression tests
```

- `Features/Proxy` owns the decisions to import Citadel state or accept a pasted
  batch. Its service calls shared file contracts, not another citizen's internals.
- `sharedLogic` owns reusable local records, file persistence, locking, and the
  read model used by both Proxy and Shortcuts. It imports no feature namespace.
- The current parent continues sharing the pool and routing tab activation.
  It must not acquire import/parsing/authentication business logic.
- Shortcuts consumes the shared local read model. It does not call Proxy feature
  internals. Claim receives a resolved route and never selects from a pool.
- Keep `module/sharedLogic/cs/ProxyPool*.cs` unchanged unless a demonstrated
  cross-consumer defect makes that necessary; this plan needs their read/parse
  mechanisms, not a new global file format or writer.

## 4. Persistence and operation contracts

### Local storage

Use `%LocalAppData%\Citadel\agentrouter\proxy-pool.json` as durable application
data, with a versioned document containing copied entries, manual entries,
source-copy metadata, and the copied rows' available health/origin information.
Use one atomic state document rather than separate manual/copy files that can
commit inconsistent revisions. `AgentProxyPoolStore` is the only local writer.

The copied and manual memberships stay distinct even when the exact same
endpoint is present in both. The combined table/dropdown shows that identity
once; removing it from a later copied snapshot does not remove manual membership.
Keep canonical URI identity (including credentials, compared ordinally) distinct
from display labels. Different usernames or passwords at one host/port remain
different entries. Mask passwords in ordinary table/dropdown labels and retain
enough identity, such as username, to distinguish the 58 entries.

Serialize read-modify-write operations. Prepare and validate the next document,
write a uniquely named sibling staging file, then replace the destination only
on success. Publish in-memory state after persistence succeeds. Failed writes,
invalid documents, and unsupported schema versions must not overwrite existing
data with an empty/default document. Remove only staging files owned by the
operation. Runtime state belongs in the application's durable folder; test
fixtures and build scratch belong under the repository's `.agents-temp/`.

### Local refresh versus Reload

| Trigger | Read Agent Router state | Read Citadel producer files | Write Agent Router state |
|---|---|---|---|
| Open module / switch tabs / Launcher refresh | Yes | No | No |
| Click Proxy Reload | Yes | Yes | Replace copied portion only |
| Save pasted proxies | Yes | No | Append deduplicated manual entries |
| Cancel dialog | No mutation | No | No |

- First use with no local file presents an empty local pool and a Reload/Add
  hint. Do not seed implicitly on tab activation. Preserve previously saved
  concrete row selections so this transition cannot silently make them direct.
- Reload reads Citadel's committed endpoints plus available matching health and
  origins. Use the existing endpoint keys and origin fingerprint contract. Read
  a stable endpoint snapshot; if the producer changes while copying, retry at
  most once or report that the source changed and preserve the prior copy.
- A missing/unreadable source or malformed endpoint lines must not replace a
  good local snapshot with a partial/empty interpretation. A present valid empty
  source is an explicit empty copied pool and may replace the copied portion;
  manual membership always survives.
- Missing metadata yields Unknown/Not checked or absent origin for affected
  rows. Preserve copied check times; copying is not a fresh health check. Source
  origin readers reject stale fingerprints; do not reattach them by host alone.
- Repeated Reload must not accumulate old copied entries or duplicates. It
  writes nothing under `%LocalAppData%\Citadel\Proxy`.
- Retain internal local-refresh methods used by the parent, or rename their
  callers mechanically. Only the button handler invokes the explicit import.

### Paste and Save

Accept one proxy per line in either required form:

```text
http://username:password@host:8080
host:8080:username:password
```

Explicit HTTPS URLs and existing supported URI schemes continue through the
canonical parser; this work does not claim new SOCKS functionality. Bare
host:port and the four-field raw form default to HTTP. For the raw four-field
form, split only the first three separators so a password's remaining colons
are retained. Ambiguous unbracketed IPv6 raw input must receive a line-specific
format error; URI input remains the unambiguous alternative.

The Proxy feature normalizes raw input into a URI, percent-encoding individual
credential fields before using `ProxyPoolContract.TryParse`. Decode URI userinfo
exactly once; never lowercase or trim credential contents. Ignore blank lines;
validate all nonblank lines before any write. If any are invalid, save nothing,
retain the draft, and report line numbers/reasons without echoing credentials.
An empty draft cannot save. Exact duplicates are counted and skipped; a
duplicates-only batch causes no file rewrite. On success, persist, refresh the
table, close the dialog, and show added/duplicate counts. Cancel/Escape saves
nothing. Do not run network checks as part of Save.

The Downloads files remain untouched. Do not auto-import all three: the two
raw files are duplicates, while the URL file contains different usernames.
The pasted dataset determines the entries being added. The application must
handle 58 entries from either format; it cannot promise provider availability.

### Launcher and HTTP authentication

- Preserve canonical stored selections in `shortcuts.json`. Include a saved,
  valid concrete selection in that row's choices even if a refreshed copied
  pool no longer contains it. It remains explicitly selected and does not
  silently enter the Random pool as a result.
- No proxy alone selects a direct connection. Random samples the local combined
  pool once per operation; an empty Random pool reports no available proxy
  before starting, rather than silently becoming direct. A running chain keeps
  its captured route even if choices change later. Resolve selection errors
  inside the UI's handled error path; do not let an async button event throw
  before its try/catch or leave running/disabled state behind.
- Standalone and Check All login/balance continue resolving each row's selection.
  No independent pool retry or automatic direct fallback is introduced.
- The pure Python helper returns browser proxy options with credential-free
  `server` and separate decoded `username`/`password` for HTTP(S). Preserve
  unauthenticated proxy behavior and omit the option for a direct connection.
  Do not change browser navigation, OAuth, token capture, logout, time budgets,
  request headers, parsing, or result storage.
- Reuse the existing C# HTTP authentication code. Verify a real local 407 proxy
  challenge and its successful retry; checking only that properties were set is
  insufficient. Proxy credentials must not become origin Authorization headers.

### Shared input and presentation

Extend the existing `SettingField` only with opt-in multiline/scroll properties
needed by the paste editor, such as AcceptsReturn, TextWrapping, and scroll-bar
visibility. Bind these to its existing inner TextBox; retain every current
default, focus/disabled behavior, resource, and alignment. Reuse shared scroll
behavior. The dialog configures multiline mode and a bounded editor height.
Do not create a new input primitive, copy a control template into Agent Router,
or silently substitute a single-line input that damages a 58-line paste.

Use `SettingDialog`, `SettingButton`, `SettingField`, and existing table/card
components. Add the action beside Reload. Label copied/manual sources clearly;
update the current read-only-mirror wording. Keep keyboard focus, Escape,
validation status, Save disabled/busy states, and small-window scrolling usable.
Do not persist the unsaved paste draft through generic UI preferences.

## 5. Ordered implementation checklist

Every task starts with the relevant focused failing regression where practical,
then implementation, then its gate. Do not mark a task complete from a build or
policy receipt alone. No repeated permission checks between authorized phases
after `execute`; stop only for a concrete scope/authority conflict or blocker.

### Task A — preserve the completed R1 boundary

- [x] Re-read working-tree changes and confirm the earlier routing work is intact.
- [x] Run the existing four routing tests and seven architecture checks as the
      execution baseline; retain their actual results.
- [x] Keep the existing claim sequencing, HTTP parsing/storage, four-slot limiter,
      and Claim All path as preservation assertions for later review.

Owner/files: current Claim/Shortcuts sources, `ProxyRoutingTests.cs`, and
`test_agentrouter_architecture.py`; change tests only if a missing regression
is needed. Dependency: none. Gate: focused baseline passes, or the actual
failure is isolated before dependent changes continue.

### Task B — make authenticated HTTP launch options correct (R4)

- [x] Add a pure option helper in `_lib.py` and use it at the existing Camoufox
      launch in `flow.py`; no browser workflow rewrite.
- [x] Add `module/agentrouter/tests/test_proxy_options.py` covering direct mode,
      unauthenticated HTTP, authenticated HTTP(S), encoded characters, and the
      exact option object passed at launch through a controlled launch double.
- [x] Extend the local HTTP proxy fixture/tests to require authentication and
      prove the C# path answers the challenge with the intended credentials.

Owner/files: `_lib.py`, `flow.py`, the new Python test, and the existing C# routing
test/fixture. Dependency: A. Gate: option and HTTP-auth regressions pass; previous
transport tests remain green. External provider health is not part of this gate.

### Task C — add versioned local persistence (R2 foundation)

- [x] Add `sharedLogic/AgentProxyPoolStore.cs` with injected test paths, copied
      and manual memberships, metadata, and atomic updates.
- [x] Keep record types and file mechanisms feature-independent; extend
      `AgentProxyPool.cs` as the combined local read model when the next task
      switches the UI over.
- [x] Add store tests for restart persistence, same-host/different-credential
      identities, overlapping source membership, failed writes, schema errors,
      and manual preservation when a copied snapshot changes.

Owner/files: store/read model, `AgentProxyPoolStoreTests.cs` (new), and the existing
test project compile links. Dependency: A. Gate: persistence tests pass without
reading or modifying live application state. Keep the UI functional until D.

### Task D — wire explicit copy and local consumption (R2, R1 preservation)

- [x] Add `Features/Proxy/AgentProxyImportService.cs` for explicit Citadel copy
      through public shared contracts and the local store. No producer mutation.
- [x] Switch pool reads to local state and separate ProxyView's display refresh
      from its Reload button import. Constructors/tab switches read locally.
- [x] Preserve saved concrete Launcher selections; make empty Random fail before
      starting an operation. Keep existing canonical selection storage compatible.
- [x] Add tests proving explicit replacement, repeated Reload, source absence,
      valid empty input, malformed/changing source, unchanged producer files,
      copied metadata, and manual-entry survival. Extend the architecture guard
      so ordinary local reads and Claim cannot regain producer-pool selection.

Owner/files: import service, `AgentProxyPool.cs`, `ProxyView.xaml.cs`, relevant
Shortcuts wiring/model, and focused import/selection tests. Parent changes, if
needed, are mechanical refresh naming/comments only. Dependency: C. Gate:
source/local boundary tests, routing tests, architecture guard, and citizen build
pass. Keep source refresh work out of the shared parent and check services.

### Task E — normalize and validate pasted batches (R3/R4)

- [x] Add the paste operation to the existing Proxy import service, using the
      established parser after normalization and returning added/duplicate/error
      results without exposing credential values in error text.
- [x] Test required formats, newline variants, blank lines, ports, malformed
      credentials, encoded characters, raw passwords containing colons,
      duplicates, and all-or-nothing validation/save failures.
- [x] Use synthetic sets of 58 entries at one gateway to prove that each
      credential pair survives parsing, saving, reloading, and deduplication.

Owner/files: `AgentProxyImportService.cs`, `AgentProxyImportTests.cs` (new), and
test project links as necessary. Dependencies: C/D. Gate: both required formats
produce 58 distinct stored identities; repeating either dataset adds zero; the
same host/port with different credentials stays separate.

### Task F — add opt-in multiline support to the existing shared field (R3)

- [x] Extend `setting/Components/Field.xaml(.cs)` narrowly; retain single-line
      behavior for all existing consumers.
- [x] Add focused shared-control tests for default behavior, multiline paste,
      text binding, wrapping/scrolling, focus, and disabled state.
- [x] Update only the affected field capability in the shared UI contract.

Owner/files: the two Field files,
`tests/Citadel.Uia/SharedComponentBehaviorTests.cs`, and
`docs/contracts/shared-ui-behavior.md`. Dependency: A; must precede G.
Gate: relevant shared-control regression tests and setting/citizen builds pass;
inspect the actual rendered editor before claiming visible correctness.

### Task G — implement Add proxy and the table/dropdown experience (R3/R4)

- [x] Add `AddProxyDialog.xaml(.cs)` composing shared controls and delegating
      parse/save work to the Proxy feature service; keep unsaved draft state here.
- [x] Wire Add proxy beside Reload in `ProxyView.xaml(.cs)` and refresh the local
      table after successful Save. Make source/health labels accurate and mask
      passwords while keeping credential entries distinguishable.
- [x] Ensure Launcher reads updated local choices on tab return without copying
      Citadel again. Verify validation, duplicate-only saves, failure, Cancel,
      restart persistence, and selection of an added authenticated entry.

Owner/files: AddProxyDialog, ProxyView, ProxyPoolRow, and existing Shortcuts
presentation as needed; extend focused UI coverage rather than adding a second
UI framework. Dependencies: B/D/E/F. Gate: native UI inspection demonstrates a
58-line paste, Save, correct count/labels, usable dropdown, restart, and Reload
preserving manual entries at normal and narrow window sizes.

### Task H — final integration, review, and cleanup (R1–R4)

- [x] Run the focused command set below after relevant code changes; report
      actual passes/failures and any unavailable UI or provider verification.
- [x] Re-read the full diff, including untracked files, for scope, credential
      handling, dependency direction, and preserved claim behavior. No external
      reviewer/subagent is required by this plan.
- [x] Recheck the supplied 58-line input in memory only if needed to validate
      parser compatibility. Do not log credentials, turn it into tracked test
      data, combine the three datasets automatically, or mutate the originals.
- [x] Prove browser-side authentication using a disposable local browser profile
      and a controlled local proxy when the runtime permits. Do not run a live
      remote Claim as a routine test: it can mutate the account or rotate a PAT.
- [x] Remove only this job's temporary build/test/profile files, gracefully
      releasing owned compiler/browser handles first. Preserve unrelated work
      and intended application data. Update this checklist with evidence.

Dependencies: all preceding tasks. Gate: all completion criteria below are met,
or a precise remaining verification limit is stated without claiming success.

## 6. Verification commands for the execution turn

These commands are planned, not run during planning. Read the current global
workspace-temp procedure before creating scratch or setting cache locations.
Use a job-specific directory beneath `.agents-temp/agentrouter-proxy/`, redirect
TEMP/TMP, dotnet CLI home, and redirectable NuGet/cache paths there for each shell,
disable CLI telemetry/certificate generation, and use existing package caches
read-only as fallback when available. Keep generated artifacts in that directory.

Core command set, from the repository root (append the job's artifacts/cache
options when executing):

```powershell
dotnet test tests/Module.Agentrouter.Tests/Module.Agentrouter.Tests.csproj
python -B -m unittest discover -s module/agentrouter/tests -p "test_*.py" -v
dotnet test tests/Citadel.Uia/Citadel.Uia.csproj --filter "FullyQualifiedName~SharedComponentBehaviorTests"
dotnet build module/agentrouter/Module.Agentrouter.csproj
git diff --check -- module/agentrouter tests/Module.Agentrouter.Tests setting/Components/Field.xaml setting/Components/Field.xaml.cs tests/Citadel.Uia/SharedComponentBehaviorTests.cs docs/contracts/shared-ui-behavior.md docs/work/agentrouter-proxy
```

Use the established `--artifacts-path` and `CitizenRuntimeRoot` overrides for an
isolated developer build, accounting for dependent test projects' runtime paths.
Do not overwrite a running install simply to validate compilation. Native UI
checks use disposable test data/profile paths and the existing STA/test harness;
extend coverage of the actual Agent Router dialog where the harness permits.
Tests must not depend on provider uptime or the user's real credentials.

## 7. Preservation, risks, and recovery

| Risk | Required handling |
|---|---|
| Reload erases manual proxies | Distinct source memberships in one state transaction; direct regression |
| Switching tabs unexpectedly copies Citadel | Separate local read and explicit import entrypoints; test caller boundary |
| Saved row becomes direct after a copy changes | Preserve saved concrete choice; no missing-choice/empty-Random direct fallback |
| 58 gateway accounts collapse into one | Canonical identity includes credentials; synthetic 58-entry regression |
| Browser loses authentication | Separate HTTP(S) proxy options; special-character and local-auth tests |
| Bulk paste is flattened or leaks outside the dialog | Shared opt-in multiline field; no draft preference persistence; inspect rendered input |
| Partial source read/write replaces usable local state | Validate first, bounded stable-source read, atomic commit, last good state preserved |
| Copied metadata is mistaken for fresh health | Retain source timestamps and Unknown for new manual entries; no automatic probe claim |
| Existing unrelated work is overwritten | Capture status before execution; edit only identified ranges; no reset/checkout/revert |

Do not touch the source Downloads files, Credenz/browser/account data, captured
PATs/API keys, run JSON schemas, MangaReader state or code, global agent guidance,
version files, or existing unrelated work plans. Planning-start status includes
unrelated `.gitignore`, `AGENTS.md`, `.agents/skills/citadel-project/`, and
`docs/work/downloader-provider-flow/` changes, plus the earlier uncommitted R1
implementation/tests; preserve them all.

If a gate fails, inspect the owning boundary and fix the demonstrated failure;
do not weaken assertions, silently change routes, replace the user's objective,
or roll back unrelated work. Corrupt/failed state writes leave the existing file
available for recovery and show an actionable message.

## 8. Completion criteria

- [x] R1 remains operational for per-row and Check All calls; claim sequencing,
      failure handling, Stop behavior, storage, and concurrency are preserved.
- [x] Agent Router has a persistent local pool; opening tabs is local-only;
      Reload explicitly refreshes copied Citadel entries without producer writes
      or loss of manual entries.
- [x] Add proxy opens the shared-style multiline dialog; Save and Cancel behave
      correctly; new entries appear in the table and Launcher after restart.
- [x] Either required 58-entry input format preserves all credential identities
      and supplies correct HTTP authentication to the browser and C# requests.
- [x] Focused regressions, architecture checks, and builds pass; native UI and
      browser-auth evidence are distinguished from any unverified live-provider
      behavior. No SOCKS compatibility or provider-uptime guarantee is implied.
- [x] Diff reviewed, actual evidence recorded, job-owned temporary files cleaned,
      original data/unrelated work preserved; nothing committed or pushed.

## Planning verification record

- Current source, relevant shared UI, contracts, tests, worktree status, and
  existing work-plan locations inspected read-only on 2026-12-02.
- Browser proxy options checked against the Playwright v1.51.0 network reference
  (HTTP Proxy section); multiline behavior checked against Microsoft Learn's
  WPF "Create a Multiline TextBox Control" reference. These inform proposed
  changes; no API behavior was tested during planning.
- No implementation changes, builds, tests, dependency installs, app launches,
  proxy imports, account actions, commits, or pushes performed in this turn.

## Final verification record — 2026-12-02

The preceding planning record describes the original planning turn only.
Implementation and the verification below occurred during the authorized
execution and its continuation.

| Check | Result | Evidence scope |
|---|---|---|
| `Module.Agentrouter.Tests` | 27 passed, 0 failed | Fresh continuation run: routing, local HTTP 407 authentication, No proxy, persistence, imports, failures and 58 credential identities |
| Agent Router Python tests | 14 passed, 0 failed | Fresh continuation run: 9 architecture checks and 5 browser-option/launch-boundary checks |
| `SharedComponentBehaviorTests` | 39 passed, 0 failed | Fresh continuation run, including opt-in multiline input and existing shared-control behavior |
| Agent Router isolated build | Succeeded, 0 warnings, 0 errors | Fresh continuation run, including citizen isolation; output stayed under task scratch |
| Real Camoufox proxy authentication | 17 passed | Fresh continuation run with Camoufox 0.5.5 / Playwright 1.51.0 and disposable profiles |
| Native Agent Router window workflow | 30 checks passed in the earlier execution | Prior-session evidence, not rerun in this fork; saved synthetic screenshots inspected again during continuation |
| Three supplied input files | 58 entries each, parsed in memory in the earlier execution | Prior-session compatibility evidence; originals and their credentials were not imported or reread during continuation |

The real-browser fixture challenged two synthetic credential pairs at the same
loopback HTTP proxy address. Both successfully loaded a local HTTP page and a
local HTTPS page through CONNECT. It verified exact-once decoding of encoded
credential characters, rejection of wrong credentials, and absence of proxy
credentials in the origin's Authorization and Proxy-Authorization headers.
The fixture forwarded only to its local origin servers. No remote Claim or
account action was performed. Browser contexts closed normally after testing.

The earlier native checks covered Save, Cancel, invalid-line feedback with the
draft retained, duplicate-only Save without rewriting, all 58 manual entries,
two explicit Reload cycles preserving manual entries, local refresh without a
producer import, restart persistence, and restoration of a masked Launcher
selection. Normal/narrow dialog and table screenshots plus validation and
Launcher screenshots are prior-session visual evidence; the continuation
reinspected the narrow dialog, validation state, and normal pool table.

Final review included tracked changes and every untracked implementation/test
file within this scope. No blocking findings were identified. Inspection
confirmed one captured route throughout Claim → login → balance, follow-up
checks after claim failure, balance after login failure, Stop checkpoints,
unchanged four-slot limiting and successful balance storage, and the existing
plain-Claim sequence for Claim All. These are source/regression assertions;
no live account claim sequence or provider-uptime test was performed.

The first browser-fixture attempt exposed a test-harness connection-lifetime
mistake; the fixture was corrected and all 17 checks then passed. An initial
test restore referenced an absent scratch package cache; rerunning with the
existing read-only user-package fallback passed. Neither setup failure required
production-code changes or dependency updates.

All fresh build/test/profile output was isolated under
`.agents-temp/agentrouter-proxy-final-dcd171b4/`. The earlier execution used
`.agents-temp/agentrouter-proxy-execute-20261202/`. Both directories were removed
after verifying that the original scratch had no new writes and no task process
or loaded task module was using either directory. All 29 reviewed implementation,
test and contract files retained identical SHA-256 hashes before and after
cleanup; the previously removed proxy-manager source remained removed. Other
scratch directories, live application/account data and unrelated changes were
preserved. Measured C: free space increased from 454,562,590,720 to
454,738,956,288 bytes during cleanup, a delta of 176,365,568 bytes (168.2 MiB).
No running installation was updated, and nothing was committed or pushed.

Unverified limits: residential-provider availability and exit behavior, live
remote account workflows, and authenticated SOCKS compatibility. These are
outside this implementation's validation claims.
