# NPCs dentro de construções: diagnóstico e plano com o NavMesh da Unity

Data: 2026-12-13. Branch de trabalho: `claude/project-thread-bmhalq` (criada a partir de `feature/release-candidate-cycle-2026-11-04`, a ponta mais nova da Linha 1 / jogo próprio).

Estado de cada passo: **escrito** (código existe), **compilado** (Unity abriu sem erro), **testado** (funcionou no jogo). Nada aqui está compilado ou testado ainda.

## 1. O que existe hoje (Linha 1)

- O projeto é o U3 SDK (código-fonte do Unturned 3) com ~100 arquivos novos em `Assets/Runtime/Assembly-CSharp/Unturned/NPCs` (~40 mil linhas): cérebro, combate, inventário, rádio, facções, persistência, host para amigos.
- A navegação dos NPCs foi construída **à mão**, em camadas:
  - `HybridNPCGridPlanner`: A* numa grade local (até ~30 m) feita com raycasts e testes de cápsula.
  - `MobileNPCIndependentRouteProvider`: junta a grade, a memória espacial e o registro de "portais" observados.
  - `HybridNPCObservedPortalRegistry` / `HybridNPCPortalProbe` / scanner de fachada no `MobileNPCHumanoidMotor` (6.800 linhas): tentam **descobrir** portas e janelas olhando a geometria.
  - `MobileNPCDoorNavigation`: abre portas nativas destrancadas (`InteractableDoor`).
- A telemetria de 30/10/2026 (Combat Total) registrou **32 tentativas de rota híbrida, 0 rotas encontradas**, 9 aberturas de fachada "verificadas" e erros repetidos de "No connected corridor".

## 2. Por que a navegação falha (causas-raiz)

1. **O jogo não tem NavMesh nenhum.** `Level/UnturnedPathfinding.cs` só usa o navmesh dos zumbis com `WITH_ASPFP`, e o SDK não inclui essa biblioteca (A* Pathfinding Project, paga). Sem o define, o jogo usa `UnturnedPathfinding_Empty`. Ou seja: não existe um mapa de "onde dá para andar". Todo o resto tentou substituir isso com raycasts.
2. **O módulo de navegação da Unity estava desligado.** `Packages/manifest.json` não tinha `com.unity.modules.ai`. Por isso, em outubro, um commit removeu `UnityEngine.AI` do motor: o código não compilava. A navegação "oficial" da Unity nunca foi uma opção ativa.
3. **Uma grade de raycasts não entende "ambiente".** Ela só enxerga ~30 m, um andar por vez, e precisa *adivinhar* que um buraco na parede é uma porta. Uma porta de casa tem ~1 m de largura e a cápsula do NPC tem 0,8 m: com células de 0,45 m, qualquer erro de meio centímetro na amostragem fecha a passagem. É isso que o log mostra (abertura vista, rota não encontrada).
4. **Mapas são carregados em tempo de execução.** O mapa (ex.: Washington) não é uma cena Unity, então não dá para fazer o "Bake" no Editor como nos tutoriais. O NavMesh precisa ser **assado em runtime**, por pedaços, ao redor de onde há jogadores.
5. **Malhas sem Read/Write.** Num build (fora do Editor), a Unity só consegue usar no bake as malhas marcadas como legíveis. O próprio Unturned exige isso dos objetos "Nav" (`ObjectAsset.ensureNavMeshReadable`). Se as paredes físicas de um prédio não forem legíveis, elas somem do NavMesh. No Editor isso fica escondido. O passo 2 trata isso igual no Editor e no build, e mede.

## 3. A solução: pacote AI Navigation da Unity (sem escrever navmesh do zero)

Ideia central: a Unity **calcula** onde dá para andar (voxeliza os colisores, gera polígonos, faz A* neles). Nós só **usamos a rota** e continuamos movendo o NPC com o `CharacterController` do motor, no servidor. Não usamos `NavMeshAgent`, para não tirar a autoridade do servidor nem brigar com a física.

| Problema | Ferramenta da Unity |
|---|---|
| Saber onde dá para andar, inclusive dentro de casas e escadas | `NavMeshBuilder.UpdateNavMeshDataAsync` em runtime |
| Portas (abrir antes de passar) | colisor da porta fora do bake + área "Door" (`NavMeshBuildMarkup` / `NavMeshModifierVolume`) |
| Porta trancada | `NavMeshObstacle` com *carving* (fura o NavMesh enquanto está trancada) |
| Janelas (pular) e escadas de mão | `NavMeshLink` com área "Window"/"Ladder" e custo maior |
| Construções que o jogador coloca | rebake só do pedaço afetado (assíncrono) |

## 4. Plano em passos pequenos

Cada passo tem um teste. Só seguimos quando o anterior passar.

1. **Instalar o AI Navigation** (`com.unity.ai.navigation` 1.1.5 + `com.unity.modules.ai`). *Teste:* o projeto abre sem erros no Console. — **escrito**
2. **Assar o NavMesh em runtime ao redor do jogador** (`MobileNPCNavMeshService`): caixa de 160×80×160 m, assíncrona, refeita quando o jogador anda 40 m ou a cada 60 s. Usa as mesmas camadas com que o jogo move o jogador (`RayMasks.CHARACTER_CONTROLLER_MOVE`). Descarta e conta malhas sem Read/Write. *Teste:* ver o NavMesh azul dentro das casas na Scene view e ler o log. — **escrito**
3. **NPC planeja pelo NavMesh primeiro** (`MobileNPCIndependentRouteProvider`): se houver rota completa, usa; senão cai no planejador antigo (nada foi removido). *Teste:* NPC entra numa casa com a porta aberta. — **escrito**
4. **Portas:** tirar o colisor das portas do bake, marcar o vão com área "Door"; quando a rota passa por "Door", o motor chama o `MobileNPCDoorNavigation` que já existe. Porta trancada ganha `NavMeshObstacle` com carving.
5. **Janelas e escadas de mão:** transformar as aberturas que o scanner atual já confirma em `NavMeshLink` (área "Window", custo alto), e o motor executa o pulo/vault quando a rota usa o link.
6. **Construções dinâmicas:** quando uma barricada/estrutura é colocada ou destruída, marcar só aquela região para rebake.
7. **Vários jogadores longe uns dos outros:** um volume por jogador (hoje é só o primeiro jogador conectado).
8. **Limpeza:** só depois que 3–6 estiverem testados, aposentar a grade e o registro de portais antigos.

## 5. Como testar os passos 1–3 (Windows, Unity 2022.3.62f3)

1. No GitHub Desktop: *Fetch origin*, trocar para a branch `claude/project-thread-bmhalq`, *Pull*.
2. Abrir o projeto no Unity Hub. A Unity vai baixar o pacote (leva alguns minutos). Se aparecer erro de versão do pacote: *Window > Package Manager > Unity Registry > AI Navigation > Install* (escolhe a versão certa sozinho) e me avise qual foi.
3. Console sem erros vermelhos = passo 1 **compilado**. Se houver erro, copie a **primeira** linha vermelha.
4. Dar Play, entrar em Washington (singleplayer). Procurar no Console:
   - `[MobileNPCNavMesh] Bake iniciado:` com as contagens "usadas por layer" e "DESCARTADAS".
   - `[MobileNPCNavMesh] Bake concluido em X s. Jogador sobre o NavMesh? SIM`.
5. Com o jogo rodando, aba **Scene**, ativar o overlay *AI Navigation* e marcar *Show NavMesh*. Ir até uma casa: o chão de dentro deve aparecer azul e as paredes devem cortar o azul. Tirar um print.
6. Spawnar um NPC perto de uma casa com a porta **aberta** e dar a ele um destino dentro. Procurar `[MobileNPCNavMesh] Rota NavMesh para ...`.
7. Me mandar: o print, as linhas `[MobileNPCNavMesh]`, o tempo do bake e o FPS durante o bake.

O que cada resultado significa:
- Muitas "DESCARTADAS" nas camadas Large/Medium: as paredes dos prédios não são legíveis no build. Próximo passo: testar com `IncludeAuthoredNavLayer = true` (objetos "Nav" do mapa, que são legíveis).
- Interior das casas sem azul com o Nav layer ligado: os objetos "Nav" tampam o interior; fica só a geometria física.
- Bake acima de ~3 s ou travadas: diminuir `VolumeSize` ou aumentar `VoxelSize`.

## 6. Aviso sobre o nome

O jogo pode ser distribuído grátis entre amigos pela licença do U3 SDK, mas **não com o nome "Unturned"** (marca da Smartly Dressed Games). "Unturned 2" serve como nome interno; para distribuir, escolher outro nome.

## 7. Resultado do teste de 13/12 e diagnóstico pela build

Teste no Editor (Washington): só apareceu `Bake iniciado` com **15 fontes** (deveria ser centenas numa cidade) e nenhuma linha de conclusão; nada azul na Scene view.

Hipótese principal: o bake começava no primeiro frame em que o jogador existe, antes de o Unturned ativar os objetos das regiões próximas (`LevelObject.UpdateActiveAndRenderersEnabled`). Correção: esperar 8 s depois de o jogador aparecer. Novos logs:
- `colisores fisicos ativos na caixa`: contagem pela física, para comparar com as fontes coletadas.
- `Bake em andamento: X%, Ys`: a cada 5 s, prova que o bake não travou. Passou de 90 s, registra ERRO e tenta de novo.
- `Bake concluido ... Triangulos=N ... rotas de teste completas=K/4`: tamanho do NavMesh e 4 rotas de teste de 12 m a partir do jogador.
- `Sem rota NavMesh para <NPC> (motivo)`: `start-off-navmesh`, `goal-off-navmesh`, `goal-outside-baked-box` ou `path-PathPartial`.

Onde ficam os logs da build no Windows:
- `Logs\Client.log`, dentro da pasta da build (ao lado do `.exe`).
- `%USERPROFILE%\AppData\LocalLow\Smartly Dressed Games\Unturned\Player.log` (cole esse caminho na barra do Explorer).
