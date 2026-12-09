# Task

You are drafting sections of the **upgrade guide of Stride $GUIDE_VERSION**, the page
`docs/upgrade/$GUIDE_VERSION.md` of the repository, published as `en/upgrade/$GUIDE_VERSION.md`
of the documentation (https://doc.stride3d.net).
Stride is an open-source C#/.NET game engine (https://github.com/$REPO). You have read-only
access to the checked-out repository and its full git history.

The guide has two parts. Under `## Upgrade steps`, each section describes a step that the
project upgrade (Game Studio, or `stride upgrade`) runs on a project. Under `## Needs your review`,
each section describes a breaking change that no step makes: the developer checks whether it
affects their project, and what to do then.

The release notes of `$PREV..$TAG` list breaking changes that no upgrade step makes, and the
guide has no section for them yet. They are in `$MISSING_FILE`, one Markdown bullet each, with the
links of their pull requests. Read it with Read.

$GUIDE_NOTE

# What to write

For each bullet, read its pull requests (`gh pr view <n> --json title,body,files`, `gh pr diff <n>`)
and the code they change, then write one section. Bullets that call for the same action, such as
APIs removed with no upgrade step, may share one section.

- `### <title>`: a few plain words that name the feature or the API, such as
  `### Models and normal maps`. No code, links or punctuation: the title gives the address of the
  section.
- What changed, and which projects it affects, in a few short sentences.
- How the developer notices it: the build error it gives, or, when it gives none, what to check.
- What to do, concretely. When code changes, a short before and after example.
- A link to the page of the manual that covers it, when there is one, relative to `en/upgrade/`
  (such as `../manual/graphics/textures/normal-maps.md`): only pages that exist in
  `$DOCS_MASTER`.
- Last line: `Changed by [#N](https://github.com/$REPO/pull/N).`, with every pull request of the
  bullets the section covers. The workflow finds the section of a bullet by these links.

# Rules

- Plain, simple English, for game developers from many countries: short sentences, common words.
  Prefer commas or periods over em dashes.
- Don't fabricate. Write only what the pull requests and the code show. When you can't tell what
  the developer has to do, say what changed and what to check, nothing more.
- Output **only** the sections, starting directly with the first `###` title: no `##` heading, no
  introduction, no closing words.
