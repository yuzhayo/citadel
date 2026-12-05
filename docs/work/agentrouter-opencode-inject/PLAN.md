# Agent Router — OpenCode key inject column

Date: 2026-12-03

Status: complete on 2026-12-03. Phases 1–4 passed. A follow-up fix made the
dropdown's selection explicit (mirroring the Proxy column) and preserved it
across refreshes; the `(Responses)` marker was removed from dropdown labels;
release 3.1.70 built and running as PID 24868. No commits or pushes. No live
Confirm click or native UI visual check was performed.

## 1. Result and scope

The Launcher table gains an **opencode** column beside the existing inject
column. Each row gets a provider dropdown plus a **Confirm** button:

1. Read the user-global `C:\Users\YUZHA\.config\opencode\opencode.json`.
2. Collect every entry in `providers` whose normalized ID or display name
   contains `agentrouter` (normalize = lowercase, drop `-`, `_`, space).
3. Show those providers in a per-row dropdown labelled by display name,
   carrying the provider ID as its value.
4. Confirm writes that row's captured `ApiKey` into
   `providers[<id>].settings.apiKey` of the same file, atomically.

The existing `Inject` column is renamed to **Claude Code** (header and button).
Its write target (`~/.claude/settings.json`) and behavior are otherwise unchanged.

Use a strict dropdown with `SettingComboBoxStyle` (the pattern already used by
the Proxy column), not an editable field: the item list comes from the config,
so a typed value could name a provider that does not exist.

Out of scope: provider creation/removal, base URL or model changes, default
model changes, edits to the legacy singular `provider` object, OpenCode reload,
claim-flow changes, commits, pushes, tags, and GitHub publication.

## 2. Verified starting evidence

- `ShortcutsView.xaml:231` — single `Inject` column, `SettingButton`,
  `IsEnabled="{Binding HasApiKey}"`, `Click="InjectButton_Click"`.
- `ShortcutsView.xaml.cs:545` — `InjectButton_Click` writes three `env` values
  to `~/.claude/settings.json` through a temp file + `File.Move`.
- `ShortcutsView.xaml:201` — the Proxy column is the dropdown precedent:
  `ComboBox`, `DisplayMemberPath`, `SelectedValuePath`, two-way
  `SelectedValue`, `SettingComboBoxStyle`.
- `ShortcutRow.cs:20` — plain row model; `ApiKey`, `HasApiKey`, `Account` already
  exist. No new secret storage is needed.
- `opencode.json` (read only, values not exposed): top keys are `$schema`,
  `mcp`, `providers`, `agents`, `model`; `providers` holds `agent-router-1` and
  `agent-router-2`, each with `name`, `package`, `settings{baseURL,apiKey}`,
  `models`. IDs are hyphenated, so a literal `agentrouter` search fails.
- `.config/opencode/rules/opencode-global-config.md` owns this file: preserve
  unrelated content and credentials, never expose key values, do not migrate
  between `providers` and `provider`.
- `module/agentrouter/tests/test_agentrouter_architecture.py:269` requires each
  feature folder to keep a source file and a view; adding a source file to
  `Features/Shortcuts/` is safe. Feature internals stay inside that folder.

## 3. Target tree, owners and contracts

```
module/agentrouter/Features/Shortcuts/
  ShortcutsView.xaml        composition: renamed Claude Code column + new opencode column
  ShortcutsView.xaml.cs     UI adapters: load choices, handle Confirm, set status
  ShortcutRow.cs            row state: OpenCodeChoices, SelectedOpenCodeProvider
  OpenCodeProviderStore.cs  NEW, internal: discover + atomic apiKey write (feature-owned)
```

Contract of `OpenCodeProviderStore`:

- `IReadOnlyList<OpenCodeProviderChoice> Discover()` — never creates the file;
  returns empty when missing, malformed, or no agentrouter provider matches.
- `bool TrySetApiKey(string providerId, string apiKey, out string error)` —
  merges only `providers[providerId].settings.apiKey`; atomic temp + move;
  returns false with a non-secret error instead of throwing on expected failure.

`ShortcutsView` stays composition and event adaptation. All config parsing,
matching, and writing lives in the store. Shared controls come from
`setting/Components` — no new primitive, style, or template.

## 4. Phases and gates

### Phase 1 — feature store and row state
Add `OpenCodeProviderStore.cs` and the two row properties.

Gate: `dotnet build module/agentrouter/Module.Agentrouter.csproj -c Release`
succeeds with 0 errors; `python -m unittest
module.agentrouter.tests.test_agentrouter_architecture -v` passes.

### Phase 2 — UI composition and handlers
Rename `Inject` to `Claude Code`; add the `opencode` column; wire selection and
Confirm; populate choices in `Refresh()`, preserving a still-valid prior
selection.

Gate: same build and architecture guard pass; `git diff` shows no change to the
`InjectButton_Click` body or to files outside the declared tree.

### Phase 3 — focused verification
Verify discovery against the live config without printing values; verify a
failed write leaves the file byte-identical; verify the architecture guard.
A real Confirm click is not performed during this task (it would overwrite a
live credential).

Gate: discovery returns the two expected provider IDs; negative case returns
false and no write; guard passes.

### Phase 4 — release
Run `tools/Bump-Build-Run.ps1` only after Phases 1–3 pass.

Gate: script exits 0; `version.props`, published exe metadata, and `Releases`
packages agree on the new version; deployed module contains the new store.

## 5. Preservation boundaries

- Do not print, log, or commit any API key value.
- Do not touch `$schema`, `mcp`, `agents`, `model`, unrelated providers, or the
  legacy `provider` object in `opencode.json`.
- Do not change Claude Code inject behavior except its visible label.
- Preserve all unrelated uncommitted work.
- No OpenCode reload or credential probe; no account/claim run.

## 6. Completion criteria

- The opencode column shows the agentrouter providers from the live config.
- Confirm replaces only the selected provider's `settings.apiKey`.
- The old inject column is visibly named Claude Code and still writes Claude.
- Build, architecture guard, and release gates pass.
- Report built / packaged / running separately; nothing is called published.
