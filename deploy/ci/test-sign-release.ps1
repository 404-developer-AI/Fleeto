<#
    Self-test of deploy/sign-release.ps1, run in CI and locally: a repository, a draft release and a workflow run of throwaway files, with
    gh and the questions replaced by stand-ins. No network, no real key.

    Usage: pwsh deploy/ci/test-sign-release.ps1
#>
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$source = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$root = Join-Path ([System.IO.Path]::GetTempPath()) "fleeto-sign-test-$([guid]::NewGuid().ToString('N'))"
$bash = if ($IsWindows) { 'C:/Program Files/Git/bin/bash.exe' } else { 'bash' }
# Shared with the stand-ins below, which are called from the scope of the signing script.
$state = @{ commit = ''; position = ''; ci = ''; uploaded = @(); published = $false; notes = ''; output = '' }
$openssl = if ($IsWindows) { 'C:/Program Files/Git/usr/bin/openssl.exe' } else { 'openssl' }

function New-Key([string] $name) {
    $pem = "$root/keys/$name.pem"
    & $openssl genpkey -algorithm ed25519 -out $pem 2>$null
    & $openssl pkey -in $pem -pubout -outform DER -out "$pem.der"
    & $openssl pkey -in $pem -outform DER -out "$pem.private.der"
    @{
        Pem = $pem
        Public = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes("$pem.der")[12..43])
        Seed = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes("$pem.private.der")[16..47])
    }
}

function Get-Hash([string] $path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }

# Set-Sums: SHA256SUMS of the draft, as somebody who changed the draft would write it.
function Set-Sums { Set-Content "$root/draft/SHA256SUMS" "$(Get-Hash "$root/draft/install.sh")  ./releases/9.9.9/install.sh`n$(Get-Hash "$root/draft/manifest.json")  ./releases/9.9.9/manifest.json" }

function Set-Manifest([hashtable] $extra = @{}) {
    $digest = 'sha256:' + ('7' * 64)
    $manifest = [ordered]@{
        formatVersion = 1; version = '9.9.9'
        images = [ordered]@{ caddy = $digest; gateway = $digest; signer = $digest; tool = $digest; web = $digest; workers = $digest }
        installShSha256 = Get-Hash "$root/draft/install.sh"; rollback = 'images'; rollbackMinimumVersion = '9.0.0'
        agentBinaries = @([ordered]@{ component = 'agent'; platform = 'linux'; architecture = 'amd64'; file = 'linux-amd64/fleeto-agent'; sha256 = '1' * 64; size = 10 })
        connectFiles = @([ordered]@{ platform = 'windows'; file = 'windows-amd64/fleeto-connect.exe'; sha256 = '2' * 64; size = 10 })
    }
    foreach ($name in $extra.Keys) { $manifest[$name] = $extra[$name] }
    Set-Content "$root/draft/manifest.json" ($manifest | ConvertTo-Json -Depth 5)
}

# Reset: a correct release, of which each case below breaks one thing.
function Reset([string[]] $embedded = @($own.Public)) {
    Remove-Item -Recurse -Force "$root/draft", "$root/built" -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force "$root/draft", "$root/built/releases/9.9.9" | Out-Null
    # Bundled once for each set of keys.
    $bundle = "$root/install-$($embedded.Count).sh"
    if (-not (Test-Path $bundle)) {
        & $bash "$source/deploy/ci/bundle-install.sh" --version 9.9.9 --release-public-keys ($embedded -join ';') --out $bundle | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'bundling failed' }
    }
    Copy-Item $bundle "$root/draft/install.sh"
    Set-Manifest
    Save-Draft
    $state.position = 'behind'; $state.ci = '1'; $state.uploaded = @(); $state.published = $false; $state.notes = ''
}
function Save-Draft { Set-Sums; Copy-Item "$root/draft/install.sh", "$root/draft/manifest.json" "$root/built/releases/9.9.9/" -Force }

function gh {
    $global:LASTEXITCODE = 0
    $line = $args -join ' '
    switch -Regex ($line) {
        '^api .*/git/ref/tags/v9\.9\.9 ' { return "commit $($state.commit)" }
        '^api .*/compare/main' { return $state.position }
        '^api .*/workflows/ci\.yml/runs' { return $state.ci }
        '^api .*/workflows/release\.yml/runs' { return '{"workflow_runs":[{"id":4,"head_branch":"main"},{"id":5,"head_branch":"v9.9.9"}]}' }
        '^release view' { return '{"isDraft":true,"isPrerelease":false}' }
        '^release download' { Copy-Item "$root/draft/*" $args[$args.IndexOf('--dir') + 1]; return }
        '^run download 5 ' { Copy-Item -Recurse "$root/built/*" $args[$args.IndexOf('--dir') + 1]; return }
        '^release upload' {
            Remove-Item -Recurse -Force "$root/uploaded" -ErrorAction SilentlyContinue
            New-Item -ItemType Directory "$root/uploaded" | Out-Null
            foreach ($file in $args | Where-Object { $_ -match 'sig$' }) { Copy-Item $file "$root/uploaded/"; $state.uploaded += Split-Path -Leaf $file }
            return
        }
        '^release edit .*--notes-file' { $state.notes = Get-Content -Raw $args[-1]; return }
        '^release edit .*--draft=false' { $state.published = $true; return }
        default { throw "gh $line" }
    }
}
function Read-Host { 'y' }

function Invoke-Sign([hashtable] $more = @{}) {
    $parameters = @{ Version = '9.9.9'; Key = "$root/keys/release-signing.key" }
    foreach ($name in $more.Keys) { $parameters[$name] = $more[$name] }
    $state.output = (& "$root/repo/deploy/sign-release.ps1" @parameters *>&1 | Out-String)
    $LASTEXITCODE
}
function Assert-Refused([string] $what, [string] $expected, [hashtable] $more = @{}) {
    $code = Invoke-Sign $more
    if ($code -ne 1 -or $state.uploaded.Count -gt 0 -or $state.published) { throw "FAIL: $what was signed`n$($state.output)" }
    if ($state.output -notmatch $expected) { throw "FAIL: $what was refused for another reason`n$($state.output)" }
    Write-Output "PASS: refused: $what"
}
function Save-Repository([string] $message) {
    git -C "$root/repo" add -A 2>$null
    git -C "$root/repo" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false commit --quiet -m $message
    $state.commit = git -C "$root/repo" rev-parse HEAD
}

try {
    New-Item -ItemType Directory -Force "$root/keys", "$root/repo/deploy/keys" | Out-Null
    $own = New-Key 'own'
    $other = New-Key 'other'
    Set-Content "$root/keys/release-signing.key" "fleeto-release-key:$($own.Seed)"
    Set-Content "$root/keys/release-signing.pub" $own.Public
    Copy-Item "$source/deploy/sign-release.ps1" "$root/repo/deploy/"
    Copy-Item "$source/deploy/keys/*" "$root/repo/deploy/keys/"
    Set-Content "$root/repo/deploy/keys/release-public-keys.txt" "# test`n$($own.Public)"
    Set-Content "$root/repo/deploy/keys/install-public-key.txt" '# none'
    git init --quiet "$root/repo"
    Save-Repository 'release'

    Reset
    if ((Invoke-Sign) -ne 0 -or -not $state.published) { throw "FAIL: a correct release was refused`n$($state.output)" }
    foreach ($name in 'install.sh', 'manifest.json') {
        & $openssl pkeyutl -verify -rawin -inkey $own.Pem -in "$root/draft/$name" -sigfile "$root/uploaded/$name.sig" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "FAIL: the signature of $name does not verify" }
    }
    if ($state.notes -notmatch "$('2' * 64)  fleeto-connect\.exe") { throw 'FAIL: the release notes do not list the hash of Fleeto Connect' }
    if ($state.output -notmatch (Get-Hash "$root/draft/install.sh") -or $state.output -match [regex]::Escape($own.Seed)) { throw 'FAIL: the hashes are not shown, or the key is' }
    Write-Output 'PASS: a correct release is signed and published, with a PEM the VPS can verify'
    Reset
    if ((Invoke-Sign @{ Key = $own.Pem; PublicKey = "$root/keys/release-signing.pub" }) -ne 0) { throw "FAIL: a PEM key file was refused`n$($state.output)" }
    Write-Output 'PASS: a PEM key file works too'

    Reset; Add-Content "$root/draft/install.sh" '# changed'; Set-Manifest; Set-Sums
    Assert-Refused 'a draft that was changed as a whole after the run' 'is not the file the workflow run'
    Reset; Set-Content "$root/draft/SHA256SUMS" "$(Get-Hash "$root/draft/install.sh")  install.sh"
    Assert-Refused 'a SHA256SUMS without the manifest' 'does not list manifest.json'
    Reset; Set-Manifest @{ "agentBinarie$([char]0x17F)" = @() }; Save-Draft
    Assert-Refused 'a manifest with an unknown field' 'holds a field this script does not know'
    Reset; Set-Manifest @{ connectFiles = @([ordered]@{ platform = 'windows'; file = "windows-amd64/fleeto-connect.exe`e[1A"; sha256 = '2' * 64; size = 10 }) }; Save-Draft
    Assert-Refused 'a file name with a control character' 'is not valid'
    Reset @($own.Public, $other.Public)
    Assert-Refused 'an install.sh that trusts a second key' 'trusts other release keys than expected'
    Reset; $state.position = 'diverged'
    Assert-Refused 'a commit that is not on main' 'is not on main'
    Reset; $state.ci = '0'
    Assert-Refused 'a commit that did not pass CI' 'CI has not passed'
    Reset; Set-Content "$root/repo/extra.txt" 'x'
    Assert-Refused 'a checkout with changes' 'has changes'
    Remove-Item "$root/repo/extra.txt"
    $right = $state.commit; Reset; $state.commit = '0' * 40
    Assert-Refused 'another commit than the tag' 'not at the commit of'
    $state.commit = $right

    # Two release keys: only together with the list of the release manager.
    Set-Content "$root/repo/deploy/keys/release-public-keys.txt" "$($own.Public)`n$($other.Public)"
    Save-Repository 'standby key'
    Reset
    Assert-Refused 'a second key in the repository alone' 'holds other keys than expected'
    Reset @($own.Public, $other.Public); Set-Content "$root/keys/trusted-release-keys.txt" "$($own.Public)`n$($other.Public)"
    if ((Invoke-Sign) -ne 0) { throw "FAIL: a listed standby key was refused`n$($state.output)" }
    Write-Output 'PASS: a standby key is accepted once the release manager lists it'

    # The install key.
    & $openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$root/keys/install.pem" 2>$null
    & $openssl pkey -in "$root/keys/install.pem" -pubout -outform DER -out "$root/keys/install.der"
    Set-Content "$root/repo/deploy/keys/install-public-key.txt" "# test`n$([Convert]::ToBase64String([System.IO.File]::ReadAllBytes("$root/keys/install.der")))"
    Save-Repository 'install key'
    Reset @($own.Public, $other.Public)
    Assert-Refused 'a release with an install key signed without it' 'needs a second signature'
    if ((Invoke-Sign @{ InstallKey = "$root/keys/install.pem" }) -ne 0) { throw "FAIL: signing with the install key failed`n$($state.output)" }
    $rsa = [System.Security.Cryptography.RSA]::Create()
    $rsa.ImportSubjectPublicKeyInfo([System.IO.File]::ReadAllBytes("$root/keys/install.der"), [ref] 0)
    $signature = [Convert]::FromBase64String((Get-Content -Raw "$root/uploaded/manifest.json.installsig").Trim())
    if (-not $rsa.VerifyData([System.IO.File]::ReadAllBytes("$root/draft/manifest.json"), $signature, 'SHA256', [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
        throw 'FAIL: the signature of the install key does not verify'
    }
    Write-Output 'PASS: the install key signs the manifest, and is required once it exists'
    if (@(Get-ChildItem ([System.IO.Path]::GetTempPath()) -Directory -Filter 'fleeto-sign-*' | Where-Object { $_.Name -notlike 'fleeto-sign-test-*' }).Count -gt 0) { throw 'FAIL: a work folder was left behind' }
}
finally {
    Remove-Item -Recurse -Force $root
}
