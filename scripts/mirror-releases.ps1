<#
.SYNOPSIS
    Mirrors a GitHub repository's release files into the static site, for downloads a browser can't make from GitHub.

.DESCRIPTION
    GitHub's release downloads have no CORS header, so the web app can't fetch them; GitHub Pages serves files with one.
    The files land in firmware/<owner>/<repository>/<tag>/ under the site, with manifest.json beside the tag folders
    listing every release and file (with its SHA-256).

    The files are kept in a cache folder (restored and saved by the workflow's cache action). A file is downloaded only
    when it isn't cached yet or GitHub's copy has changed (another asset id, update time, size or digest); files of
    releases or assets that are gone are removed from the cache. Without a releases list (GitHub couldn't be reached),
    the cached files and manifest are published as they are.

.PARAMETER Repo
    owner/repository, e.g. solosky/pixl.js.

.PARAMETER ReleasesJson
    The repository's releases from GitHub's API, as one JSON array (every page).

.PARAMETER CacheDir
    Where the downloaded files are kept between runs.

.PARAMETER OutputDir
    The site's folder.

.EXAMPLE
    gh api --paginate "repos/solosky/pixl.js/releases?per_page=100" | jq -s 'add' > releases.json
    ./scripts/mirror-releases.ps1 -Repo solosky/pixl.js -ReleasesJson releases.json -CacheDir .cache/firmware -OutputDir artifacts/web/Release
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$')] [string] $Repo,
    [string] $ReleasesJson,
    [Parameter(Mandatory)] [string] $CacheDir,
    [Parameter(Mandatory)] [string] $OutputDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$owner, $name = $Repo.Split('/')
$indexPath = Join-Path $CacheDir 'index.json'
$cachedManifestPath = Join-Path $CacheDir 'manifest.json'
New-Item -ItemType Directory -Path $CacheDir -Force | Out-Null

# A file or folder name safe on disk and in a URL as it is.
function Get-SafeName([string] $text) {
    $safe = $text -replace '[^A-Za-z0-9._-]', '_'
    if ($safe -match '^\.*$') { $safe = "_$safe" }
    return $safe
}

# ConvertFrom-Json turns ISO dates into DateTime; compare and store them as UTC round-trip strings.
function Get-Stamp($value) {
    if ($value -is [datetime]) { return $value.ToUniversalTime().ToString('o') }
    if ($null -eq $value) { return $null }
    return [string] $value
}

$index = @{}
if (Test-Path $indexPath) {
    $index = Get-Content $indexPath -Raw | ConvertFrom-Json -AsHashtable
}

$releases = $null
if ($ReleasesJson -and (Test-Path $ReleasesJson)) {
    try {
        $releases = @(Get-Content $ReleasesJson -Raw | ConvertFrom-Json)
    }
    catch {
        Write-Warning "The releases list couldn't be read: $_"
    }
}

$downloaded = 0
$failed = 0
if ($null -ne $releases) {
    $keep = [System.Collections.Generic.HashSet[string]]::new()
    $manifestReleases = foreach ($release in $releases) {
        if ($release.draft -or -not $release.tag_name) { continue }

        $folder = Get-SafeName $release.tag_name
        $assets = foreach ($asset in @($release.assets)) {
            $path = "$folder/$(Get-SafeName $asset.name)"
            $file = Join-Path $CacheDir $path
            $stamp = @{
                id         = $asset.id
                updated_at = Get-Stamp $asset.updated_at
                size       = [long] $asset.size
                digest     = $asset.digest
            }

            $cached = $index[$path]
            $current = $cached -and (Test-Path $file) -and (Get-Item $file).Length -eq $stamp.size -and
                $cached.id -eq $stamp.id -and (Get-Stamp $cached.updated_at) -eq $stamp.updated_at -and
                $cached.size -eq $stamp.size -and $cached.digest -eq $stamp.digest
            if (-not $current) {
                $partial = "$file.partial"
                try {
                    New-Item -ItemType Directory -Path (Split-Path $file) -Force | Out-Null
                    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $partial -Headers @{ 'User-Agent' = 'AmiiTag-mirror' } -MaximumRetryCount 3 -RetryIntervalSec 5
                    if ((Get-Item $partial).Length -ne $stamp.size) {
                        throw "it's $((Get-Item $partial).Length) bytes, GitHub says $($stamp.size)"
                    }

                    $hash = (Get-FileHash $partial -Algorithm SHA256).Hash.ToLowerInvariant()
                    if ($stamp.digest -match '^sha256:(?<hex>[0-9a-fA-F]{64})$' -and $Matches.hex.ToLowerInvariant() -ne $hash) {
                        throw "its SHA-256 doesn't match GitHub's digest"
                    }

                    Move-Item $partial $file -Force
                    $stamp.sha256 = $hash
                    $index[$path] = $stamp
                    $downloaded++
                    Write-Host "Downloaded $Repo $($release.tag_name)/$($asset.name)"
                }
                catch {
                    Remove-Item $partial, $file -Force -ErrorAction SilentlyContinue
                    $index.Remove($path)
                    $failed++
                    Write-Warning "$Repo $($release.tag_name)/$($asset.name) couldn't be downloaded, so it's left out: $_"
                    continue
                }
            }

            [void] $keep.Add($path)
            [ordered] @{
                name                 = $asset.name
                path                 = $path
                size                 = $index[$path].size
                sha256               = $index[$path].sha256
                updated_at           = Get-Stamp $index[$path].updated_at
                browser_download_url = $asset.browser_download_url
            }
        }

        [ordered] @{
            tag_name     = $release.tag_name
            name         = $release.name
            html_url     = $release.html_url
            published_at = Get-Stamp $release.published_at
            prerelease   = [bool] $release.prerelease
            assets       = @($assets)
        }
    }

    # Files of releases or assets that are gone.
    foreach ($path in @($index.Keys)) {
        if (-not $keep.Contains($path)) {
            Remove-Item (Join-Path $CacheDir $path) -Force -ErrorAction SilentlyContinue
            $index.Remove($path)
        }
    }

    Get-ChildItem $CacheDir -Directory -Recurse | Sort-Object { $_.FullName.Length } -Descending |
        Where-Object { -not (Get-ChildItem $_.FullName -Force) } | Remove-Item -Force

    $manifest = [ordered] @{
        repository = $Repo
        source     = "https://github.com/$Repo/releases"
        generated  = [datetime]::UtcNow.ToString('o')
        releases   = @($manifestReleases)
    }

    $index | ConvertTo-Json -Depth 4 | Set-Content $indexPath -Encoding utf8NoBOM
    $manifest | ConvertTo-Json -Depth 6 | Set-Content $cachedManifestPath -Encoding utf8NoBOM
}
elseif (Test-Path $cachedManifestPath) {
    Write-Warning "No releases list for $Repo; publishing the cached files and manifest."
}
else {
    Write-Warning "No releases list for $Repo and nothing cached; nothing is published."
    return
}

# The site: the cached files (every one is in the manifest) and the manifest, without the cache's index.
$site = Join-Path $OutputDir "firmware/$owner/$name"
if (Test-Path $site) { Remove-Item $site -Recurse -Force }
New-Item -ItemType Directory -Path $site -Force | Out-Null
Get-ChildItem $CacheDir -Force | Where-Object { $_.Name -ne 'index.json' } | Copy-Item -Destination $site -Recurse -Force

$published = (Get-Content $cachedManifestPath -Raw | ConvertFrom-Json).releases
$files = @($published | ForEach-Object { $_.assets }).Count
$message = "Mirrored $Repo`: $(@($published).Count) releases, $files files ($downloaded downloaded this run, $failed failed) in firmware/$owner/$name."
Write-Host $message -ForegroundColor Green
if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY $message }
