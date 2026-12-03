# Runs the Pipeline Explorer and starts it again whenever it exits (a crash, or a stop to pick up new code):
# each restart rebuilds first, so stopping the server process is how a code change is deployed.
# Ctrl-C twice (or closing the terminal) ends it for good.
$project = Join-Path $PSScriptRoot "PipelineExplorer.csproj"
while ($true) {
    dotnet build $project -v q --nologo | Select-String -Pattern "error|Build succeeded" | ForEach-Object { $_.Line }
    Write-Host "[keep-alive] starting the Pipeline Explorer at $(Get-Date -Format HH:mm:ss)"
    dotnet run --no-build --project $project
    Write-Host "[keep-alive] the app exited (code $LASTEXITCODE) at $(Get-Date -Format HH:mm:ss); restarting in 3 s. Ctrl-C now to stop for good."
    Start-Sleep -Seconds 3
}
