# Build, sign and install BlobbyMouse.
#   .\build.ps1             compile + sign, then ONE elevation (UAC) to copy into C:\Program Files\BlobbyMouse, then start it
#   .\build.ps1 -NoInstall  compile + sign only (output in .\build)
#   .\build.ps1 -Trust      also trust the signing certificate machine-wide (done automatically the first time,
#                           when the certificate is created; same single elevation)
#   -CertSubject "CN=..."   use / create a different code-signing certificate (default below)
#
# Why: the overlay asks for uiAccess so it can draw above shell pop-ups (Start, volume flyout, Alt+Tab).
# Windows only grants uiAccess to an exe that is Authenticode-signed by a TRUSTED certificate and lives in a
# secure folder such as C:\Program Files. This script makes a self-signed code-signing certificate in your
# personal store (private key non-exportable), trusts its public half in LocalMachine\Root + TrustedPublisher,
# and signs the build with it. Nothing about the certificate is hard-coded; it is looked up by subject.
param([switch]$NoInstall, [switch]$Trust, [string]$CertSubject = 'CN=BlobbyMouse Local Code Signing')
$ErrorActionPreference = 'Stop'
$src   = $PSScriptRoot
$build = Join-Path $src 'build'
$data  = Join-Path $env:LOCALAPPDATA 'BlobbyMouse'        # settings, log, and the small launcher
$pf    = Join-Path $env:ProgramFiles 'BlobbyMouse'        # the signed uiAccess exe
$csc   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'   # in-box .NET Framework 4.x compiler
New-Item -ItemType Directory -Force $build, $data | Out-Null

# 1. compile the overlay + tray/settings UI (with the uiAccess manifest) and the small launcher
& $csc /nologo /target:winexe /optimize+ /unsafe /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "/win32manifest:$src\BlobbyMouse.manifest" "/win32icon:$src\BlobbyMouse.ico" "/out:$build\BlobbyMouse.exe" `
    "$src\BlobbyMouse.cs" "$src\Renderer.cs" "$src\Ui.cs"
if ($LASTEXITCODE) { throw "BlobbyMouse.cs failed to compile" }
& $csc /nologo /target:winexe /optimize+ "/win32icon:$src\BlobbyMouse.ico" "/out:$build\Launcher.exe" "$src\BlobbyMouseLauncher.cs"
if ($LASTEXITCODE) { throw "BlobbyMouseLauncher.cs failed to compile" }

# 2. sign with the code-signing certificate (create it on first use)
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object Subject -eq $CertSubject |
        Sort-Object NotAfter -Descending | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Subject $CertSubject -Type CodeSigningCert -KeyUsage DigitalSignature `
        -KeyExportPolicy NonExportable -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 `
        -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(10)
    $Trust = $true
}
$cer = Join-Path $build 'signing.cer'
Export-Certificate -Cert $cert -FilePath $cer -Force | Out-Null      # public part only
$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1
if ($signtool) {
    & $signtool.FullName sign /q /sha1 $cert.Thumbprint /s My /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 "$build\BlobbyMouse.exe"
    if ($LASTEXITCODE) {   # timestamp server unreachable: sign without
        & $signtool.FullName sign /q /sha1 $cert.Thumbprint /s My /fd SHA256 "$build\BlobbyMouse.exe"
        if ($LASTEXITCODE) { throw "signtool failed" }
    }
} else {
    $r = Set-AuthenticodeSignature "$build\BlobbyMouse.exe" -Certificate $cert -HashAlgorithm SHA256 -TimestampServer http://timestamp.digicert.com
    if (-not $r.SignerCertificate) { Set-AuthenticodeSignature "$build\BlobbyMouse.exe" -Certificate $cert -HashAlgorithm SHA256 | Out-Null }
}
Write-Host "signed with $CertSubject ($($cert.Thumbprint))"
if ($NoInstall) { return }

# 3. stop the running copy (the uiAccess process can't be killed from a normal shell; ask it to exit)
$running = Get-Process BlobbyMouse -ErrorAction SilentlyContinue   # main app + its watchdog
if ($running) {
    $exe = if (Test-Path "$pf\BlobbyMouse.exe") { "$pf\BlobbyMouse.exe" } else { "$data\BlobbyMouse.exe" }
    Start-Process $exe -ArgumentList '--exit' -ErrorAction SilentlyContinue
    $running | ForEach-Object { if (-not $_.WaitForExit(5000)) { Write-Warning "BlobbyMouse $($_.Id) did not exit" } }
}

# 4. one elevation: copy into Program Files (+ trust the certificate when needed)
$inst = Join-Path $build 'install-elevated.ps1'
@"
`$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force '$pf' | Out-Null
Copy-Item '$build\BlobbyMouse.exe' '$pf\BlobbyMouse.exe' -Force
if ('$Trust' -eq 'True') {
    Import-Certificate -FilePath '$cer' -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Import-Certificate -FilePath '$cer' -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
}
"@ | Set-Content $inst -Encoding UTF8
$p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -WindowStyle Hidden `
     -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$inst`""
if ($p.ExitCode) { throw "elevated install failed ($($p.ExitCode))" }

# 5. user-side bits: launcher (--restore / --watchdog / forwarding) and the Startup shortcut
Copy-Item "$build\Launcher.exe" "$data\BlobbyMouse.exe" -Force
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'BlobbyMouse.lnk'
$ws = New-Object -ComObject WScript.Shell; $sc = $ws.CreateShortcut($lnk)
$sc.TargetPath = "$pf\BlobbyMouse.exe"; $sc.Arguments = ''; $sc.WorkingDirectory = $data
$sc.Description = 'BlobbyMouse glass pointer overlay'; $sc.Save()

# 6. start it (ShellExecute, as uiAccess requires)
Start-Process "$pf\BlobbyMouse.exe"
Write-Host "installed $pf\BlobbyMouse.exe and started it"
