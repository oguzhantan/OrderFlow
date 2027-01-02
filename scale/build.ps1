# Run in the repo root after a Release build. Use portable publish to avoid parallel SDK restores.
$ErrorActionPreference = 'Stop'
foreach ($name in 'Gateway','Api','Payments','Analytics','PaymentSimulator') {
    $project = if ($name -eq 'PaymentSimulator') { 'tools' } else { 'src' }
    $folder = "tests/OrderFlow.Tests/obj/scale-$name"
    dotnet publish "$project/OrderFlow.$name" -c Release --no-restore --no-self-contained -p:UseAppHost=false -o $folder
    if ($LASTEXITCODE) { throw "Publish failed for $name" }
    if (Get-ChildItem $folder -Recurse -Force -Include '.env','*secrets*json','launchSettings.json','*.ps1') {
        throw 'Unexpected local configuration in publish output.'
    }
    docker build -f scale/Dockerfile -t "orderflow-lab-$($name.ToLowerInvariant())" $folder
    if ($LASTEXITCODE) { throw "Build failed for $name" }
}
