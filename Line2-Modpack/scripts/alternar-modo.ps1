#Requires -Version 5.1
<#
Alterna entre jogar COM o mod Linha 2 (offline, sem BattlEye) e o jogo
NORMAL (multiplayer com BattlEye), sem desinstalar nem recompilar nada.

Lógica: o Unturned carrega tudo o que estiver em Unturned\Modules.
- Modo Normal: a pasta do módulo é MOVIDA para fora do jogo
  (%USERPROFILE%\Unturned2-Line2-desativado). O jogo fica limpo.
- Modo Mod: a pasta volta para Unturned\Modules.
Nenhum arquivo é apagado; só muda de lugar.

Uso:
  powershell -ExecutionPolicy Bypass -File .\alternar-modo.ps1 -Modo Mod
  powershell -ExecutionPolicy Bypass -File .\alternar-modo.ps1 -Modo Normal
  powershell -ExecutionPolicy Bypass -File .\alternar-modo.ps1 -Modo Status
#>
[CmdletBinding()]
param(
 [Parameter(Mandatory=$true)][ValidateSet('Mod','Normal','Status')][string]$Modo,
 [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Unturned'
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path (Join-Path $GameDir 'Unturned.exe') -PathType Leaf)) {
 throw "Unturned.exe nao encontrado em: $GameDir"
}
$ativo = Join-Path $GameDir 'Modules\Unturned2.Line2'
$parado = Join-Path $env:USERPROFILE 'Unturned2-Line2-desativado'

function Mostrar-Estado {
 if (Test-Path $ativo) { Write-Host "ESTADO: modo MOD (modulo em $ativo). Jogue SEM BattlEye." }
 elseif (Test-Path $parado) { Write-Host "ESTADO: modo NORMAL (modulo guardado em $parado). Multiplayer com BattlEye liberado." }
 else { Write-Host "ESTADO: modulo nao instalado. Rode primeiro o build_diagnostics_windows." }
}

if ($Modo -eq 'Status') { Mostrar-Estado; exit 0 }

if (Get-Process -Name 'Unturned' -ErrorAction SilentlyContinue) {
 throw "Feche o Unturned antes de trocar de modo."
}

if ($Modo -eq 'Normal') {
 if (-not (Test-Path $ativo)) { Write-Host "O modulo ja esta fora do jogo."; Mostrar-Estado; exit 0 }
 if (Test-Path $parado) { throw "Ja existe $parado. Apague ou renomeie essa pasta antiga e tente de novo." }
 Move-Item -LiteralPath $ativo -Destination $parado
} else {
 if (Test-Path $ativo) { Write-Host "O modulo ja esta ativo."; Mostrar-Estado; exit 0 }
 if (-not (Test-Path $parado)) { throw "Nao achei o modulo guardado em $parado. Rode o build_diagnostics_windows para instalar." }
 Move-Item -LiteralPath $parado -Destination $ativo
}
Mostrar-Estado
