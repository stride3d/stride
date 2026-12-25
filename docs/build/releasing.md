# Releasing Stride

The steps for every engine release: beta, first stable of an X.Y, or patch. How the workflow works is in [Release flow](versioning.md#release-flow).

1. **Prepare the highlights** if this release has some: see [Highlights](#highlights).
2. **Start.** Run [Release](https://github.com/stride3d/stride/actions/workflows/release.yml) on `master` (or `master-X.Y` for a patch of an older version), with **deploy** ticked.
3. **Test the packages** once they are built. The run summary has the commands to install them. Uninstall them afterwards.
4. **Review the [draft release](https://github.com/stride3d/stride/releases)**: see [Review the draft](#review-the-draft).
5. **Deploy the docs** if the upgrade guide changed. Run [stride-docs-deploy-azure](https://github.com/stride3d/stride-docs/actions/workflows/stride-docs-deploy-azure.yml) on `master`, slot `production`. The release notes pages need no run: a merge in stride-docs deploys them.
6. **Approve Deploy.** On the run page, click **Review deployments**, then `production`. It checks the draft, then publishes the packages and the release. If it fails, see [If Deploy stops](#if-deploy-stops).
7. **Announce.** Post the Discord text of the Announce summary.
8. **Update the Changelog.** Review and merge the stride-docs pull request that the Announce summary links to. The merge deploys the page.

## Review the draft

The **Release notes** job writes the notes into a draft release, which only maintainers see. To change it, click **Edit**, then **Save draft**.

> [!WARNING]
> Never click **Publish release**: Deploy publishes the draft as you saved it.

The summary of the job lists what needs you:

- **Not in the upgrade guide yet:** to keep a change, merge its section into `docs/upgrade/X.Y.md` (the summary has a draft of it). To drop it, delete its bullet from the draft.
- **No release notes page:** create it (see [Highlights](#highlights)), then [regenerate the notes](#regenerate-the-notes).
- **Links not live yet:** deploy the docs, or fix the link.
- **Suggested Highlights:** take what you want into the [highlights](#highlights), then [regenerate the notes](#regenerate-the-notes).
- **Labels to check** (optional): remove the label, or write the guide section.

A hidden `<!-- picture: ... -->` in the draft says what screenshot would help there (optional). Drag the picture into the editor in its place.

> [!NOTE]
> To edit a draft from a script, use `gh release edit <tag>`. An API update that doesn't send `tag_name` makes the draft lose its tag, and Deploy then doesn't find it.

## Highlights

The highlights are in `## Highlights` of `en/release-notes/X.Y.md` in stride-docs. The release copies them from `master` when its notes are written. If you change them later, [regenerate the notes](#regenerate-the-notes).

- **First beta of X.Y:** create the page before you start the release, with a first version of the highlights and an empty `## Changelog`. Add it to `toc.yml` next to it.
- **First stable of X.Y:** finish them before you start the release, which opens with them.
- **Patch with a new highlight:** add a `###` section, with `Since Stride X.Y.Z` (this release) as its first line.
- **Patch that changes an existing highlight:** add `, changed in X.Y.Z` to the `Since Stride` line of its section. The release then shows the whole section.
- **Patch with a small addition:** when the section has a list of such changes, add a bullet there. The release doesn't show it.

A feature backported to an older X.Y stays in the highlights of the newer version. In the page of the older one, its Changelog line or section says that it comes from the newer version, and links to its section there, even before that version is released.

## Regenerate the notes

Run [Release Notes: Generate](https://github.com/stride3d/stride/actions/workflows/release-notes.yml) with `to` = `releases/<version>` and **apply-to-release** ticked. It works on a draft too.

It replaces the whole body, your edits included. The run summary keeps the old body, to copy them back.

## If Deploy stops

These checks run before anything is signed or published:

- **A workflow file changed on the branch since the build:** GitHub would refuse the tags. Run Release again from the branch.
- **A change is still under "Not in the upgrade guide yet", or a link isn't live:** fix it as in [Review the draft](#review-the-draft), then re-run Deploy.
- **The draft lost its tag:** run the command that the error gives, then re-run Deploy.

## Special cases

- **Urgent release:** tick **skip-notes-check** when you start Release. The check of the notes then only warns, and Deploy drops the "Not in the upgrade guide yet" block.
- **Release run again for the same version** (a bug found while testing): a draft made for another commit gets new notes. The summary keeps the old body, to copy your edits back.

## The tools: CLI, launcher, VS package

1. **Start.** Run [Release CLI](https://github.com/stride3d/stride/actions/workflows/release-cli.yml), [Release Launcher](https://github.com/stride3d/stride/actions/workflows/release-launcher.yml) or [Release VS Package](https://github.com/stride3d/stride/actions/workflows/release-vspackage.yml) on `master`, with **deploy** ticked. The launcher is signed while it builds, so its build needs an approval too.
2. **Review the draft release**, which the run summary links to. Edit it as [for the engine](#review-the-draft).
3. **Approve Deploy.** It pushes the packages, waits until nuget.org serves them (usually several minutes), then pushes the tag and publishes the release.

What differs from the engine:

- The tags are `cli/<version>`, `launcher/<version>` and `vspackage/<version>`. These releases are never the "Latest" one, which is the engine's.
- Deploy adds a link to the Windows setup to the notes of a launcher release.
- Deploy stops only for a changed workflow file, and doesn't check the notes. If it doesn't find the draft, it publishes the release with the git log as its notes: copy the notes from the draft, then delete the draft.
