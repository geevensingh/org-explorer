---
name: implement
description: "Implement a piece of work based on a spec or set of tickets."
disable-model-invocation: true
---

Implement the work described by the user in the spec or tickets.

If the user passes a ticket reference, fetch it from the issue tracker and state its title before starting. If the reference is ambiguous, ask.

Call the Skill tool with "tdd" where possible, at pre-agreed seams.

Follow [Release versioning](../../../docs/agents/versioning.md) to evaluate **Release version** impact and **Compatibility contract** changes:

- Create and validate any required **Release intent** (when the change is non-patch or modifies a tracked **Compatibility contract**) and keep tracked **Compatibility contracts** synchronized with code changes before finishing.
- Never create or emit a `major`-resolving **Release intent** (`kind: "major"`, or `kind: "breaking"` once `>= 1.0.0`) without explicit owner authorization in the request or approved spec; stop and ask the owner instead.

Run typechecking regularly, single test files regularly, and the full test suite once at the end.

Once done, call the Skill tool with "code-review" to review the work.

Commit your work to the current branch.
