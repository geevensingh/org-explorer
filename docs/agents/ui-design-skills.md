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

Impeccable's browser detector, live editing and web design hooks do not validate
WPF. No hooks, browser extensions or global packages are installed. Do not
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

The bundles retain upstream content without local edits. Impeccable is copied
from upstream `.github/skills/impeccable`; UI/UX Pro Max uses the portable,
self-contained `.claude/skills/ui-ux-pro-max` bundle in Copilot's discovery
directory. Both include their upstream licenses; Impeccable also includes its
third-party notices.

To update, replace only the corresponding skill bundle from a reviewed upstream
revision, retain its license and notices, and update the revision above. Preserve
this WPF adaptation and other repository skills. Verify local reference links and
the WPF search command before handing off.
