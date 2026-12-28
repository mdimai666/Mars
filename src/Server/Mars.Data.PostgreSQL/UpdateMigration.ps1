if ($args.Count -ne 0) {
    Write-Error "Usage: .\UpdateMigration.ps1"
    exit 1
}

# Apply core and CMS together through the same entry point as the application.
$project = Join-Path $PSScriptRoot '..\..\Mars.WebApp\Mars.WebApp.csproj'
dotnet run --project $project --no-launch-profile -- migrate
exit $LASTEXITCODE
