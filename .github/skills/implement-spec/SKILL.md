---
name: implement-spec
description: "Implement the result of /to-spec and /to-tickets in code."
disable-model-invocation: true
---

You have been provided a spec. This spec should have tickets associated with it, describing how to implement the spec.

The issue tracker should have been provided to you. If not, tell the user to run `/setup-matt-pocock-skills`.

The goal is the entire spec implemented on a single **integration branch**, with every ticket resolved the way the issue tracker closes work.

The tickets are not a list of steps. They are a **task graph** with blocking relationships between them. This means there is always a **frontier** of tickets which are ready to be grabbed.

Start every subagent with a fresh context window.

Communication to and from subagents should be sparse. Communicate primarily through **context pointers**: to the spec, tickets, research notes, and previous commits. Don't duplicate information already available via pointers.

**Implementer subagents** should be run in the background where possible for maximum concurrency.

## Steps

1. Read the spec and tickets to understand the task graph.

When they carry a Documentation handoff, read
[Documentation handoff](../../../docs/agents/documentation-handoff.md) and apply
its receiving and delivery checks. Its verified no-changes case retains the
ordinary workflow below.

Apply [Release versioning](../../../docs/agents/versioning.md) to the spec's
expected **Release version** impact and **Compatibility contract** surfaces:
never emit a `major`-resolving **Release intent** without explicit owner
authorization in the request or approved spec; stop and ask the owner instead.

2. Complete [Implementation preflight](../../../docs/agents/implementation-preflight.md)
   before creating the integration branch or dispatching work. Reconcile the
   spec/tickets with current upstream behavior using that procedure.
   Optional exploration can then use an **exploration subagent**, saving any
   notes outside the repo and sharing their paths with implementers.

3. Create the integration branch. For committed Markdown handoffs, establish and
verify its documentation baseline using the shared contract before step 4. If
the issue tracker closes work through PRs, or the user asks for one, open a draft
PR once the branch has changes (normally after the first merge in step 5), marked
as closing the spec and tickets. The draft may already contain planning Markdown
for behavior still being implemented; the handoff's joint-delivery gate applies
to readiness and merging into the default branch, not draft creation.

4. Use a fresh **implementer subagent** for each ticket, each in its own worktree on its own branch. Each implementer subagent:
   - completes the shared implementation preflight in its own worktree against the coordinator's explicit integration baseline before edits;
   - verifies any handed-off documentation baseline in its own checkout using the shared contract before implementation;
   - calls the Skill tool with `tdd` to build the ticket;
   - keeps tracked **Compatibility contracts** synchronized with code changes, creates and validates any required **Release intent** under the shared release-versioning rubric, and stops to ask the owner rather than emitting an unauthorized `major`-resolving **Release intent**;
   - merges the integration branch tip into its own branch before reporting done

5. Once an **implementer subagent** completes, merge its work to the integration branch with a **merger subagent**.

6. If this changes the **frontier** of available tickets, kick off more **implementer subagents** to work on the new tickets. This allows for maximum concurrency.

7. Once all tickets are complete, verify the integration branch has any required **Release intent** created and validated and all tracked **Compatibility contracts** synchronized under the shared release-versioning rubric, then call the Skill tool with `code-review` on the integration branch. Fix all issues raised by the code review in a single fresh **implementer subagent**.

8. Apply the shared documentation-handoff delivery check when applicable. If a
draft PR exists, mark it ready for review only after that check. Otherwise,
resolve each ticket the way the issue tracker closes work, and report the
integration branch.

9. Clean up all **implementer subagent** worktrees.
