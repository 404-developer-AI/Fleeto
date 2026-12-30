<#
.SYNOPSIS
    Signs and publishes a Fleeto release that the release workflow left as a draft on GitHub.

.DESCRIPTION
    Runs on a Steaan workstation with the release private key, never in CI or on a VPS (deploy/RELEASING.md):
      1. finds the commit of the tag, and checks that it is on main, that CI passed for it, and that this checkout is that commit
         without changes;
      2. downloads the script and manifest.json from the draft, and compares them with the files the workflow run of that commit kept;
      3. checks the manifest field by field and shows it with the SHA-256 of both files;
      4. checks that the script trusts exactly the release keys that are expected, the key used here first;
      5. signs both files with openssl, verifies the signatures, uploads them and, after confirmation, publishes the release.
    No code of the repository but this script runs while the key is in use.

.EXAMPLE
    pwsh deploy/sign-release.ps1 -Version 0.2.0-alpha.2 -Key <path-to-keys>/test-release/release-signing.key

.EXAMPLE
    pwsh deploy/sign-release.ps1 -Version 1.0.0 -Key "pkcs11:object=steaan-release" -PublicKey <path-to-keys>/release-signing.pub

.EXAMPLE
    pwsh deploy/sign-release.ps1 -Product status-host -Version 0.1.0 -Key <path-to-keys>/test-release/release-signing.key
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    # release-signing.key, a PEM file, or the pkcs11: address of the key on a hardware token (openssl asks for its PIN).
    [Parameter(Mandatory)] [string] $Key,
    # Defaults to release-signing.pub next to the private key.
    [string] $PublicKey,
    # The install key (RSA 3072, a PEM file or a pkcs11: address), needed once deploy/keys/install-public-key.txt holds its public half.
    [string] $InstallKey,
    # Lists every release key an install.sh may trust, one per line. Defaults to trusted-release-keys.txt next to the public key; needed
    # only when there is a standby key.
    [string] $TrustedKeys,
    [string] $Repository = '404-developer-AI/Fleeto',
    # The status host (MD-Files/STATUS-PAGES.md) has its own version, tag and manifest.
    [ValidateSet('fleeto', 'status-host')] [string] $Product = 'fleeto'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Fail([string] $cause, [string] $next) {
    Write-Host "Error: $cause" -ForegroundColor Red
    if ($next) { Write-Host "       $next" }
    exit 1
}

function Invoke-Checked([string] $what, [scriptblock] $command) {
    & $command
    if ($LASTEXITCODE -ne 0) { Fail "$what failed (exit code $LASTEXITCODE)." 'See the output above.' }
}

function Get-Sha256([string] $path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }

# Get-KeyLines <file>: the lines that are not empty and not a comment.
function Get-KeyLines([string] $path) {
    @(Get-Content -LiteralPath $path | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
}

$versionPattern = '^\d+\.\d+\.\d+(-[0-9A-Za-z]{1,10}(\.[0-9A-Za-z]{1,10}){0,4})?\z'
if ($Version -notmatch $versionPattern) {
    Fail "'$Version' is not a version." 'Use the form 0.2.0 or 0.2.0-alpha.2, without the v.'
}
$isStatusHost = $Product -eq 'status-host'
$scriptName = if ($isStatusHost) { 'status-host.sh' } else { 'install.sh' }
$workflow = if ($isStatusHost) { 'status-host-release.yml' } else { 'release.yml' }
$tag = if ($isStatusHost) { "status-host-v$Version" } else { "v$Version" }
$repoRoot = Split-Path -Parent $PSScriptRoot
$onToken = $Key.StartsWith('pkcs11:')
if (-not $onToken -and -not (Test-Path -LiteralPath $Key)) { Fail "The private key $Key does not exist." 'Pass the path of release-signing.key with -Key.' }
if (-not $PublicKey) {
    if ($onToken) { Fail 'With a hardware token the public key has to be named.' 'Pass release-signing.pub with -PublicKey.' }
    $PublicKey = Join-Path (Split-Path -Parent $Key) 'release-signing.pub'
}
if (-not (Test-Path -LiteralPath $PublicKey)) { Fail "The public key $PublicKey does not exist." 'Pass release-signing.pub with -PublicKey.' }
if (-not $TrustedKeys) { $TrustedKeys = Join-Path (Split-Path -Parent $PublicKey) 'trusted-release-keys.txt' }
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { Fail 'The GitHub CLI (gh) is not installed.' 'Install it and run gh auth login.' }
$openssl = (Get-Command openssl -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1)?.Source
if (-not $openssl) {
    $openssl = @('C:/Program Files/Git/ucrt64/bin/openssl.exe', 'C:/Program Files/Git/mingw64/bin/openssl.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $openssl) { Fail 'openssl is not installed.' 'Install OpenSSL 3 (it comes with Git for Windows) and try again.' }

# 1. The commit.
$reference = gh api "repos/$Repository/git/ref/tags/$tag" --jq '.object.type + " " + .object.sha'
$type, $commit = "$reference" -split ' '
# An annotated tag is an object of its own that names the commit.
if ($LASTEXITCODE -eq 0 -and $type -eq 'tag') { $commit = gh api "repos/$Repository/git/tags/$commit" --jq .object.sha }
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}\z') { Fail "The tag $tag does not exist on GitHub." 'Push the tag first (deploy/RELEASING.md).' }
$position = gh api "repos/$Repository/compare/main...$commit" --jq .status
if ($LASTEXITCODE -ne 0 -or $position -notin @('identical', 'behind')) { Fail "The commit of $tag ($commit) is not on main." 'Do not sign it: only a commit of main is released.' }
$ciRuns = gh api "repos/$Repository/actions/workflows/ci.yml/runs?head_sha=$commit&branch=main&event=push&status=success" --jq .total_count
if ($LASTEXITCODE -ne 0 -or $ciRuns -notmatch '^[1-9]\d*\z') { Fail "CI has not passed on main for commit $commit." 'Do not sign it: wait for CI, then run the workflow of the tag again.' }
$head = git -C $repoRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -ne $commit) { Fail "This checkout is at $head, not at the commit of $tag ($commit)." "Run: git checkout $tag" }
$changes = git -C $repoRoot status --porcelain
if ($LASTEXITCODE -ne 0 -or $changes) { Fail 'This checkout has changes that are not in the release.' 'Use a clean checkout of the tag, so this script and the keys in deploy/keys are the reviewed ones.' }

$release = gh release view $tag --repo $Repository --json isDraft,isPrerelease | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { Fail "Release $tag does not exist on GitHub." "Wait for the workflow of the tag to finish (gh run list --workflow $workflow)." }
if (-not $release.isDraft) { Fail "Release $tag is already published." 'A published release is not signed again; make a new version instead.' }
$runs = gh api "repos/$Repository/actions/workflows/$workflow/runs?head_sha=$commit&event=push&status=success" | ConvertFrom-Json
$run = "$(@($runs.workflow_runs | Where-Object { $_.head_branch -ceq $tag } | ForEach-Object { $_.id }) | Select-Object -First 1)"
if ($LASTEXITCODE -ne 0 -or $run -notmatch '^\d+\z') { Fail "There is no successful run of $workflow for $tag at commit $commit." 'Do not sign it: run the workflow of the tag again.' }

$work = Join-Path ([System.IO.Path]::GetTempPath()) "fleeto-sign-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $work | Out-Null
if (-not $IsWindows) { chmod 700 $work }
try {
    # 2. The draft must hold exactly what the workflow run kept.
    $draft = Join-Path $work 'draft'
    $built = Join-Path $work 'built'
    New-Item -ItemType Directory -Path $draft, $built | Out-Null
    Invoke-Checked 'Downloading the release files' {
        gh release download $tag --repo $Repository --dir $draft --pattern $scriptName --pattern manifest.json --pattern SHA256SUMS
    }
    Invoke-Checked 'Downloading the files the workflow kept' {
        gh run download $run --repo $Repository --name "$Product-$Version-unsigned" --dir $built
    }
    $installSh = Join-Path $draft $scriptName
    $manifestPath = Join-Path $draft 'manifest.json'
    $sums = @{}
    foreach ($line in Get-Content -LiteralPath (Join-Path $draft 'SHA256SUMS')) {
        if ($line -cmatch '^([0-9a-f]{64})\s+\*?(?:\./releases/[^/]+/)?(install\.sh|status-host\.sh|manifest\.json)\z') { $sums[$Matches[2]] = $Matches[1] }
    }
    foreach ($name in @($scriptName, 'manifest.json')) {
        $actual = Get-Sha256 (Join-Path $draft $name)
        if (-not $sums.ContainsKey($name)) { Fail "SHA256SUMS of the draft does not list $name." 'Do not sign it: run the workflow of the tag again.' }
        if ($sums[$name] -ne $actual) { Fail "$name does not match SHA256SUMS of the draft." 'Do not sign it: run the workflow of the tag again.' }
        $kept = @(Get-ChildItem -LiteralPath $built -Recurse -File -Filter $name)
        if ($kept.Count -ne 1 -or (Get-Sha256 $kept[0].FullName) -ne $actual) {
            Fail "$name in the draft is not the file the workflow run $run made." 'Do not sign it: the draft was changed after the run. Find out by whom before you go on.'
        }
    }

    # 3. The manifest. Every field and value is known, so nothing a VPS or an endpoint would read goes unseen.
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
    function Assert-Fields($object, [string[]] $names, [string] $where) {
        if ($object -isnot [System.Collections.IDictionary]) { Fail "$where in the manifest is not an object." 'Do not sign it.' }
        foreach ($name in $object.Keys) { if ($names -cnotcontains $name) { Fail "$where in the manifest holds a field this script does not know." 'Do not sign it. A new field is added to this script in the commit that adds it to the manifest.' } }
        foreach ($name in $names) { if (@($object.Keys) -cnotcontains $name) { Fail "$where in the manifest has no $name." 'Do not sign it: run the workflow of the tag again.' } }
    }
    function Assert-Value($value, [string] $pattern, [string] $what) {
        if ("$value" -cnotmatch $pattern) { Fail "$what in the manifest is not valid." 'Do not sign it.' }
    }
    $hash = '^[0-9a-f]{64}\z'
    if ($isStatusHost) {
        Assert-Fields $manifest @('formatVersion', 'product', 'version', 'scriptSha256', 'imageSha256') 'The top level'
        if ($manifest['product'] -cne 'status-host') { Fail 'The manifest is not one of the status host.' 'Do not sign it.' }
        Assert-Value $manifest['imageSha256'] $hash 'The hash of the image'
        $listedHash = $manifest['scriptSha256']
    }
    else {
        # The same key signs both products; a manifest of the other one has other fields.
        Assert-Fields $manifest @('formatVersion', 'version', 'images', 'installShSha256', 'rollback', 'rollbackMinimumVersion', 'agentBinaries', 'connectFiles') 'The top level'
        Assert-Value $manifest['rollback'] '^(images|restore)\z' 'The rollback mode'
        Assert-Value $manifest['rollbackMinimumVersion'] $versionPattern 'The lowest version for a rollback'
        Assert-Fields $manifest['images'] @('caddy', 'gateway', 'signer', 'tool', 'web', 'workers') 'The list of images'
        foreach ($image in $manifest['images'].Keys) { Assert-Value $manifest['images'][$image] '^sha256:[0-9a-f]{64}\z' "The digest of $image" }
        if (@($manifest['agentBinaries']).Count -eq 0) { Fail 'The manifest lists no agent binaries, so agents of this release could not be updated.' 'Do not sign it: run the workflow of the tag again.' }
        foreach ($binary in $manifest['agentBinaries']) {
            Assert-Fields $binary @('component', 'platform', 'architecture', 'file', 'sha256', 'size') 'An agent binary'
            Assert-Value $binary['file'] '^(windows|linux)-(amd64|arm64)/fleeto-(agent|watchdog)(\.exe)?\z' 'The file of an agent binary'
        }
        foreach ($file in $manifest['connectFiles']) {
            Assert-Fields $file @('platform', 'file', 'sha256', 'size') 'A file of Fleeto Connect'
            Assert-Value $file['file'] '^(windows-amd64/fleeto-connect\.exe|linux-amd64/fleeto-connect_amd64\.deb)\z' 'The name of a file of Fleeto Connect'
        }
        foreach ($entry in @($manifest['agentBinaries']) + @($manifest['connectFiles'])) {
            Assert-Value $entry['sha256'] $hash "The hash of $($entry['file'])"
            Assert-Value $entry['size'] '^[1-9]\d{0,9}\z' "The size of $($entry['file'])"
        }
        $listedHash = $manifest['installShSha256']
    }
    Assert-Value $manifest['formatVersion'] '^1\z' 'The format'
    if ($manifest['version'] -cne $Version) { Fail "The manifest does not describe version $Version." 'Do not sign it.' }
    if ($listedHash -cne (Get-Sha256 $installSh)) { Fail "$scriptName does not have the hash the manifest lists." 'Do not sign it: run the workflow of the tag again.' }

    Write-Host ''
    Write-Host "Release $tag$(if ($release.isPrerelease) { ' (pre-release)' }), commit $commit" -ForegroundColor Cyan
    Write-Host "  $scriptName  $(Get-Sha256 $installSh)"
    Write-Host "  manifest.json  $(Get-Sha256 $manifestPath)"
    if ($isStatusHost) { Write-Host "  image  $($manifest['imageSha256'])" }
    else {
        Write-Host "  rollback mode: $($manifest['rollback']); restore for an instance older than $($manifest['rollbackMinimumVersion'])"
        foreach ($image in $manifest['images'].Keys) { Write-Host ("  {0,-8} {1}" -f $image, $manifest['images'][$image]) }
        foreach ($binary in $manifest['agentBinaries']) { Write-Host ("  {0,-8} {1} {2}" -f $binary['component'], $binary['file'], $binary['sha256']) }
        foreach ($file in $manifest['connectFiles']) { Write-Host ("  {0,-8} {1} {2}" -f 'connect', $file['file'], $file['sha256']) }
    }

    # 4. The keys the script trusts: whoever holds one of them can sign for every VPS.
    $ownKey = (Get-Content -LiteralPath $PublicKey -Raw).Trim()
    if ($ownKey -cnotmatch '^[A-Za-z0-9+/]{43}=\z') { Fail "$PublicKey is not a release public key." 'Pass release-signing.pub with -PublicKey.' }
    $text = Get-Content -LiteralPath $installSh -Raw
    # The block release_public_keys_pem prints, once; every line of it belongs to a key.
    $blocks = [regex]::Matches($text, "(?m)^release_public_keys_pem\(\) \{\r?\n    cat <<'FLEETO_RELEASE_PUBLIC_KEYS'\r?\n([\s\S]*?)^FLEETO_RELEASE_PUBLIC_KEYS\r?\n\}")
    if ($blocks.Count -ne 1 -or [regex]::Matches($text, 'release_public_keys_pem\s*\(\)').Count -ne 1) { Fail "$scriptName does not hold its release keys in the form this script knows." 'Do not sign it.' }
    $block = $blocks[0].Groups[1].Value -replace '\r', ''
    # An ed25519 public key as PEM is one line: 12 fixed bytes, then the key.
    $pem = '-----BEGIN PUBLIC KEY-----\n(MCowBQYDK2VwAyEA[A-Za-z0-9+/]{43}=)\n-----END PUBLIC KEY-----\n'
    if ($block -cnotmatch "^(?:$pem)+\z") { Fail "$scriptName holds a release key in a form this script does not know." 'Do not sign it.' }
    $embedded = @([regex]::Matches($block, $pem) | ForEach-Object { [Convert]::ToBase64String([Convert]::FromBase64String($_.Groups[1].Value)[12..43]) })
    $expected = @(if (Test-Path -LiteralPath $TrustedKeys) { Get-KeyLines $TrustedKeys } else { $ownKey })
    if ($expected[0] -cne $ownKey) { Fail "The first key in $TrustedKeys is not the key used here." 'Use the current release key.' }
    if (($embedded -join ';') -cne ($expected -join ';')) {
        Fail "$scriptName trusts other release keys than expected: $($embedded -join ', ')." "Do not sign it, unless the key ceremony record lists exactly these keys; then write them to $TrustedKeys."
    }
    if (((Get-KeyLines (Join-Path $repoRoot 'deploy/keys/release-public-keys.txt')) -join ';') -cne ($expected -join ';')) {
        Fail 'deploy/keys/release-public-keys.txt holds other keys than expected, so the agent would trust them.' 'Do not sign it: compare the file with the key ceremony record.'
    }
    Write-Host "  trusted release keys: $($embedded -join ', ')"
    Write-Host "  license keys: $((Get-KeyLines (Join-Path $repoRoot 'deploy/keys/license-public-keys.txt')) -join ', ')"
    $installPublicKey = if ($isStatusHost) { '' } else { (Get-KeyLines (Join-Path $repoRoot 'deploy/keys/install-public-key.txt')) -join '' }
    if ($installPublicKey -and -not $InstallKey) { Fail 'This release has an install key, so its manifest needs a second signature.' 'Pass the install key with -InstallKey.' }
    if ($installPublicKey) { Write-Host "  install key: SHA-256 $([Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([Convert]::FromBase64String($installPublicKey))).ToLowerInvariant())" }

    $answer = Read-Host "Sign $tag with these files and keys? [y/N]"
    if ($answer -notmatch '^[Yy]') { Fail 'Signing cancelled.' 'Nothing was signed or uploaded; the release stays a draft.' }

    # 5. Sign with openssl, verify, upload, publish.
    $publicPem = Join-Path $work 'release.pub'
    $prefix = [byte[]](0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00)
    Set-Content -LiteralPath $publicPem -Value "-----BEGIN PUBLIC KEY-----`n$([Convert]::ToBase64String([byte[]]($prefix + [Convert]::FromBase64String($ownKey))))`n-----END PUBLIC KEY-----"
    $providers = @(if ($onToken) { '-provider', 'pkcs11', '-provider', 'default' })
    $signingKey = $Key
    $privatePem = Join-Path $work 'release.key'
    try {
        if (-not $onToken) {
            $material = (Get-Content -LiteralPath $Key -Raw).Trim()
            if ($material -cmatch '^[a-z]+-release-key:([A-Za-z0-9+/]{43}=)\z') {
                # The key file of fleeto-tool holds the bare key; openssl reads it with the fixed header of an ed25519 key.
                $header = [byte[]](0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20)
                $label = 'PRIVATE KEY'
                Set-Content -LiteralPath $privatePem -Value "-----BEGIN $label-----`n$([Convert]::ToBase64String([byte[]]($header + [Convert]::FromBase64String($Matches[1]))))`n-----END $label-----"
                $signingKey = $privatePem
            }
            $material = $null
        }
        $signatures = @()
        foreach ($file in @($installSh, $manifestPath)) {
            $name = Split-Path -Leaf $file
            Invoke-Checked "Signing $name" { & $openssl pkeyutl -sign -rawin @providers -inkey $signingKey -in $file -out "$file.sig" }
            Invoke-Checked "Verifying $name" { & $openssl pkeyutl -verify -rawin -pubin -inkey $publicPem -in $file -sigfile "$file.sig" }
            if ((Get-Item -LiteralPath "$file.sig").Length -ne 64) { Fail "The signature of $name does not have the right length." 'Nothing was uploaded.' }
            $signatures += "$file.sig"
        }
        if ($installPublicKey) {
            $installPem = Join-Path $work 'install.pub'
            Set-Content -LiteralPath $installPem -Value "-----BEGIN PUBLIC KEY-----`n$installPublicKey`n-----END PUBLIC KEY-----"
            $raw = Join-Path $work 'manifest.installsig'
            $installProviders = @(if ($InstallKey.StartsWith('pkcs11:')) { '-provider', 'pkcs11', '-provider', 'default' })
            Invoke-Checked 'Signing the manifest with the install key' { & $openssl dgst -sha256 @installProviders -sign $InstallKey -out $raw $manifestPath }
            Invoke-Checked 'Verifying the signature of the install key' { & $openssl dgst -sha256 -verify $installPem -signature $raw $manifestPath }
            [System.IO.File]::WriteAllText("$manifestPath.installsig", [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($raw)) + "`n")
            $signatures += "$manifestPath.installsig"
        }
    }
    finally {
        if (Test-Path -LiteralPath $privatePem) { Remove-Item -LiteralPath $privatePem -Force }
    }

    # The notes list the hashes, so a technician can check a download of Fleeto Connect outside the instance it came from.
    $notes = Join-Path $work 'notes.md'
    $lines = @(if ($isStatusHost) { "Status host $Version. Install it with the line in Fleeto, Settings, Status host." }
        else {
            "Fleeto $Version. The changes are in MD-Files/CHANGELOG.md."
            ''
            'SHA-256 of Fleeto Connect in this release:'
            ''
            '```'
            foreach ($file in $manifest['connectFiles']) { "$($file['sha256'])  $(Split-Path -Leaf $file['file'])" }
            '```'
        })
    Set-Content -LiteralPath $notes -Value ($lines -join "`n")

    Invoke-Checked 'Uploading the signatures' { gh release upload $tag --repo $Repository --clobber @signatures }
    Invoke-Checked 'Writing the release notes' { gh release edit $tag --repo $Repository --notes-file $notes }
    Write-Host ''
    $answer = Read-Host "Publish $tag now? VPSes see it at their next $scriptName run. [y/N]"
    if ($answer -notmatch '^[Yy]') {
        Write-Host "Signatures uploaded; $tag stays a draft. Publish later with: gh release edit $tag --repo $Repository --draft=false"
        exit 0
    }
    Invoke-Checked 'Publishing the release' {
        # The latest release of the repository is always one of Fleeto.
        if ($isStatusHost) { gh release edit $tag --repo $Repository --draft=false --latest=false } else { gh release edit $tag --repo $Repository --draft=false }
    }
    Write-Host "Release $tag is published." -ForegroundColor Green
    if ($isStatusHost) {
        Write-Host 'Install it with the line in Fleeto, Settings, Status host; an existing one is updated with: sudo status-host update'
        exit 0
    }
    Write-Host "First install on a VPS: gh release download $tag --repo $Repository --pattern 'install.sh*' (deploy/README.md, First install)."
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
