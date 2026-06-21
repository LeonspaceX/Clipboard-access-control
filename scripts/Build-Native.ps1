param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
$vsInstall = ((& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1) -as [string]).Trim()
if (-not $vsInstall) {
    throw 'Visual Studio C++ build tools were not found.'
}

$vcvars = Join-Path $vsInstall 'VC\Auxiliary\Build\vcvarsall.bat'
if (-not (Test-Path $vcvars)) {
    throw "vcvarsall.bat was not found: $vcvars"
}

function Clean-Arg {
    param([object]$Value)
    return (($Value | Select-Object -First 1) -as [string]).Replace("`r", '').Replace("`n", '').Trim()
}

function Invoke-NativeBuild {
    param(
        [ValidateSet('x64', 'x86')]
        [string]$Arch
    )

    $platformFolder = if ($Arch -eq 'x64') { 'x64' } else { 'Win32' }
    $outDir = Clean-Arg (Join-Path $repoRoot "src\ClipboardAccessControl.NativeHook\artifacts\native\$platformFolder\$Configuration")
    $objDir = Clean-Arg (Join-Path $repoRoot "src\ClipboardAccessControl.NativeHook\artifacts\obj\manual\$platformFolder\$Configuration")
    New-Item -ItemType Directory -Force -Path $outDir, $objDir | Out-Null

    $optFlags = if ($Configuration -eq 'Debug') { '/Od /Zi /MT' } else { '/O2 /MT /DNDEBUG' }
    $common = '/nologo /W4 /EHsc /std:c++17 /DWIN32_LEAN_AND_MEAN /DNOMINMAX /DUNICODE /D_UNICODE'
    $cCommon = '/nologo /W4 /DWIN32_LEAN_AND_MEAN /DNOMINMAX'
    $sourceDir = Clean-Arg (Join-Path $repoRoot 'src\ClipboardAccessControl.NativeHook')
    $minHookDir = Clean-Arg (Join-Path $repoRoot 'third_party\minhook')
    $minHookIncludeDir = Clean-Arg (Join-Path $minHookDir 'include')
    $minHookSrcDir = Clean-Arg (Join-Path $minHookDir 'src')
    $minHookHdeDir = Clean-Arg (Join-Path $minHookSrcDir 'hde')
    $hdeSuffix = if ($Arch -eq 'x64') { '64' } else { '32' }
    $hdeSource = Join-Path $minHookHdeDir ('hde' + $hdeSuffix + '.c')

    $dllObj = Clean-Arg (Join-Path $objDir 'HookDll.obj')
    $minHookBufferObj = Clean-Arg (Join-Path $objDir 'minhook_buffer.obj')
    $minHookHookObj = Clean-Arg (Join-Path $objDir 'minhook_hook.obj')
    $minHookTrampolineObj = Clean-Arg (Join-Path $objDir 'minhook_trampoline.obj')
    $minHookHdeObj = Clean-Arg (Join-Path $objDir ('minhook_hde' + $hdeSuffix + '.obj'))
    $hostObj = Clean-Arg (Join-Path $objDir 'HookHost.obj')
    $dllPath = Clean-Arg (Join-Path $outDir 'ClipboardAccessControl.NativeHookDll.dll')
    $hostPath = Clean-Arg (Join-Path $outDir 'ClipboardAccessControl.NativeHookHost.exe')
    $vcvarsPath = Clean-Arg $vcvars

    $cmd = Join-Path $env:TEMP ('cac-native-' + [Guid]::NewGuid().ToString('N') + '.cmd')
    $lines = @(
        '@echo off',
        'setlocal',
        'set "Path="',
        'set "PATH=C:\Windows\system32;C:\Windows;C:\Windows\System32\Wbem"',
        ('call "{0}" {1}' -f $vcvarsPath, $Arch),
        ('cd /d "{0}"' -f $sourceDir),
        ('cl {0} {1} /I"{2}" /I"{3}" /I"{4}" /Fo"{5}" /c HookDll.cpp' -f $common, $optFlags, $minHookIncludeDir, $minHookSrcDir, $minHookHdeDir, $dllObj),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('cl {0} {1} /I"{2}" /I"{3}" /Fo"{4}" /c "{5}"' -f $cCommon, $optFlags, $minHookSrcDir, $minHookHdeDir, $minHookBufferObj, (Join-Path $minHookSrcDir 'buffer.c')),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('cl {0} {1} /I"{2}" /I"{3}" /Fo"{4}" /c "{5}"' -f $cCommon, $optFlags, $minHookSrcDir, $minHookHdeDir, $minHookHookObj, (Join-Path $minHookSrcDir 'hook.c')),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('cl {0} {1} /I"{2}" /I"{3}" /Fo"{4}" /c "{5}"' -f $cCommon, $optFlags, $minHookSrcDir, $minHookHdeDir, $minHookTrampolineObj, (Join-Path $minHookSrcDir 'trampoline.c')),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('cl {0} {1} /I"{2}" /I"{3}" /Fo"{4}" /c "{5}"' -f $cCommon, $optFlags, $minHookSrcDir, $minHookHdeDir, $minHookHdeObj, $hdeSource),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('link /nologo /DLL /OUT:"{0}" "{1}" "{2}" "{3}" "{4}" "{5}" Psapi.lib Ole32.lib User32.lib Kernel32.lib' -f $dllPath, $dllObj, $minHookBufferObj, $minHookHookObj, $minHookTrampolineObj, $minHookHdeObj),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('cl {0} {1} /Fo"{2}" /c HookHost.cpp' -f $common, $optFlags, $hostObj),
        'if errorlevel 1 exit /b %ERRORLEVEL%',
        ('link /nologo /SUBSYSTEM:WINDOWS /OUT:"{0}" "{1}" User32.lib Kernel32.lib Shell32.lib' -f $hostPath, $hostObj),
        'exit /b %ERRORLEVEL%'
    )

    Set-Content -Path $cmd -Value $lines -Encoding ASCII
    try {
        & cmd.exe /d /c $cmd
        if ($LASTEXITCODE -ne 0) {
            throw "Native build failed for $Arch with exit code $LASTEXITCODE."
        }
    }
    finally {
        if ($LASTEXITCODE -eq 0) {
            Remove-Item -LiteralPath $cmd -Force -ErrorAction SilentlyContinue
        }
        else {
            Write-Warning "Kept failed build script for inspection: $cmd"
        }
    }
}

Invoke-NativeBuild -Arch x64
Invoke-NativeBuild -Arch x86

$appNativeRoot = Join-Path $repoRoot 'src\ClipboardAccessControl.App\bin\Debug\net9.0-windows\native'
foreach ($arch in @('x64', 'x86')) {
    $platformFolder = if ($arch -eq 'x64') { 'x64' } else { 'Win32' }
    $sourceDir = Join-Path $repoRoot "src\ClipboardAccessControl.NativeHook\artifacts\native\$platformFolder\$Configuration"
    $targetDir = Join-Path $appNativeRoot $arch
    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    Copy-Item -Force -Path (Join-Path $sourceDir 'ClipboardAccessControl.NativeHookDll.dll') -Destination $targetDir
    Copy-Item -Force -Path (Join-Path $sourceDir 'ClipboardAccessControl.NativeHookHost.exe') -Destination $targetDir
}

Write-Host "Native binaries built and copied to $appNativeRoot"
