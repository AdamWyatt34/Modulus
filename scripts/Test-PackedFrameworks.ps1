# A net10.0 consumer must be able to stay on EF Core and Microsoft.Extensions 10.
param(
    [Parameter(Mandatory)]
    [string]$PackageDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$packageIds = 'Mediator', 'Mediator.Abstractions', 'Messaging', 'Messaging.Abstractions',
    'Messaging.RabbitMq', 'Messaging.AzureServiceBus', 'Testing' | ForEach-Object { "ModulusKit.$_" }
$failures = [System.Collections.Generic.List[string]]::new()

foreach ($id in $packageIds) {
    $package = Get-ChildItem $PackageDirectory -Filter "$id.*.nupkg" |
        Where-Object { $_.Name -match "^$([regex]::Escape($id))\.\d" } | Select-Object -First 1
    if (-not $package) { $failures.Add("${id}: no package in $PackageDirectory"); continue }

    $zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $frameworks = $zip.Entries | Where-Object { $_.FullName -match '^lib/([^/]+)/' } |
            ForEach-Object { $Matches[1] } | Sort-Object -Unique
        if (($frameworks -join ';') -ne 'net10.0;net11.0') {
            $failures.Add("${id}: lib folders are '$($frameworks -join ';')', expected 'net10.0;net11.0'")
        }

        $reader = [System.IO.StreamReader]::new(($zip.Entries | Where-Object FullName -like '*.nuspec').Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    finally { $zip.Dispose() }

    foreach ($framework in 'net10.0', 'net11.0') {
        $group = @($nuspec.package.metadata.dependencies.group | Where-Object targetFramework -eq $framework)
        if ($group.Count -ne 1) {
            $failures.Add("${id}: expected one $framework dependency group")
            continue
        }

        $required = switch ($id) {
            'ModulusKit.Messaging' { 'Microsoft.EntityFrameworkCore', 'Microsoft.EntityFrameworkCore.Relational' }
            'ModulusKit.Testing' { 'Microsoft.EntityFrameworkCore' }
        }
        foreach ($name in $required) {
            if ($name -notin $group.dependency.id) {
                $failures.Add("${id}: $framework is missing $name")
            }
        }

        foreach ($dependency in $group.dependency) {
            if ($dependency.id -notmatch '^Microsoft\.(EntityFrameworkCore|Extensions\.)') { continue }
            $major = [int]($dependency.version.TrimStart('[', '(') -split '\.')[0]
            if ($group.targetFramework -eq 'net10.0' -and $major -ge 11) {
                $failures.Add("${id}: net10.0 depends on $($dependency.id) $($dependency.version)")
            }
            if ($group.targetFramework -eq 'net11.0' -and $major -ne 11) {
                $failures.Add("${id}: net11.0 depends on $($dependency.id) $($dependency.version)")
            }
        }
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "FAIL $_" }
    exit 1
}
Write-Host "Checked $($packageIds.Count) packages: lib/net10.0 and lib/net11.0, with the expected dependency floors."
