## Agent skills

### UI and UX design

For WPF interface design or critique with `impeccable` or `ui-ux-pro-max`,
read `docs/agents/ui-design-skills.md` first. It owns platform adaptation,
skill selection and the installed upstream revisions.

### Implementation preflight

Before implementation edits, integration-branch creation or ticket dispatch,
complete `docs/agents/implementation-preflight.md`. It owns fetched-base
freshness, explicit integration/stack baselines, current-spec reconciliation and
gate recovery. Recover routine failures under that contract and rerun before
edits; material product contradictions require owner reconciliation.

### Issue tracker

Issues and specs live in GitHub Issues for `geevensingh/org-explorer`. Read `docs/agents/issue-tracker.md` before tracker operations.

### Triage labels

Use the five default triage roles. Read `docs/agents/triage-labels.md` before applying triage labels.

### Domain docs

Single-context: root `GLOSSARY.md` and `docs/adr/`. Read `docs/agents/domain.md` before exploring the codebase.

### Documentation handoff

Before handing off design Markdown, publishing its spec/tickets, implementing
an issue with a Documentation handoff, or choosing a PR destination for those
changes, read
`docs/agents/documentation-handoff.md`. It owns source-commit verification,
integration destinations, and joint documentation/implementation delivery.

### Tests

Read `docs/testing.md` before placing, migrating or running tests, changing CI,
or claiming validation. It owns required-smoke versus explicit scale selection
and exact-candidate verification. Default to non-UI local checks; desktop
automation requires hosted Windows or an explicitly authorized isolated desktop.

### Release versioning

Read `docs/agents/versioning.md` when specifying, implementing, reviewing, or
opening PRs for changes that may affect the **Release version** or a
**Compatibility contract**. Never add a `major` or `1.0.0` Release intent
without explicit owner authorization.
