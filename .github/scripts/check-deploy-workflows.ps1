# Stops a Deploy before it signs or publishes anything when it could not push its tags. Deploy tags the commit it built,
# and GitHub refuses the stride-release app, which has no workflows permission, a tag of a commit whose workflow files
# differ from those at the tip of its branch. A tag that already exists is not pushed again, so it doesn't count.
param(
    [Parameter(Mandatory)][string]$Branch,
    [Parameter(Mandatory)][string[]]$Tags
)

$toPush = @($Tags | Where-Object { $_ -and -not (git tag --list $_) })
if ($toPush.Count -eq 0) {
    echo "The tags $($Tags -join ', ') exist already: Deploy pushes no tag."
    exit 0
}

git fetch --quiet origin $Branch
if ($LASTEXITCODE -ne 0) { exit 1 }
$changed = @(git diff --name-only $env:GITHUB_SHA FETCH_HEAD -- .github/workflows)
if ($LASTEXITCODE -ne 0) { exit 1 }
if ($changed.Count -gt 0) {
    echo "::error title=Workflows changed since this build::$Branch has other workflow files than this build ($($env:GITHUB_SHA.Substring(0, 10))): $($changed -join ', '). GitHub would refuse the push of $($toPush -join ' and '). Nothing was signed or published: run the release again from $Branch."
    exit 1
}
echo "The workflow files of this build are those of ${Branch}: Deploy can push $($toPush -join ' and ')."
