# Monta o pacote que vai pro GitHub Releases. Não publica nada.
$ErrorActionPreference = 'Stop'
$version = ([xml](Get-Content "$PSScriptRoot\src\PoolDiskAudit.csproj")).Project.PropertyGroup.Version | Where-Object { $_ }
$out = "$PSScriptRoot\dist\pacote-$version"
$zip = "$PSScriptRoot\dist\PoolDiskAudit-$version.zip"
if (Test-Path $out) { Remove-Item $out -Recurse }
if (Test-Path $zip) { Remove-Item $zip }
$log = dotnet publish "$PSScriptRoot\src" -c Release -r win-x64 --self-contained false -o $out
if ($LASTEXITCODE) { $log; throw 'Não compilou.' }
Remove-Item "$out\*.xml", "$out\*.pdb" -ErrorAction SilentlyContinue

# Nada deste PC pode ir junto: procura o caminho do projeto, o usuário e o nome do PC, em UTF-8 e UTF-16.
$private = @($PSScriptRoot, $env:USERPROFILE, $env:COMPUTERNAME) + @(git -C $PSScriptRoot config --global user.email) | Where-Object { $_ }
foreach ($file in Get-ChildItem $out -Recurse -File) {
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $texts = [Text.Encoding]::UTF8.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes)
    if ($bytes.Length -gt 1) { $texts += [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
    foreach ($p in $private) { foreach ($t in $texts) { if ($t.IndexOf($p, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "Dado deste PC dentro de $($file.Name)." } } }
}
Compress-Archive "$out\*" $zip
"$zip"
"SHA-256: $((Get-FileHash $zip).Hash.ToLower())"
"$([math]::Round((Get-Item $zip).Length / 1MB, 2)) MB, sem dados deste PC."
