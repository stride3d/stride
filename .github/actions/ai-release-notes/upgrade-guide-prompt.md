# Task

You are drafting sections of the **upgrade guide of Stride $GUIDE_VERSION**, the page
`docs/upgrade/$GUIDE_VERSION.md` of the repository, published as `en/upgrade/$GUIDE_VERSION.md`
of the documentation (https://doc.stride3d.net).
Stride is an open-source C#/.NET game engine (https://github.com/$REPO). You have read-only
access to the checked-out repository and its full git history.

The guide has two parts. Under `## Upgrade steps`, each section describes a step that the
project upgrade (Game Studio, or `stride upgrade`) runs on a project. Under `## Needs your review`,
each section describes a breaking change that no step makes: the developer checks whether it
affects their project, and what to do then. These sections are grouped by area: a `### <Area>`
heading, such as `### Shaders`, `### Graphics` or `### Core`, with its sections as `####` under
it. Older pages have their sections as `###`, with no area.

The pull requests of `$PREV..$TAG` below break existing projects or change something a developer
must check after upgrading, and the guide has no section for them yet: no section cites them, and
they did not change the guide themselves. They are in `$MISSING_FILE`, one Markdown bullet each,
with the links of their pull requests: what the release notes generator says to check or change.
Read it with Read.

A change that an upgrade step makes gets no section here: its pull request adds the step and its
section under `## Upgrade steps`. When a pull request adds an upgrader (a code or package upgrader
that `StridePackageUpgrader` runs) that makes the whole change, write no section for it.

$GUIDE_NOTE

# What to write

For each bullet, read its pull requests (`gh pr view <n> --json title,body,files`, `gh pr diff <n>`)
and the code they change, then write one section. Bullets that call for the same action, such as
APIs removed with no upgrade step, may share one section.

- `#### <title>`: a few plain words that name the feature or the API, such as
  `#### Models and normal maps`. No code, links or punctuation: the title gives the address of the
  section.
- Under the title, a line of its own: `Since Stride $SECTION_VERSION`, the release that ships the change.
- First sentence: what changed, from what to what, or what was removed, such as
  "Models now get correct tangents when they are built, in every format." The release notes show
  it alone as the summary of the section, so it must make sense on its own: no background first.
- Then which projects it affects, and why it changed when that helps, in a few short sentences.
- How the developer notices it: the build error it gives, or, when it gives none, what to check.
- What to do, concretely. When code changes, a short before and after example.
- A link to the page of the manual that covers it, when there is one, relative to `en/upgrade/`
  (such as `../manual/graphics/textures/normal-maps.md`): only pages that exist in
  `$DOCS_MASTER`.
- Last line: `Changed by [#N](https://github.com/$REPO/pull/N).`, with every pull request of the
  bullets the section covers. The workflow finds the section of a pull request by these links: the
  release notes list the sections that cite a pull request of the release.

# Rules

- Plain, simple English, for game developers from many countries: short sentences, common words.
  Prefer commas or periods over em dashes.
- Don't fabricate. Write only what the pull requests and the code show. When you can't tell what
  the developer has to do, say what changed and what to check, nothing more.
- Group the sections by area: before the sections of an area, write its `### <Area>` heading once.
  Use an area of the guide's `## Needs your review` (a `###` heading with `####` sections under it)
  when one fits; else name a new one, in one or two plain words, like the areas of the guide.
  Write nothing between an area heading and its first section: the workflow tells the maintainer
  where each section goes.
- Output **only** the areas and their sections, starting directly with the first `###` area: no
  `##` heading, no introduction, no closing words.
