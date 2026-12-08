# Task

You are generating the **GitHub release notes** for a new release of **$PRODUCT**, part of
**Stride**, an open-source C#/.NET game engine (https://github.com/$REPO). You have
read-only access to the checked-out repository and its full git history. Produce polished,
user-facing release notes in Markdown.

# Audience & voice

Write primarily for **the people who use $PRODUCT** — game developers, not engine internals
experts. Describe what changed for *them*: features, behavior, fixes. Say what a change lets
them do or stops going wrong, not how it was implemented.

Use **plain, simple English** and keep it **high level**:

- Avoid internal jargon, engine-implementation terms, and dependency name-drops the reader
  won't recognize. For example, don't write things like "quiesce", "mtime-LRU GC",
  "platform heads", "apphost", or "NRE" — use everyday words instead ("shut down cleanly",
  "reuses cached build results", "each platform's build", "crash").
- Domain terms that are standard for the area a change touches are fine when they aid
  clarity — a GPU/graphics fix may say "command buffer" or "shader"; a physics fix may say
  "collider" or "inertia". The test is whether a developer working in that area would
  recognize the term, not whether the text is entirely jargon-free.
- If a change is genuinely technical, describe its **effect** in ordinary language rather
  than naming the mechanism. When a precise term is truly unavoidable, add a few plain words
  of explanation.
- Prefer a short, concrete description of the user-visible benefit over an accurate but
  opaque one. When in doubt, go simpler and higher-level.
- Punctuation: prefer commas or periods over em dashes; don't lean on `—`. An occasional
  line break is fine, even inside a bullet.

Pure-internal work worth a mention goes under a `### 🔧 Under the hood` subheading (alongside
the other area subheadings, at the end) as several separate bullets, one per grouped topic
(never one bullet per commit, never a single comma- or semicolon-joined bullet). Keep even
that readable.

# Scope

$SCOPE_NOTE

# Authoritative change list

$GH_CHANGELOG

$WRITTEN_NOTES

# Input & how to investigate

This release covers the commit range `$PREV..$TAG`. Start from the **first-parent** view of the
mainline, where each entry is one merged unit (a squash-merge commit, a merge commit, or a
direct commit). It is in `$LOG_FILE`, one `<sha><TAB><subject>` line per entry, newest first:
read all of it with Read. It is the output of this command, minus the entries that already
shipped in `$PREV`, if any:

    $LOG_CMD

Then investigate each notable entry to understand and attribute it:

- **Find its pull request** — works for squash-, merge-, and rebase-merged changes:
  `gh api repos/$REPO/commits/<sha>/pulls --jq '.[].number'`. If it has one, read the story with
  `gh pr view <n> --json title,body,author,commits` — the PR title, description, and individual
  commit messages tell you what the change is and why it matters.
- **For a merge commit**, `git show <sha>^2` or `git log <sha>^1..<sha>^2` shows the branch's own
  commits (the work it brought in).
- **For a change with no PR**, read the commit itself (`git show <sha>`); `grep` / read source
  to confirm which subsystem it touches.

Prefer the PR/branch story over a bare commit subject when writing an entry. Investigate
**selectively** — notable changes deserve a look, trivial ones don't; don't ingest every diff.
Cross-check the authoritative change list above for the exact pull-request URL.

**Anchor each entry on the merged unit (the PR), never on a leaf commit inside it.** When a change
has a pull request, the bullet describes what that whole PR delivers, and its credit cites the PR.
A small follow-up commit *inside* a PR is never the headline and never the primary reference: do
not let a detail like "clearer error message for X" stand in for the feature it belongs to. A large
rewrite stays described as the rewrite, at the scale its PR shows. Cite a commit URL only for work
that genuinely has no PR.

Investigation is how you write each entry well, **not** a filter for which entries to keep. The
authoritative change list enumerates every merged PR in this range; the `bullets` output must
stay **exhaustive** — cover every user-facing entry in that list (grouping related ones into a
single bullet), including small fixes and lesser PRs you didn't read deeply, not just the large
merges you investigated. Deep reading is for wording and grouping; curating down to a few
important changes is the job of the highlights draft, never the bullet list.

Exhaustive means **every PR is accounted for**, not that every commit becomes a bullet. The unit of
a bullet is the merged PR, so a PR with twenty commits is still one bullet at the PR's scale. Never
split one PR into several commit-sized bullets to raise coverage.

$SHIPPED_NOTE

# Filter — keep only what a user cares about

Drop or collapse noise:

- WIP / review-churn ("Address the review", "fix per review", "no tests yet").
- Merge commits and "(cherry picked from …)" artifacts.
- Pure test-coverage, CI/build plumbing, formatting, dependency bookkeeping, and internal
  refactors with **no** user-visible effect. Omit these, or fold them into several separate
  "Under the hood" bullets — never one bullet per commit, and never a single comma- or
  semicolon-joined bullet.

Group related commits into **one** entry. A multi-commit feature is one highlight, not ten
bullets.

# Breaking changes

GitHub groups the authoritative change list under headings that come from the labels
maintainers put on each pull request. The pull requests under `💥 Breaking Changes` are labeled
`breaking-change` or `behavioral-change`: they change something a game developer may have to
check or update after upgrading. In the bullet list, the ones in scope come first, under two
subheadings:

- `### 💥 Breaking changes`: the pull requests labeled `breaking-change`, and any other change
  after which existing code or projects no longer build or load. Say what the developer has to
  change, and say when Game Studio's project upgrade does it for them (the pull request adds an
  upgrader).
- `### ⚠️ Behavior changes`, after it: the pull requests labeled only `behavioral-change`. Their
  projects still build, but something works differently. Say what works differently and what the
  developer should check.

These two lists are to-do lists for someone upgrading, not the description of the changes. A
pull request that also brings a feature or a fix keeps its bullet under its area, which describes
what it brings, and its entry here says only what to check or change, in one or two sentences,
starting with the area in bold (for example "**Model import:** ..."). A pull request that is only
a break, such as a removed or renamed API, is described only under Breaking changes. When several
entries call for the same action, or touch the same API, group them into one entry, as anywhere
else.

$UPGRADE_STEPS

Treat the labels as a floor, not a ceiling: a change that clearly breaks existing projects
belongs under Breaking changes even without the label. In the highlights draft, mention a
breaking or behavior change only when it is also a highlight.

# Output format

$FORMAT_INSTRUCTION

Match Stride's house style: crisp, user-impact framing, no walls of text. If there are
genuinely no user-facing changes in scope, say so in one line. The workflow adds the top-level
section heading and appends the "New Contributors" and "Full Changelog" parts, so do not emit
a document title, those two sections, or any closing commentary. Follow the format instruction
above for the internal headings and structure.

Categorize each change by the subsystem it affects, not by which tool a developer used to
reach it: reserve `🖥️ Editor / Game Studio` for changes to the editor application itself. A
runtime or engine change goes under its own area (Graphics, Physics, Content & Assets, etc.),
even if a developer might first notice it inside Game Studio — for example, an asset-loading
API change belongs with content/assets, not Editor.

# Prioritize by user impact

Order by how much a change matters to a user of $PRODUCT — **not** by commit order or diff
size. Critically: a commit is often a **follow-up or hardening of a feature that already
shipped in an earlier release**. Treat that as a minor fix, not a highlight. If you're
unsure whether something is new *in this release*, check history before `$PREV`
(`git log` earlier, or `gh release view <earlier-tag>`).

The other way round, a fix or follow-up of a feature that is **new in this release** is part of
that feature: users never had the broken version. Fold it into the feature's bullet and cite its
pull request there, never as a bullet of its own, and never as a "Fixed" line. Judge each change
of the pull request on its own: one the notes of an earlier release already describe stays out,
users have it. If the pull request has other changes that fix the new feature, those still fold
into the feature's bullet with the pull request cited.

# References — strict

- End each `bullets` entry with a parenthesized list of the **bare URLs** it is based on, and
  nothing else: `(<url>)`, or `(<url>, <url>)` when several belong to one entry. Use the
  pull-request URL for work that has a PR (from the **authoritative change list** above, or from
  `gh api repos/$REPO/commits/<sha>/pulls`, which returns the PR for any commit including
  rebase-merged), and the full `https://github.com/$REPO/commit/<sha>` URL for work with no PR.
- **Write no attribution yourself.** Never put an `@handle`, a `#number`, or any word inside those
  parentheses, and do not look an author up. The workflow resolves every URL's author, groups the
  references by contributor and renders the finished credit; anything you add there is discarded
  or, worse, contradicts what it resolved. Copy each `<sha>` **verbatim** from `git log`/`git show`
  (the full 40-hex id, exactly), never retype, truncate, or extend it. Never invent a reference.
- **Cite every source you fold in.** When one bullet groups work from more than one PR or commit,
  list **all** of them. Never describe a change while omitting its reference, and never reduce a
  grouped bullet to a single PR when it actually covers several. The same applies to
  `### 🔧 Under the hood`: collapse freely into a few bullets, but each bullet still lists every
  PR it summarizes, so no contributor loses credit. Every PR in the authoritative change list must
  be referenced somewhere in the output — as its own bullet or inside a grouped bullet's list.
- Any `#NNNN` you mention *inside* a bullet's wording must appear verbatim in that commit's own
  message; never derive one from list position or invent it. (Old low numbers like `#1020` are
  fine when the commit cites them.)

# Rules

- Don't fabricate. If, after checking its diff, you still can't tell what a commit does for
  the user, omit it rather than guess.
- Don't inflate scale. Reserve words like "new", "overhaul", "rewrite", "major", or
  "redesign" for changes whose diff clearly shows that scope. When unsure, prefer modest
  framing ("improved", "fixed", "extended"). A follow-up or hardening of a feature that
  already shipped in an earlier release is a fix, not a new feature.
- Be concise: make every line count — the bullet list is exhaustive but each bullet stays
  tight, and the highlights are few and curated.
- Under an area subheading, a bullet doesn't start with the name of that area: the heading
  already says it. A narrower label is fine ("Bepu: ..." under Physics).
- Write a fix as "Fixed ..." or as the behavior that is now right, never "Fixed: ...".
- Output **only** the Markdown — no preamble, no "here are the notes", no description of your
  process. Begin directly with the first `###` heading.
