#Requires -Version 5.1
<#
Desliga (ou religa) o evento de Natal do Unturned: neve nos mapas,
texturas/arvores de inverno, enfeites e roupas natalinas dos NPCs.

Por que isso existe:
  De 7/dez ate 2/jan o Unturned liga sozinho o "feriado" de Natal
  (HolidayUtil.scheduleHolidays). Com ele ligado, o jogo troca chao,
  vegetacao e objetos do mapa pelas versoes de inverno
  (Level.shouldUseHolidayRedirects). Isso pesa em maquina com video
  integrado.

Como desliga:
  O proprio jogo tem a opcao oficial Gameplay.Allow_Holidays. Quando ela
  e false, Provider.authorityHoliday vira NONE e nada de Natal carrega.
  Este script so escreve essa linha nos arquivos de config do modo
  singleplayer:
    <Unturned>\Worlds\Singleplayer_<slot>\Config_<Dificuldade>.txt
  Nao mexe no codigo do jogo nem do mod. Cada arquivo alterado ganha uma
  copia .bak (so na primeira vez, para guardar o original).

Uso:
  powershell -ExecutionPolicy Bypass -File .\desligar-natal.ps1                 (desliga)
  powershell -ExecutionPolicy Bypass -File .\desligar-natal.ps1 -Religar        (volta ao normal)
  powershell -ExecutionPolicy Bypass -File .\desligar-natal.ps1 -Servidor MeuServ (tambem no servidor hospedado)
#>
[CmdletBinding()]
param(
 [switch]$Religar,
 [string]$Servidor = '',
 [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Unturned'
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path (Join-Path $GameDir 'Unturned.exe') -PathType Leaf)) {
 throw "Unturned.exe nao encontrado em: $GameDir (use -GameDir para indicar a pasta)"
}
if (Get-Process -Name 'Unturned' -ErrorAction SilentlyContinue) {
 throw "Feche o Unturned antes. O jogo so le a config ao entrar no mapa e pode sobrescrever o arquivo."
}

$valor = if ($Religar) { 'true' } else { 'false' }
$utf8SemBom = New-Object System.Text.UTF8Encoding($false)

# Coloca "Allow_Holidays <valor>" dentro do bloco Gameplay { } de um arquivo .txt
# no formato do Unturned (Chave Valor, blocos com chaves em linhas proprias).
function Definir-AllowHolidays([string]$arquivo) {
 $linhas = New-Object System.Collections.Generic.List[string]
 if (Test-Path $arquivo -PathType Leaf) {
  if (-not (Test-Path ($arquivo + '.bak'))) { Copy-Item -LiteralPath $arquivo -Destination ($arquivo + '.bak') }
  foreach ($l in [System.IO.File]::ReadAllLines($arquivo)) { $linhas.Add($l) }
 }

 # 1) A linha ja existe: so troca o valor.
 for ($i = 0; $i -lt $linhas.Count; $i++) {
  if ($linhas[$i] -match '^(\s*)Allow_Holidays\b') {
   $linhas[$i] = $Matches[1] + 'Allow_Holidays ' + $valor
   [System.IO.File]::WriteAllLines($arquivo, $linhas, $utf8SemBom)
   return 'atualizado'
  }
 }

 # 2) Existe um bloco Gameplay: insere logo depois do "{".
 for ($i = 0; $i -lt $linhas.Count; $i++) {
  if ($linhas[$i] -match '^\s*Gameplay\s*$') {
   for ($j = $i + 1; $j -lt $linhas.Count; $j++) {
    if ($linhas[$j] -match '^\s*\{\s*$') {
     $linhas.Insert($j + 1, "`tAllow_Holidays $valor")
     [System.IO.File]::WriteAllLines($arquivo, $linhas, $utf8SemBom)
     return 'inserido no bloco Gameplay'
    }
    if ($linhas[$j].Trim() -ne '') { break }
   }
  }
 }

 # 3) Nao ha bloco Gameplay: adiciona um no fim.
 $linhas.Add('Gameplay')
 $linhas.Add('{')
 $linhas.Add("`tAllow_Holidays $valor")
 $linhas.Add('}')
 [System.IO.File]::WriteAllLines($arquivo, $linhas, $utf8SemBom)
 return 'criado'
}

$worlds = Join-Path $GameDir 'Worlds'
$alvos = @()
# Slots de personagem 0..4 (1 gratis + 4 Gold) x 3 dificuldades.
foreach ($slot in 0..4) {
 foreach ($dif in 'EasyDifficulty', 'NormalDifficulty', 'HardDifficulty') {
  $alvos += Join-Path (Join-Path $worlds "Singleplayer_$slot") "Config_$dif.txt"
 }
}
if ($Servidor -ne '') {
 $cfgServ = Join-Path (Join-Path (Join-Path $GameDir 'Servers') $Servidor) 'Config.txt'
 if (-not (Test-Path (Split-Path $cfgServ) -PathType Container)) {
  throw "Servidor nao encontrado: $(Split-Path $cfgServ)"
 }
 $alvos += $cfgServ
}

foreach ($alvo in $alvos) {
 $pasta = Split-Path $alvo
 if (-not (Test-Path $pasta)) { New-Item -ItemType Directory -Path $pasta | Out-Null }
 $r = Definir-AllowHolidays $alvo
 Write-Host "$r -> $alvo"
}

if ($Religar) {
 Write-Host "Pronto: Natal RELIGADO (Allow_Holidays true). Entre no mapa de novo para valer."
} else {
 Write-Host "Pronto: Natal DESLIGADO (Allow_Holidays false). Entre no mapa de novo para valer."
}
