# check-doc-links.ps1 -Body <file>
#
# Checks that each link of a release body to doc.stride3d.net answers, and that its #anchor is on the page: the
# upgrade guide and the release notes are only there once stride-docs is deployed, which a merge doesn't do. HTML
# comments are left out; GitHub links aren't checked. Prints one Markdown bullet per link that fails, nothing when
# all answer.
param(
    [Parameter(Mandatory)][string]$Body
)
$ErrorActionPreference = 'Stop'

$text = [regex]::Replace([IO.File]::ReadAllText($Body).Replace("`r", ''), '<!--.*?-->', '', 'Singleline')

# Each page once, with the anchors that the body links to.
$pages = [ordered]@{}
foreach ($m in [regex]::Matches($text, 'https://doc\.stride3d\.net/[^\s<>()\[\]"''`]*')) {
    $url = $m.Value.TrimEnd('.', ',', ';', ':', '!', '?')
    $page, $anchor = $url.Split('#', 2)
    if (-not $pages.Contains($page)) { $pages[$page] = [Collections.Generic.List[string]]::new() }
    if ($anchor -and -not $pages[$page].Contains($anchor)) { $pages[$page].Add($anchor) }
}

# A query of its own and no-cache, so that a page deployed minutes ago isn't read from a stale cache of the CDN.
$check = [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')
$headers = @{ 'Cache-Control' = 'no-cache'; 'Pragma' = 'no-cache' }
foreach ($page in $pages.Keys) {
    $uri = "$page$(if ($page.Contains('?')) { '&' } else { '?' })check=$check"
    try {
        $response = Invoke-WebRequest -Uri $uri -Headers $headers -SkipHttpErrorCheck -MaximumRetryCount 2 -RetryIntervalSec 10 -TimeoutSec 60
    }
    catch {
        "- <$page>: no answer ($($_.Exception.Message))"
        continue
    }
    if ($response.StatusCode -ne 200) {
        "- <$page>: HTTP $($response.StatusCode)"
        continue
    }
    foreach ($anchor in $pages[$page]) {
        $id = [regex]::Escape([Uri]::UnescapeDataString($anchor))
        if ($response.Content -notmatch "\s(id|name)\s*=\s*[""']?$id[""'\s/>]") { "- <$page#$anchor>: the page has no such anchor" }
    }
}
