#requires -Version 7.4
param([Parameter(Mandatory)][string]$Revision)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$root = git -C $PSScriptRoot rev-parse --show-toplevel
$commit = git -C $root rev-parse --verify --end-of-options "$Revision^{commit}"
$temp = [IO.Directory]::CreateTempSubdirectory('mib-test-').FullName
try {
    $zip = Join-Path $temp 'gateway.zip'
    git -C $root archive --format=zip "--output=$zip" $commit -- Directory.Build.props global.json `
        'src/**/*.cs' 'src/**/*.csproj' 'integrations/ManInBlack/*.cs' `
        'integrations/ManInBlack/*.csproj' integrations/ManInBlack/Offline.Config
    Expand-Archive -LiteralPath $zip -DestinationPath $temp
    Push-Location -LiteralPath $temp
    try {
        $gateway = 'src/LLMGateway'
        $sample = 'integrations/ManInBlack'
        $config = Join-Path $sample 'Offline.Config'
        foreach ($project in $gateway, $sample) {
            dotnet restore $project --configfile $config
            dotnet build $project --no-restore -c Release
        }
        # The sample always runs its offline assertions before the optional loopback checks.
        dotnet "$sample/bin/Release/net10.0/ManInBlack.Sample.dll" --gateway "$gateway/bin/Release/net10.0/LLMGateway.dll"
    }
    finally {
        Pop-Location
    }
}
finally {
    if ((Split-Path $temp -Leaf) -like 'mib-test-*' -and
        [IO.Path]::GetFullPath((Split-Path $temp -Parent)) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $temp -Recurse -Force
    }
}
