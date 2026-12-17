$ErrorActionPreference = "Stop"
$OutDir = Join-Path $PSScriptRoot "installer\publish"
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }

# Never trust timestamps: files copied from a zip can look older than the last build and
# MSBuild would then skip compiling them. Dropping obj\ forces a full compile (bin\ is kept).
Get-ChildItem (Join-Path $PSScriptRoot "src"), (Join-Path $PSScriptRoot "plugins-src") -Recurse -Directory -Filter obj -ErrorAction SilentlyContinue |
    Remove-Item -Recurse -Force

# Agent, helper and sensor service share one self-contained folder (input of GhostDeck.iss).
foreach ($project in "src\GhostDeck.Agent", "src\GhostDeck.Helper", "src\GhostDeck.Sensors") {
    dotnet publish (Join-Path $PSScriptRoot $project) -c Release -r win-x64 --self-contained -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
}

# The three projects share one folder: fail if any assembly listed in a deps.json
# is missing, or was overwritten by a different version.
$problems = foreach ($deps in Get-ChildItem $OutDir -Filter *.deps.json) {
    $json = Get-Content $deps.FullName -Raw | ConvertFrom-Json
    foreach ($target in $json.targets.PSObject.Properties) {
        foreach ($lib in $target.Value.PSObject.Properties) {
            foreach ($asset in @($lib.Value.runtime, $lib.Value.native) | Where-Object { $_ }) {
                foreach ($entry in $asset.PSObject.Properties) {
                    $name = Split-Path $entry.Name -Leaf
                    if ($name -eq "_._") { continue }
                    $file = Join-Path $OutDir $name
                    if (-not (Test-Path $file)) { "$($deps.Name): $name is missing"; continue }
                    $expected = $entry.Value.assemblyVersion
                    if (-not $expected) { continue }
                    $actual = [Reflection.AssemblyName]::GetAssemblyName($file).Version.ToString()
                    if ([version]$actual -lt [version]$expected) { "$($deps.Name): $name is $actual, expected $expected" }
                }
            }
        }
    }
}
if ($problems) { throw "Broken publish:`n$($problems -join "`n")" }

Write-Host "Published into $OutDir. Now run: ISCC.exe installer\GhostDeck.iss"