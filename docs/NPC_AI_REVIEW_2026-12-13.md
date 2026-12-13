# Análise da IA dos NPCs móveis (Linha 1) — 13/12/2026

Base: branch `claude/project-thread-bmhalq`, teste da Development Build de 13/12 (Player.log), leitura de `Assets/Runtime/Assembly-CSharp/Unturned/NPCs` (96 arquivos, ~40 mil linhas).

Estado: **escrito** = código existe; **compilado** = Unity compilou; **testado** = visto funcionando no jogo.

## 1. O que o log de 13/12 provou

| Item | Evidência | Estado |
|---|---|---|
| NavMesh assa na build | 8 bakes, 0,28–0,64 s cada, "rotas de teste 4/4" | testado |
| NPC usa rota do NavMesh | 8 rotas, uma com 10 cantos para 6 m (contornou paredes) | testado |
| NPCs longe do jogador sem NavMesh | 210 × `start-off-navmesh` (NPCs a 300–900 m, fora da caixa de 160 m) | esperado, ver P4 |
| Cura funciona | 3 × `Finished treatment applied=True` (HP 23→36, 43→77, 62→96) | testado |
| Recuo falha | `goal=Retreat ... hasDestination=False`: escolheu recuar mas não achou para onde | causa achada, corrigido (escrito) |
| Arma torta | `armsRaised=False`: a animação nativa `Equip` não levanta os braços no corpo do NPC | causa parcial, ver P3 |
| Janela: não vê o jogador | máscara de visão bloqueava quase todas as camadas | corrigido em parte (escrito) + log |
| Janela: não pula | nenhuma rota passa por janela (o NavMesh não sabe que dá para pular) | ver P1 |

## 2. Prioridades

### P1 — Janelas: atravessar (maior impacto, próximo passo)
**Por quê falha:** o NavMesh só conhece chão contínuo. Uma janela é uma parede com um buraco a ~0,9 m de altura, então para o NavMesh os dois lados ficam desconectados. O planejador de pulo que já existe (`MobileNPCVaultTraversal`) exige espaço livre para a cápsula de 2 m em pé, e uma janela tem só ~1,2 m de vão. Por isso ele sempre recusa.

**Solução (passo 5 do plano):**
1. Detector de janelas: ao assar, procurar vãos em paredes com parapeito de 0,5–1,1 m e vão livre de pelo menos 0,9 m de altura, com chão dos dois lados.
2. Para cada janela, criar um `NavMeshLink` (área "Window", custo alto). O NPC só passa por janela quando a porta é muito mais longe ou quando está fugindo.
3. Ao chegar no link, o motor agacha (cápsula de 1,2 m, como o jogador agachado) e faz o pulo físico que já existe.

### P2 — Visão pelas janelas (escrito, precisa de teste)
**Por quê falhava:** a máscara de visão era "tudo menos NAVMESH", incluindo objetos pequenos (cortinas, vasos), paredes invisíveis (CLIP), água, itens e volumes lógicos. O jogador enxerga através de tudo isso; o NPC não.
**Feito:** a visão agora usa as mesmas camadas que bloqueiam a sentinela nativa do jogo (`RayMasks.BLOCK_SENTRY`), mais os corpos que podem ser vistos. Quando o jogador some atrás de algo, o log mostra o colisor que bloqueou: `[MobileNPCSight] Player hidden ... collider=... layer=...`. Se a janela tiver vidro com colisor de prédio (layer Large), esse log mostra e tratamos o vidro à parte.
**Pendente:** o tiro do NPC usa `hitMask = ~0` (acerta até paredes invisíveis e volumes lógicos). O certo é a máscara de dano nativa (`RayMasks.DAMAGE_SERVER` + corpos). Fica para depois do teste da visão.

### P3 — Pose da arma
**Por quê:** a pose nativa (`Equip` parada no último quadro, igual ao jogador) não estende os braços no corpo `NPC_Client`. Então o código cai na pose calculada nos ombros, que é aproximada. Ou o esqueleto do NPC é diferente do personagem em terceira pessoa do jogador, ou o clip toca com peso/tempo errado.
**Próximo:** comparar os ossos `Left/Right_Shoulder` do `NPC_Client` com os do personagem do jogador e registrar no log o `time`/`weight` do estado `Equip`. Preciso de um print lado a lado (NPC e você com a mesma arma).

### P4 — NavMesh para NPCs longe do jogador
Hoje só existe uma caixa de 160 m ao redor do primeiro jogador. NPCs longe dela usam o planejador antigo (210 falhas no log). Como não tem ninguém olhando, isso pode ficar mais simples: um volume por jogador (multiplayer) e, longe de todos, um movimento "abstrato" barato.

### P5 — Recuo e cura juntos (escrito, precisa de teste)
**Por quê falhava:** o recuo testava **um** ponto a 9 m em linha reta, para longe da ameaça. Dentro de casa, esse ponto quase sempre cai atrás de uma parede. Nesse caso o NPC ficava parado e se curava ali mesmo, na linha de tiro. Por isso parecia que nada funcionava.
**Feito:** `MobileNPCNavMeshService.TryFindRetreatPoint` testa 24 pontos (8 direções × 8/12/16 m). Só aceita pontos com rota completa no NavMesh e prefere os que a ameaça **não vê**. O log mostra `[MobileNPCRetreat]`.
**Próximo:** fazer a cura esperar o recuo terminar (curar só escondido) e usar a animação nativa de uso do item. Hoje aparece "Native Use clip absent", então ele usa uma pose improvisada.

### P6 — Saúde do código (médio prazo)
- `MobileNPCHumanoidMotor.cs` tem 6.841 linhas e faz tudo: rota, portas, escadas, pulo, recuperação, janelas, fachadas. Quando o NavMesh cobrir portas e janelas (passos 4 e 5), dá para apagar boa parte: a grade híbrida, o scanner de fachada e o registro de portais. Isso deixa o motor muito menor e mais fácil de entender.
- 43 componentes com `Update()` por NPC. Com 20–40 NPCs, vale juntar os "ticks" lentos (decisão, percepção) num agendador que reparte os NPCs entre frames.
- 255 chamadas de `Debug.Log` espalhadas. Vale padronizar com uma chave liga/desliga por sistema, para a build normal não gravar log demais.

## 3. Ordem sugerida
1. Testar o que já foi escrito (visão + recuo + bake) numa build.
2. P1 janelas (detector + NavMeshLink + pulo agachado).
3. P3 pose da arma (com print).
4. P5 cura só depois de se esconder.
5. Zumbis andando ao redor do som de explosão (pedido do Pedro).
6. P4 e P6.
