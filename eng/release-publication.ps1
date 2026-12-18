function Get-ReleaseAssetSet {
    param([string]$Version, [string]$Channel, [string]$Commit)

    $root = Join-Path 'artifacts/preview' $Version
    $manifest = Get-Content -LiteralPath (Join-Path $root 'manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.version -cne $Version -or $manifest.channel -cne $Channel.ToLowerInvariant() -or
        $manifest.repositoryCommit -cne $Commit -or $manifest.consumerSmoke -cne 'passed') {
        throw 'The package manifest differs from the verified release identity.'
    }

    $paths = @('manifest.json', 'support-matrix.md', 'sbom.spdx.json' | ForEach-Object { Join-Path $root $_ })
    foreach ($package in @('CfSharp', 'CfSharp.Native', 'CfSharp.Storage.Sqlite')) {
        $paths += Join-Path $root "packages/$package.$Version.nupkg"
        $paths += Join-Path $root "packages/$package.$Version.snupkg"
    }
    $digests = @{}
    foreach ($path in $paths) {
        $hash = Get-FileHash -LiteralPath $path -Algorithm SHA256
        $digests[(Split-Path -Leaf $path)] = 'sha256:' + $hash.Hash.ToLowerInvariant()
    }
    @{ Paths = $paths; Digests = $digests }
}

function Assert-ReleaseDigests {
    param($Expected, $Actual)

    if ($Expected.Count -ne 9 -or $Actual.Count -ne $Expected.Count) {
        throw 'The release does not contain the expected package set.'
    }
    foreach ($name in $Expected.Keys) {
        if (-not $Actual.Contains($name) -or $Actual[$name] -cne $Expected[$name]) {
            throw "The release asset '$name' differs from the verified candidate."
        }
    }
}

function Assert-ReleaseTag {
    param([string]$Tag, [string]$Commit)

    $tagCommit = gh api "repos/$env:GITHUB_REPOSITORY/commits/refs%2Ftags%2F$Tag" --jq '.sha'
    if ($LASTEXITCODE -ne 0 -or $tagCommit -cne $Commit) {
        throw "The release tag '$Tag' does not point to $Commit."
    }
}

function Get-VerifiedGitHubRelease {
    param([string]$Tag, [bool]$Preview, $Digests)

    $releaseJson = gh release view $Tag --repo $env:GITHUB_REPOSITORY --json assets,isDraft,isPrerelease,url
    if ($LASTEXITCODE -ne 0) { throw "Could not read the staged release for '$Tag'." }
    $release = $releaseJson | ConvertFrom-Json
    if ($release.isPrerelease -ne $Preview) { throw "Unexpected release channel for '$Tag'." }
    $actual = @{}
    foreach ($asset in $release.assets) {
        if ($asset.state -cne 'uploaded' -or $actual.Contains($asset.name)) {
            throw "The release asset '$($asset.name)' is incomplete or duplicated."
        }
        $actual[$asset.name] = $asset.digest
    }
    Assert-ReleaseDigests $Digests $actual
    $release
}

function New-VerifiedReleaseDraft {
    param([string]$Version, [string]$Channel, [string]$Commit, $Digests)

    $checkedCommit = git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $checkedCommit -cne $Commit) {
        throw 'Publication must use the exact verified release commit.'
    }
    $assets = Get-ReleaseAssetSet $Version $Channel $Commit
    Assert-ReleaseDigests $Digests $assets.Digests

    $tag = "v$Version"
    $preview = $Channel -ceq 'Preview'
    $tagRefs = gh api "repos/$env:GITHUB_REPOSITORY/git/matching-refs/tags/$tag"
    if ($LASTEXITCODE -ne 0) { throw "Could not check for release tag '$tag'." }
    $existingTag = $tagRefs | ConvertFrom-Json | Where-Object { $_.ref -ceq "refs/tags/$tag" }
    if (-not $existingTag) {
        $branch = if ($preview) { 'develop' } else { 'main' }
        $branchCommit = gh api "repos/$env:GITHUB_REPOSITORY/git/ref/heads/$branch" --jq '.object.sha'
        if ($LASTEXITCODE -ne 0 -or $branchCommit -cne $Commit) {
            throw "The release commit is no longer the tip of $branch. Automatic tag creation requires the current branch commit."
        }
        gh api --method POST "repos/$env:GITHUB_REPOSITORY/git/refs" -f "ref=refs/tags/$tag" -f "sha=$Commit" --silent
        if ($LASTEXITCODE -ne 0) { throw "Could not create release tag '$tag'." }
    }
    Assert-ReleaseTag $tag $Commit

    $notes = "This $($Channel.ToLowerInvariant()) package set was built from commit $Commit. " +
        "[Release verification]($env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/actions/runs/$env:GITHUB_RUN_ID)."
    $arguments = @('release', 'create', $tag) + $assets.Paths + @('--draft', '--verify-tag', '--repo', $env:GITHUB_REPOSITORY,
        '--title', "CfSharp $Version", '--notes', $notes)
    if ($preview) { $arguments += @('--prerelease', '--latest=false') }
    gh @arguments
    if ($LASTEXITCODE -ne 0) { throw "Could not stage the GitHub release for '$tag'." }

    $release = Get-VerifiedGitHubRelease $tag $preview $Digests
    if (-not $release.isDraft) { throw "The release '$tag' is already public." }
}

function Publish-VerifiedReleaseDraft {
    param([string]$Version, [string]$Channel, [string]$Commit, $Digests)

    $tag = "v$Version"
    $preview = $Channel -ceq 'Preview'
    Assert-ReleaseTag $tag $Commit
    $release = Get-VerifiedGitHubRelease $tag $preview $Digests
    if ($release.isDraft) {
        $latest = if ($preview) { '--latest=false' } else { '--latest' }
        gh release edit $tag --repo $env:GITHUB_REPOSITORY --verify-tag --draft=false $latest
        if ($LASTEXITCODE -ne 0) { throw "Could not publish the staged release for '$tag'." }
    }
    "GitHub release: $($release.url)" >> $env:GITHUB_STEP_SUMMARY
}
