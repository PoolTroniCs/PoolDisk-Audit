# Monta os dois arquivos que vão pro GitHub Releases: o .zip, que não precisa instalar, e o instalador. Não publica nada.
# Com -Teste, gera também um instalador que só mexe na pasta da variável POOLDISK_TESTE.
param([switch]$Teste)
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
function Assert-Clean($file) {

    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $texts = [Text.Encoding]::UTF8.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes)
    if ($bytes.Length -gt 1) { $texts += [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
    foreach ($p in $private) { foreach ($t in $texts) { if ($t.IndexOf($p, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "Dado deste PC dentro de $($file.Name)." } } }
}
Get-ChildItem $out -Recurse -File | ForEach-Object { Assert-Clean $_ }
Compress-Archive "$out\*" $zip

# O instalador leva esse mesmo .zip dentro. O compilador é o que já vem no Windows.
$setup = "$PSScriptRoot\dist\PoolDiskAudit-$version-Instalador.exe"
$info = "$PSScriptRoot\instalador\obj"
$null = New-Item -ItemType Directory -Force $info
Set-Content "$info\versao.cs" "[assembly: System.Reflection.AssemblyVersion(`"$version.0`")]" -Encoding utf8
function Build-Setup($target, $extra) {
    if (Test-Path $target) { Remove-Item $target }
    $refs = 'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll', 'Microsoft.CSharp.dll' | ForEach-Object { "/r:$_" }
    $log = & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /noconfig /utf8output /codepage:65001 /optimize+ /debug- /platform:x64 /warnaserror+ @refs "/resource:$zip,pacote.zip" "/win32icon:$PSScriptRoot\src\app.ico" "/out:$target" @extra "$PSScriptRoot\instalador\Instalador.cs" "$info\versao.cs"
    if ($LASTEXITCODE) { $log; throw 'O instalador não compilou.' }
}
Build-Setup $setup @('/target:winexe', "/win32manifest:$PSScriptRoot\instalador\app.manifest")
Assert-Clean (Get-Item $setup)
if ($Teste) { Build-Setup "$info\InstaladorTeste.exe" @('/target:exe', '/define:TESTE') }
"$zip"
"SHA-256: $((Get-FileHash $zip).Hash.ToLower())"
"$setup"
"SHA-256: $((Get-FileHash $setup).Hash.ToLower())"
"$([math]::Round((Get-Item $zip).Length / 1MB, 2)) MB e $([math]::Round((Get-Item $setup).Length / 1MB, 2)) MB, sem dados deste PC."
