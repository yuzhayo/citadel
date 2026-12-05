---
name: citadel-project
description: Apply Citadel-wide project boundaries and select the repository's detailed feature-modularity and shared-UI skills for relevant work.
---

# Citadel project profile

Apply only inside the Citadel repository. Global procedures and selectively
routed generic Yuzskill workflows remain active; this profile supplies Citadel's
local composition points, isolation mechanisms, and skill ownership.

## Local skill ownership

- Read `citadel-feature-modularity` for module/citizen architecture, feature or
  catalog changes, parent/feature boundaries, cross-feature communication, shared
  module folders, and architecture guard tests.
- Read `citadel-shared-ui` for screens, XAML, module views, controls, styles,
  templates, gestures, accessibility, and shared-component decisions.
- Load both when a feature change also changes UI or shared controls.

These local skills own Citadel-specific details. They may specialize generic
architecture/UI guidance but cannot weaken host authorization, user-data,
release, Chrome-profile, temporary-file, or honest-verification procedures.

## Project boundaries

Inspect the owning module's live `Features/`, `Core/` or module-named Core,
feature contract, catalog, shared context, composition root, and relevant tests.
Use Citadel's catalog for registration, contracts/events/commands for feature
communication, and shared context for state, services, and lifetime. Do not wire
feature internals through a parent or call sibling internals.

Citadel enforces two isolation levels:

- core↔citizen/module references and shared-DLL isolation use the repository's
  project-reference hook and `module/Citizen.targets`;
- parent↔feature, feature↔feature, and module-shared↔feature boundaries live inside
  one assembly and use each affected citizen's source/architecture guard test.

When a feature, contract, catalog line, or shared-folder boundary moves, update
the owning citizen's existing guard assertions and verify the actual diff.

For UI work, inspect `setting/Components/`, `setting/SettingResources.xaml`,
`docs/contracts/shared-ui-behavior.md`, and the owning module's current view,
contract, and tests before proposing a new primitive or behavior path.
