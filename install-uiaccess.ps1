param(
    [switch]$Uninstall,
    [switch]$NoStart,
    [switch]$NoAutostart
)

$ErrorActionPreference = 'Stop'

function Test-IsAdmin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-IsAdmin)) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($Uninstall) { $argList += '-Uninstall' }
    if ($NoStart) { $argList += '-NoStart' }
    if ($NoAutostart) { $argList += '-NoAutostart' }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $argList
    exit 0
}

$RepoRoot = Split-Path -Parent $PSCommandPath
$InstallDir = Join-Path $env:ProgramFiles 'AppHopper'
$InstalledExe = Join-Path $InstallDir 'AppHopper.exe'
$CertSubject = 'CN=AppHopper Local UIAccess'
$UserSid = ([Security.Principal.WindowsIdentity]::GetCurrent()).User.Value
$TaskName = "AppHopper-$UserSid"

function Stop-RunningAppHopper {
    Get-Process -Name 'AppHopper' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch {}
    }
    Start-Sleep -Milliseconds 300
}

if ($Uninstall) {
    Write-Host '[INFO] Stopping AppHopper...'
    Stop-RunningAppHopper
    try {
        $t = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        if ($t) {
            $execMatch = ($t.Actions.Execute -eq $InstalledExe)
            $argMatch = ($t.Actions.Arguments -and ($t.Actions.Arguments -ilike "*$InstalledExe*"))
            if ($execMatch -or $argMatch) {
                Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
                Write-Host "[OK] Removed logon task \$TaskName"
            }
        }
    } catch {}
    if (Test-Path $InstallDir) {
        Remove-Item -Path $InstallDir -Recurse -Force
        Write-Host "[OK] Removed $InstallDir"
    }
    foreach ($store in @('Cert:\LocalMachine\My', 'Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        Get-ChildItem $store | Where-Object { $_.Subject -eq $CertSubject } | ForEach-Object {
            Remove-Item $_.PSPath -Force
            Write-Host "[OK] Removed certificate from $store"
        }
    }
    Write-Host '[OK] UIAccess uninstall complete.'
    exit 0
}

function Resolve-Toolchain {
    $cxx = $env:APPHOPPER_CXX
    if (-not $cxx) { $cxx = $env:CXX }
    if (-not $cxx) {
        $cmd = Get-Command g++ -ErrorAction SilentlyContinue
        if ($cmd) { $cxx = $cmd.Source }
    }
    if (-not $cxx) {
        foreach ($cand in @('C:\Strawberry\c\bin\g++.exe', 'C:\msys64\ucrt64\bin\g++.exe', 'C:\msys64\mingw64\bin\g++.exe')) {
            if (Test-Path $cand) { $cxx = $cand; break }
        }
    }
    if (-not $cxx) {
        $cmd = Get-Command clang++ -ErrorAction SilentlyContinue
        if ($cmd) { $cxx = $cmd.Source }
    }
    if (-not $cxx -or -not (Test-Path $cxx)) {
        throw 'No C++20 compiler found. Set APPHOPPER_CXX or add g++/clang++ to PATH.'
    }

    $windres = $env:APPHOPPER_WINDRES
    if (-not $windres) { $windres = $env:WINDRES }
    if (-not $windres) {
        $sibling = Join-Path (Split-Path -Parent $cxx) 'windres.exe'
        if (Test-Path $sibling) { $windres = $sibling }
    }
    if (-not $windres) {
        $cmd = Get-Command windres -ErrorAction SilentlyContinue
        if ($cmd) { $windres = $cmd.Source }
    }
    if (-not $windres) {
        $cmd = Get-Command llvm-windres -ErrorAction SilentlyContinue
        if ($cmd) { $windres = $cmd.Source }
    }
    if (-not $windres -or -not (Test-Path $windres)) {
        throw 'No windres/llvm-windres found.'
    }
    return @{ Cxx = $cxx; Windres = $windres }
}

$tc = Resolve-Toolchain
Write-Host "[INFO] Compiler: $($tc.Cxx)"

$resObj = Join-Path $env:TEMP "AppHopper-uiaccess-$(Get-Random).o"
$stageExe = Join-Path $env:TEMP "AppHopper-uiaccess-$(Get-Random).exe"
$cerPath = Join-Path $env:TEMP "AppHopper-uiaccess-$(Get-Random).cer"

try {
    Push-Location $RepoRoot
    & $tc.Windres -DAPPHOPPER_EMBED_UIACCESS_MANIFEST app.rc -O coff -o $resObj
    if ($LASTEXITCODE -ne 0) { throw "windres failed with exit code $LASTEXITCODE" }

    $cxxArgs = @(
        '-std=c++20', '-O2', '-s', '-Wall', '-Wextra',
        '-Wno-missing-field-initializers', '-Wno-cast-function-type',
        '-mwindows', '-municode', '-static', '-static-libgcc', '-static-libstdc++',
        'src\main.cpp', $resObj, '-o', $stageExe,
        '-ldwmapi', '-lwinhttp', '-lole32', '-loleaut32', '-luuid',
        '-lshcore', '-lwtsapi32', '-lbcrypt', '-lversion', '-ladvapi32',
        '-lshell32', '-lgdi32', '-luser32', '-lwindowscodecs', '-ltaskschd'
    )
    & $tc.Cxx @cxxArgs
    if ($LASTEXITCODE -ne 0) { throw "C++20 build failed with exit code $LASTEXITCODE" }

    $cert = Get-ChildItem Cert:\LocalMachine\My |
        Where-Object { $_.Subject -eq $CertSubject -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Subject $CertSubject -Type CodeSigningCert `
            -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(5)
        Write-Host "[OK] Created local code-signing cert $($cert.Thumbprint)"
    }
    Export-Certificate -Cert $cert -FilePath $cerPath -Force | Out-Null
    foreach ($store in @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')) {
        $exists = Get-ChildItem $store | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
        if (-not $exists) {
            Import-Certificate -FilePath $cerPath -CertStoreLocation $store | Out-Null
            Write-Host "[OK] Trusted cert in $store"
        }
    }

    $sig = Set-AuthenticodeSignature -FilePath $stageExe -Certificate $cert -HashAlgorithm SHA256
    if ($sig.Status -ne 'Valid') {
        throw "Authenticode signature failed: $($sig.Status) - $($sig.StatusMessage)"
    }
    Write-Host '[OK] Signed UIAccess binary'

    Stop-RunningAppHopper
    if (-not (Test-Path $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
    Copy-Item -Path $stageExe -Destination $InstalledExe -Force
    Write-Host "[OK] Installed $InstalledExe"

    if (-not $NoAutostart) {
        $Rundll32 = Join-Path ([Environment]::SystemDirectory) 'rundll32.exe'
        $LauncherArgs = "shell32.dll,ShellExec_RunDLL $InstalledExe"
        $xml = @"
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Start AppHopper when this user signs in.</Description></RegistrationInfo>
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>$UserSid</UserId></LogonTrigger></Triggers>
  <Principals><Principal id="User"><UserId>$UserSid</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
  <Actions Context="User"><Exec><Command>$([Security.SecurityElement]::Escape($Rundll32))</Command><Arguments>$([Security.SecurityElement]::Escape($LauncherArgs))</Arguments><WorkingDirectory>$([Security.SecurityElement]::Escape($InstallDir))</WorkingDirectory></Exec></Actions>
</Task>
"@
        Register-ScheduledTask -TaskName $TaskName -Xml $xml -Force | Out-Null
        Write-Host "[OK] Registered logon task \$TaskName"
    }

    if (-not $NoStart) {
        if (-not $NoAutostart) {
            Start-ScheduledTask -TaskName $TaskName
        } else {
            Start-Process -FilePath $InstalledExe -WorkingDirectory $InstallDir
        }
        $running = $null
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 150
            $running = Get-Process -Name 'AppHopper' -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -eq $InstalledExe } | Select-Object -First 1
            if ($running) { break }
        }
        if (-not $running) {
            throw "AppHopper did not stay running after UIAccess launch; verify cert trust in LocalMachine\Root & TrustedPublisher."
        }
        Write-Host "[OK] AppHopper UIAccess running (pid=$($running.Id))"
    }
} finally {
    Pop-Location -ErrorAction SilentlyContinue
    Remove-Item $resObj, $stageExe, $cerPath -Force -ErrorAction SilentlyContinue
}
