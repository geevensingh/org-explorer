# Product

<!-- impeccable:product-schema 1 -->

## Platform

windows

## Users

Primary users are the owner and a small group of technically comfortable Windows 11 users navigating a large organization (exercised at 10,000+ People) as an individual, private reference. Org explorer is a single-user private Workspace, not a collaborative or multi-user product.

## Product Purpose

Org explorer is an offline-first Windows desktop reference for finding a Person quickly and immediately understanding their profile, formal reporting relationships, private Person notes, manager-owned Team context, and observed reporting history. Success means dependable everyday core workflows—fast lookup, reading-first comprehension, reliable note writing, and trustworthy local durability—rather than feature completeness or CRM-style relationship reminders.

## Positioning

A private, individual-owned, offline-first Windows org reference backed by app-managed local SQLite storage with zero hosted user-data service, automatic uploads, or remote fetches. Reviewed partial Import batches update structured attributes without ever overwriting private Person notes, Team notes, or Team names, while Manager transitions preserve frozen Historical team context. Cross-computer use relies on external folder-carried complete logical snapshots with explicit whole-version choice on divergence rather than semantic merges or provider-specific APIs.

## Operating Context

Single-user Windows 11 x64 desktop sessions on one or more personal computers used one at a time. Core workflows include daily local search across structured fields and note text, Favorites and collapsible reporting-tree browsing, reading and autosaving private Person notes and Team notes, explicit profile and Preferred-name edits, periodic reviewed partial imports (roughly every week or two) from version-1 JSON files, and background or manual snapshot synchronization through a separate external folder such as OneDrive.

## Capabilities and Constraints

- **Native Windows desktop target**: Supported Windows 11 x64 using .NET 10, WPF, and Velopack (ADR 0005). Do not promise Windows 10, native ARM64, non-Windows platforms, or a web UI; keep stored data portable.
- **Identity and naming**: Email is the stable, unique, non-editable Person identity. Preferred name and Directory name remain distinct, with combined presentation formatting that leaves raw stored and exported directory values unchanged.
- **Person categories and reporting counts**: Read-only classification derived from email prefix (`v-` for Vendor, Employee fallback; `t-` and `a-` are not active rules). Reporting summaries count current, non-archived Reporting descendants in the Imported population.
- **Private context boundary**: Person notes, Team notes, Ongoing notes, and Team names are private Workspace context and cannot be imported. Team names are editable only for eligible Managers with at least one current, non-archived Direct report.
- **Durability and non-blocking safety**: Local SQLite commits are authoritative outside installation and synchronized folders. Ordinary durable local saves target under 1 second (including queueing); stalled (>3 s) or failed saves retain exact owner drafts and pause editing without blocking browsing. Normal close distinguishes unsaved buffers from committed unpublished work while preserving an informed Exit anyway choice.
- **Privacy and offline guarantees**: Opening profiles, rendering Markdown, or displaying local photos must never fetch remote content. External links (such as a saved LinkedIn URL) open only on explicit user action. Support uses GitHub Issues and explicitly shared, sanitized diagnostics, never automatic uploads of private People or notes.
- **Scale**: Representative population of 10,000 People with photos, notes, and history (not a hard cap), requiring responsive virtualization and non-blocking UI behavior.
- **Vocabulary and governance**: Shared domain language is defined in `GLOSSARY.md`; WPF design-skill adaptation and repository-contract precedence live in `docs/agents/ui-design-skills.md`.
- **Open/optional pre-1.0 work**: Adaptive People-tree width (#221, #224) is an optional, non-blocking usability enhancement; 1.0 release readiness depends on evidence-based issue reconciliation and required hosted release qualification (`docs/app-1-0-readiness.md`).

## Brand Commitments

- **Name**: Org explorer (`OrgExplorer`).
- **App icon**: `assets/app-icon.xaml` (approved C1 clean Person-reference card; earlier branch and monogram directions were rejected).
- **Terminology**: Use `GLOSSARY.md` terms consistently (`Person`, `Workspace`, `Manager`, `Direct report`, `Reporting subtree`, `Person note`, `Team note`, `Team name`, `Historical team context`, `Archived person`, `Import batch`), avoiding rejected synonyms (`Contact`, `Shared CRM`, `Deleted person`).
- **Voice and operational clarity**: Plain, quiet, non-promotional Windows product language that distinguishes local durability, publication, and unknown provider delivery without hiding operational problems.

## Evidence on Hand

- **Application source**: `src/OrgExplorer.Desktop/` and `src/`
- **Domain glossary and ADRs**: `GLOSSARY.md`, `docs/adr/`
- **Product and UI specifications**: `docs/design.md`, `docs/ui-design.md`, `docs/visual-refresh-design.md`, `docs/reliable-nonblocking-saves.md`, `docs/workspace-opening-design.md`, `docs/app-1-0-readiness.md`
- **Contracts and examples**: `docs/import-format.md`, `docs/workspace-format.md`, `schemas/import-v1.schema.json`, `docs/examples/`
- **Conceptual UI mockups** (fictitious data only; not screenshots of implemented WPF): `docs/images/visual-refresh/`
- **Absences not to fabricate**: Real company org exports, real employee records or photos, production credentials, customer testimonials, and unverified visual or hosted acceptance claims do not belong in the repo or design artifacts.

## Product Principles

- **Reading first, writing always safe**: Open a Person in Read mode for immediate comprehension while keeping note writing directly accessible and protecting unsaved drafts across browsing, faults, and exit.
- **Private local authority**: Keep all Workspace data local and offline-first; never upload private context, fetch remote assets on view, or allow imports to overwrite notes or Team names.
- **Explicit truth over silent guessing**: Preview imports before applying, preserve frozen Historical team context on Manager changes, report save and sync states honestly, and require deliberate whole-version choice on divergence.
- **Native Windows craft at scale**: Deliver a calm, familiar Windows desktop experience that stays responsive across 10,000+ People.
- **Dependable core over feature sprawl**: Favor reliable everyday lookup, navigation, and personal context over CRM workflows, collaborative sharing, or decorative dashboards.

## Accessibility & Inclusion

- **Current scope:** Internal tool for a small group of technically comfortable Windows 11 users who do not currently rely on Windows High Contrast themes or screen-reader / assistive-technology workflows. Do not prioritize High Contrast theme overrides or assistive-technology-only interactions as release blockers.
- **Preserved baselines:** Retain existing `AutomationProperties.AutomationId` and UI-automation test contracts, everyday keyboard efficiency (search, Back/Forward navigation, `Escape` dismissal, context-menu copy), DPI scaling, and resizable layouts down to the 700×500 minimum window without shrinking compact-mode text or requiring horizontal scrolling to read a profile.
