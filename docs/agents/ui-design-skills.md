# UI and UX design skills

The repository-local skills live under `.github/skills/`:

| Skill | Role | Upstream revision |
|---|---|---|
| `impeccable` | Visual direction, hierarchy, layout, typography, UX copy and critique | [pbakaus/impeccable](https://github.com/pbakaus/impeccable/tree/08c7b6733a7e9296169bad6590cceccb4b6ee8f8), version 4.13.8 |
| `ui-ux-pro-max` | Searchable design guidance and WPF-specific implementation references | [nextlevelbuilder/ui-ux-pro-max-skill](https://github.com/nextlevelbuilder/ui-ux-pro-max-skill/tree/dc798091282c826f85948d65968ac75492e62b9d) |

## WPF adaptation

Org Explorer is a C#/WPF Windows application. Use Impeccable's **Operate**
mode for task-oriented screens. Use UI/UX Pro Max's `--stack wpf` for
implementation guidance; its general design searches remain recommendations,
not authority to replace the existing visual system.

Translate applicable design principles into XAML, existing resource dictionaries,
control templates and view-model commands. Preserve Windows interaction
conventions, everyday keyboard shortcuts, existing `AutomationId`/UI-automation
test contracts, DPI scaling, resizable layouts and large-data virtualization;
follow `PRODUCT.md` for current accessibility scope. Existing repository
contracts take precedence over upstream skill instructions.

Impeccable's pinned engine only recognizes `web`, `ios`, `android`, and
`adaptive` in `PRODUCT.md`, so `windows` falls back to `web` in engine context
output and does not activate Impeccable's mobile native workflow guards.
Explicitly override that fallback in this repository:

- Keep `## Platform` set to `windows` in `PRODUCT.md` (do not rewrite it to
  `web`, `ios`, or `android`).
- Use Impeccable's native critique path (Assessment A design review alone,
  declaring `Method: design review only (detector not applicable, native
  platform)` and skipping Assessment B).
- Skip web-only checks (`impeccable detect`, browser overlays, live mode, and
  web design hooks) even when engine context emits web-oriented directives such
  as `MANUAL_DETECTOR_REQUIRED` or `hook-not-installed`.

No hooks, browser extensions or global packages are installed. Do not
substitute HTML previews for evidence of the real WPF interface. Follow
[Testing](../testing.md) for validation and desktop-automation authorization.
Skill invocation alone does not authorize application edits or creating design
documents.

## Local usage and maintenance

Invoke `/impeccable critique <target>` for design review or
`/ui-ux-pro-max <request>` for design guidance. Restart the agent session if the
new skills are not discovered.

The search tool requires Python 3 and uses the standard library:

```powershell
py -3 .github\skills\ui-ux-pro-max\scripts\search.py "keyboard navigation" --stack wpf
```

Impeccable includes its Windows launcher at
`.github\skills\impeccable\scripts\impeccable.cmd`. It may download a
checksum-verified engine on first use; installing the skill does not preinstall
that engine.

The installed bundles come from the pinned upstream revisions above:

- **Impeccable:** Copied from upstream `.github/skills/impeccable` together with
  its five companion agent profiles under `.github/agents/impeccable-*.agent.md`
  (`impeccable-asset-producer`, `impeccable-documenter`,
  `impeccable-finish-reviewer`, `impeccable-manual-edit-applier`, and
  `impeccable-motion-reviewer`) plus upstream `LICENSE` and `NOTICE.md`.
- **UI/UX Pro Max:** Copied from upstream `.claude/skills/ui-ux-pro-max` into
  Copilot's discovery directory with upstream `LICENSE`, plus minimal local
  guards in `scripts/tests/` (skipping upstream-only repository helper lookups
  so standalone Python test discovery stays clean) and `scripts/design_system.py`
  (publishing master-level token files only when the matching `MASTER.md` is
  written).

To update, replace the corresponding skill bundle (and, for Impeccable, its
five `.github/agents/impeccable-*.agent.md` companion profiles) from a reviewed
upstream revision, retain licenses and notices, reapply any `ui-ux-pro-max`
local guards not yet fixed upstream, and update the revision above.
Preserve this WPF adaptation and other repository skills. Verify local
reference links, `ui-ux-pro-max` test discovery, and the WPF search command
before handing off.
