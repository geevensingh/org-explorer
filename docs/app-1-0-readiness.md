# App 1.0 readiness

Owner-approved direction from the December 10, 2026 grilling session.
This is a readiness policy, not implementation or release authorization.

## Audience and promise

1.0 serves the owner and a small group of technically comfortable Windows users.
The product remains an individual's private Workspace, not a collaborative,
multi-user product.
An unsigned initial installer is acceptable for this audience with explicit
warnings; authenticated updates remain required. Publicly trusted publisher
signing is not an additional 1.0 requirement.

1.0 means dependable existing core workflows, not feature completeness.
There is no fixed release deadline. Blocking decisions depend on demonstrated
severity, user impact, frequency, recoverability and practical workarounds;
an open product-defect ticket is not automatically a release blocker.

## Scope

Bounded improvements remain allowed before 1.0. They should preserve the private
Workspace model, avoid unnecessary storage/protocol redesign and not displace
release-critical work. Small effort alone does not establish small risk.

Evaluate People-tree usability first:

- Adaptive width: [#223](https://github.com/geevensingh/org-explorer/issues/223),
  then dependent [#224](https://github.com/geevensingh/org-explorer/issues/224),
  under [#221](https://github.com/geevensingh/org-explorer/issues/221).

This is a permitted enhancement, not mandatory 1.0 scope unless a demonstrated
gap materially impedes core browsing. Do not count umbrella and child tickets as
separate defects. Reporting-subtree actions
([#149](https://github.com/geevensingh/org-explorer/issues/149) and
[#151](https://github.com/geevensingh/org-explorer/issues/151)) are closed as
delivered per owner review; reopen only for a demonstrated gap.

The investigation established no need for a major new feature, a new telemetry
service or a new test suite. Support uses GitHub Issues and explicitly shared,
sanitized diagnostics, without automatic uploads of private People or notes.

## Release evidence

Use the existing installer/update and release-verification workflows and the
repository's required exact-candidate qualification. Do not add a separate human
acceptance pass. Follow [Testing](testing.md), its
[release reference](testing/release-and-manual.md), and
[Product releases](releasing.md); different workflows prove different boundaries.
Package rehearsal alone is not installed-update or complete release qualification.

Existing releases are real: GitHub listed v0.1.20, published December 9, 2026,
during this investigation. Do not treat older documentation saying no production
release exists as current evidence or rebuild the release process on that premise.

Passing required checks and reconciling genuine blockers precede the owner's
release decision. This document does not authorize publishing 1.0, adding a major
Release intent, merging a PR, weakening a required gate or changing a
Compatibility contract. Follow the [versioning rubric](agents/versioning.md).

## Issue reconciliation

Inventory what remains current, obsolete, already implemented but insufficiently
verified, or optional. Judge an issue against today's affected path and evidence,
not its title or historical acceptance wording.

Close obsolete investigations rather than retain them as open historical
obligations. An affected path's retirement, or demonstrated reliable passage of
the affected test in recent complete required runs, can justify closure without
proving the original failure's cause. One isolated pass does not establish
reliability for a previously intermittent timeout. Inspect existing evidence
first; no new stress campaign is required by this policy.

Keep original observations honest. Closure as obsolete is not a claim of causal
repair. A failure of a required gate on the actual candidate still needs attention.
Tracker changes require their own authorization. After this assessment the owner
closed #25 and the obsolete or delivered work #26, #50, #80, #133, #149, #151,
#184, #188 and #190 on December 10, 2026, and #123 and #223 as completed later
that day (UTC December 11).

## Point-in-time findings

The assessment used main commit
`3665663c576a1c0b4c5b759f6564903517b3baab`. These observations are not permanent
verdicts or proof that a later candidate is release-ready.

| Work | Observed status and next assessment |
| --- | --- |
| [#230](https://github.com/geevensingh/org-explorer/issues/230) | Concrete current CI-capacity failure: [run 48638581170](https://github.com/geevensingh/org-explorer/actions/runs/48638581170) passed 1,091 core tests but exceeded the inclusive 420-second lane ceiling at 420.43 seconds. The required aggregate failed. This is acceptance infrastructure evidence, not proof of a product defect. |
| [#175](https://github.com/geevensingh/org-explorer/issues/175) | Historical inherited high-resolution reading CI timeout, still open. Inspect current required-run reliability and the affected path before recommending retention or closure; do not automatically make it a product blocker. |
| [#221](https://github.com/geevensingh/org-explorer/issues/221), [#224](https://github.com/geevensingh/org-explorer/issues/224) | Open optional adaptive-width enhancement, not a defect or release blocker. [#223](https://github.com/geevensingh/org-explorer/issues/223) is closed as completed, but only on the integration branch `geevens-adaptive-tree-width`, not on `main`; #224 and joint delivery of the documentation with the behavior remain unfinished. |

Other items assessed here (#26, #50, #80, #123, #133, #149, #151, #184, #188, #190)
have since been closed by the owner as obsolete or delivered; closure is not a claim
of causal repair.

The reviewed evidence did not establish accepted-data loss or corruption,
privacy exposure, or unsafe updates in the current app. Those were hypothetical
severity examples, not findings or reasons to expand scope.

## Subsequent work and handoff

Next work is evidence-based issue reconciliation, resolution of actual current
acceptance failures and qualification through the existing release workflows.
Usability enhancements can proceed when independently authorized. Follow
[Documentation handoff](agents/documentation-handoff.md) before publishing
specs/tickets or implementing corresponding work.
