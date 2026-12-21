# Releasing Stride

The steps for every engine release: beta, first stable of an X.Y, or patch. How the workflow works is in [Release flow](versioning.md#release-flow).

1. **Start.** Run [Release](https://github.com/stride3d/stride/actions/workflows/release.yml) on `master` (or `master-X.Y` for a patch of an older version), with **deploy** ticked.
2. **Wait for the build.** Meanwhile, the release notes are written into a **draft GitHub release**. Only maintainers see a draft, at the top of the [Releases](https://github.com/stride3d/stride/releases) list. The run summary opens with the commands to install the packages, then how to review the draft and approve.
3. **Test the packages** with those commands, then uninstall them.
4. **Review the draft release.** To change it, click **Edit**, then **Save draft**. Never **Publish release**: Deploy publishes it as you saved it. A hidden `<!-- picture: ... -->` in a Highlights section says what screenshot would help: drag the picture into the editor in its place, or leave it. The summary of the **Release notes** job lists what needs you:
   - **Not in the upgrade guide yet** (a block at the end of Breaking and behavior changes): to keep a change, merge its section into `docs/upgrade/X.Y.md` (the summary has a draft of it). To drop it, delete its bullet from the draft.
   - **Links not live yet:** deploy the docs (step 5), or fix the link.
   - **Labels to check:** remove the label, or write the guide section. Optional.
   - *First beta of X.Y:* start `## Highlights` of `en/release-notes/X.Y.md` in stride-docs from the draft's tour. Optional for the beta.
   - *First stable of X.Y:* the release opens with those highlights, so finish them on stride-docs `master` first. If they changed after the draft was written, [regenerate it](#regenerate-the-notes), then edit.
   - *Patch release with a highlight:* add its `###` section to `## Highlights` of `X.Y.md` in stride-docs, with `Since Stride X.Y.Z` (this release) as its first line. Once it is on `master`, the release opens with the highlights that name it, so [regenerate](#regenerate-the-notes) if the draft was written before. When the release changes the feature of an existing section, add `, changed in X.Y.Z` to the line of that section instead: the release then shows the whole section. A small addition to a section that lists such changes is a bullet there, without it.
   - *Backport to an older X.Y:* its Changelog line or section in the page of that X.Y says it comes from the newer version, and links to the section of the newer page, even before that version is released. The newer page keeps it: its Highlights present the whole newer version against the previous one.
   - **Suggested Highlights:** once `X.Y.md` has Highlights, the model reviews them against the release, and the first release of X.Y against what the patches of the previous version shipped first too: the sections to add (with their `Since Stride` line for a patch release) and the ones to fix, as a diff and the whole section to paste. The release copies only what is on stride-docs `master`, so take what you want there, then [regenerate](#regenerate-the-notes).
5. **Deploy the docs** if the upgrade guide or the X.Y release notes changed: run [stride-docs-deploy-azure](https://github.com/stride3d/stride-docs/actions/workflows/stride-docs-deploy-azure.yml) on `master`, slot `production`. The release links to doc.stride3d.net, which a merge doesn't update.
6. **Approve Deploy** (on the run page, **Review deployments**, then `production`). It stops at once when a workflow file changed on the branch since the build, as GitHub would then refuse its tags (the Deploy of the tools too): run Release again from the branch. It then checks the draft: each bullet left under "Not in the upgrade guide yet" must now have its guide section, and each doc.stride3d.net link must work. If not, it stops before publishing anything: fix it, then re-run Deploy. Then it publishes the packages and the release.
7. **Announce.** The Deploy summary has the Discord post. For a stable release, it also has the Changelog entry: add it at the top of `## Changelog` in `en/release-notes/X.Y.md` of stride-docs, then deploy the docs again.

> [!WARNING]
> To edit a draft from a script, use `gh release edit <tag>`. An API update that doesn't send `tag_name` turns the tag of a draft into `untagged-...`. Deploy then stops and gives the command that puts the tag back.

## The tools: CLI, launcher, VS package

Run [Release CLI](https://github.com/stride3d/stride/actions/workflows/release-cli.yml), [Release Launcher](https://github.com/stride3d/stride/actions/workflows/release-launcher.yml) or [Release VS Package](https://github.com/stride3d/stride/actions/workflows/release-vspackage.yml) on `master` with **deploy** ticked. Their release notes are written into a draft release, which the run summary links to. Review it as above (**Edit**, then **Save draft**, never **Publish release**). Then approve Deploy: it pushes the packages to nuget.org and waits until nuget.org serves them, usually several minutes, so that `dotnet tool update` finds the new version once the release is out. It then pushes the tag (`cli/<version>`, `launcher/<version>`, `vspackage/<version>`) and publishes the draft. A launcher release also links its notes to the Windows setup. The tools' releases are never the "Latest" release: that is the engine's.

## Regenerate the notes

Run [Release Notes: Generate](https://github.com/stride3d/stride/actions/workflows/release-notes.yml) with `to` = `releases/<version>` and **apply-to-release** ticked. This works on a draft too. It replaces the whole body; the run summary keeps the old one, to copy your edits back.

## Special cases

- **Urgent release:** tick **skip-notes-check** when you start Release. Deploy's check then only warns, and drops the "Not in the upgrade guide yet" block.
- **Release run again for the same version** (a bug found while testing): if the draft was made for another commit, it gets new notes, and the summary keeps the old body.
