# Citadel agent contract

**Latest change:** Agent Router's `Claim all` now builds a queue from rows whose Login cell is not `✓`, runs each row's own Claim path (claim, login check, balance check) one at a time, leaves `✗`/`—` rows unchecked for the next run, and waits a random 10–30 seconds between rows. Checks: `dotnet build module/agentrouter/Module.Agentrouter.csproj -c Release`, `dotnet test tests/Module.Agentrouter.Tests`, and `python -m unittest module.agentrouter.tests.test_agentrouter_architecture`.

Before discussing, planning, implementing, refactoring, reviewing, or auditing
Citadel work, read every matching local skill completely. Load generic Yuzskill
workflows selectively through its MCP router; there is no always-loaded skill set.

## Local skill index

| Task condition | Required local skill |
|---|---|
| Citadel-wide architecture, isolation, composition context, or deciding which local skill owns work | `citadel-project` |
| Module/citizen features, catalogs, parent/feature or feature/feature boundaries, shared module folders, splitting/moving feature code | `citadel-feature-modularity` |
| Screens, XAML, views, controls, styles, templates, gestures, accessibility, or shared UI | `citadel-shared-ui` |

Several local skills may apply to one task. A feature with UI changes uses all
matching skills. Local skills own Citadel-specific details; matching global
procedures remain authoritative for authorization, preservation, release, Chrome,
temporary files, and honest verification.

## Activation

1. Identify matching skills from the table and affected paths.
2. Read each matching `.agents/skills/<name>/SKILL.md` before relevant work.
3. Use current repository files, contracts, tests, and commands as evidence.
4. If a local rule genuinely conflicts with the requested design, state the
   conflict and proposed owner instead of silently bypassing it.

Do not load unrelated skills, ask for approval already granted, or treat an
unregistered skill name as policy.
