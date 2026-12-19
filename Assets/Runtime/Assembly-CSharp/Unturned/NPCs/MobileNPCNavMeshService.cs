using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.AI;
using Debug = UnityEngine.Debug;

namespace SDG.Unturned
{
    /// <summary>
    /// Passo 2 do plano de navegacao (docs/NPC_NAVMESH_PLAN.md).
    ///
    /// O U3 SDK nao inclui o navmesh nativo dos zumbis (UnturnedPathfinding_Empty),
    /// e os mapas sao carregados em tempo de execucao, entao nao existe cena para
    /// "bakear" no Editor. Por isso este servico assa (bake) um NavMesh da Unity
    /// EM TEMPO DE EXECUCAO, so numa caixa ao redor do jogador anfitriao, de forma
    /// assincrona, e refaz quando o jogador se afasta do centro.
    ///
    /// Ele so PLANEJA rotas (NavMesh.CalculatePath). Quem move o NPC continua sendo
    /// o CharacterController do MobileNPCHumanoidMotor, no servidor. Nao usamos
    /// NavMeshAgent, para nao tirar a autoridade de fisica/movimento do servidor.
    /// </summary>
    public sealed class MobileNPCNavMeshService : MonoBehaviour
    {
        // ---- Configuracao (valores iniciais; ajustar depois dos testes) ----

        /// <summary>Tamanho horizontal da caixa assada ao redor do jogador (m).</summary>
        public static float VolumeSize = 160f;
        /// <summary>Altura da caixa (m). Cobre predios de varios andares.</summary>
        public static float VolumeHeight = 80f;
        /// <summary>Se o jogador sair mais que isso do centro, refaz o bake.</summary>
        public static float RecenterDistance = 40f;
        /// <summary>
        /// Refaz periodicamente para pegar construcoes novas (s). 0 = nunca.
        /// Desligado enquanto o bake for sincrono, para nao travar o jogo a
        /// cada minuto; construcoes novas entram no passo 6 (rebake por regiao).
        /// </summary>
        public static float PeriodicRefreshSeconds = 0f;
        /// <summary>Tamanho do voxel. Menor = mais preciso e mais lento.</summary>
        public static float VoxelSize = 0.15f;
        /// <summary>Espera depois que o jogador aparece, para as regioes ativarem.</summary>
        public static float FirstBakeDelaySeconds = 8f;
        /// <summary>Se o bake assincrono passar disso, registramos erro e refazemos.</summary>
        public static float BuildTimeoutSeconds = 90f;
        /// <summary>
        /// Teste da build Test3 (13/12): o bake assincrono chegava a 100% e o
        /// AsyncOperation nunca ficava isDone (provavelmente preso na fila de
        /// operacoes assincronas da Unity atras de outra operacao do jogo).
        /// Por isso o padrao agora e o bake SINCRONO, que mede quanto o jogo para.
        /// </summary>
        public static bool UseAsyncBake = false;

        /// <summary>
        /// Camadas cujos colisores viram geometria do NavMesh.
        /// Teste A (padrao): so geometria fisica (o que o CharacterController sente).
        /// O layer NAVMESH (objeto "Nav" simplificado de cada predio) fica de fora
        /// por padrao porque pode ser um bloco que tampa o interior; ligue
        /// IncludeAuthoredNavLayer para comparar (Teste B).
        /// Usamos exatamente a mascara com que o jogo move CharacterControllers
        /// (RayMasks.CHARACTER_CONTROLLER_MOVE): se o jogador colide, o NavMesh ve.
        /// </summary>
        public static int PhysicalLayerMask = RayMasks.CHARACTER_CONTROLLER_MOVE;
        public static bool IncludeAuthoredNavLayer = false;

        // Mesmo capsula do template em MobileNPCPopulationBootstrap
        // (height 2, radius 0.4, stepOffset 0.5, slopeLimit 75).
        // O slope do NavMesh fica em 45: rampas mais ingremes que isso sao
        // paredes/telhados na pratica, nao chao andavel.
        public static float AgentRadius = 0.4f;
        public static float AgentHeight = 2f;
        public static float AgentClimb = 0.5f;
        public static float AgentSlope = 45f;

        // ---- Estado ----

        private static MobileNPCNavMeshService instance;

        private NavMeshData navMeshData;
        private NavMeshDataInstance navMeshInstance;
        private AsyncOperation pendingBuild;
        private Bounds pendingBounds;
        private Vector3 builtCenter;
        private bool hasBuiltOnce;
        private float nextRefreshAt;
        private float buildStartedAt;
        private float nextHeartbeatAt;
        private long lastSyncBakeMs;
        private float anchorSeenAt = -1f;
        private static readonly Collider[] overlapBuffer = new Collider[8192];
        private readonly Dictionary<int, int> physicsByLayer = new Dictionary<int, int>();
        private readonly List<NavMeshBuildSource> sources = new List<NavMeshBuildSource>(4096);
        private readonly List<NavMeshBuildMarkup> markups = new List<NavMeshBuildMarkup>();
        private readonly Dictionary<int, int> keptByLayer = new Dictionary<int, int>();
        private readonly Dictionary<int, int> droppedByLayer = new Dictionary<int, int>();
        private static NavMeshPath scratchPath;
        private static readonly Vector3[] scratchCorners = new Vector3[256];

        /// <summary>True quando ja existe NavMesh assado e carregado.</summary>
        public static bool IsReady => instance != null && instance.hasBuiltOnce;
        public static Bounds CurrentBounds { get; private set; }
        public static int LastRouteCornerCount { get; private set; }
        /// <summary>Motivo da ultima falha de rota, para o log.</summary>
        public static string LastFailureReason { get; private set; } = "";

        // ---- Ciclo de vida ----

        /// <summary>Chamado pelo bootstrap depois que o mapa carregou (so servidor).</summary>
        internal static void CreateForLoadedMap()
        {
            DestroyForMapChange();
            if (!Provider.isServer)
                return;
            GameObject go = new GameObject("MobileNPC_NavMeshService");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<MobileNPCNavMeshService>();
        }

        internal static void DestroyForMapChange()
        {
            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }
        }

        private void OnDestroy()
        {
            MobileNPCWindowLinks.Clear();
            if (navMeshInstance.valid)
                navMeshInstance.Remove();
            if (instance == this)
                instance = null;
        }

        private void Update()
        {
            if (!Provider.isServer)
                return;
            try
            {
                Tick();
            }
            catch (System.Exception exception)
            {
                // Sem isso, uma excecao aqui pararia o servico em silencio.
                Debug.LogError("[MobileNPCNavMesh] ERRO no servico: " + exception);
                pendingBuild = null;
                nextRefreshAt = Time.realtimeSinceStartup + 10f;
            }
        }

        private void Tick()
        {
            float now = Time.realtimeSinceStartup;

            if (pendingBuild != null)
            {
                if (!pendingBuild.isDone)
                {
                    // Batimento: prova no log que o bake esta andando (ou travou).
                    if (now >= nextHeartbeatAt)
                    {
                        nextHeartbeatAt = now + 5f;
                        Debug.Log("[MobileNPCNavMesh] Bake em andamento: "
                            + (pendingBuild.progress * 100f).ToString("0") + "%, "
                            + (now - buildStartedAt).ToString("0") + "s.");
                    }
                    if (now - buildStartedAt > BuildTimeoutSeconds)
                    {
                        Debug.LogError("[MobileNPCNavMesh] Bake assincrono passou de "
                            + BuildTimeoutSeconds + "s sem terminar. Abandonando e tentando de novo em 30s.");
                        pendingBuild = null;
                        nextRefreshAt = now + 30f;
                    }
                    return;
                }
                FinishBuild();
            }

            Transform anchor = FindAnchor();
            if (anchor == null)
            {
                anchorSeenAt = -1f;
                return;
            }

            // O Unturned so ativa os objetos (e os colisores) das regioes perto do
            // jogador DEPOIS que ele aparece. Se assarmos no primeiro frame, quase
            // nada existe ainda (foi o que o teste de 13/12 mostrou: 15 fontes).
            if (anchorSeenAt < 0f)
                anchorSeenAt = now;
            if (now - anchorSeenAt < FirstBakeDelaySeconds)
                return;

            Vector3 position = anchor.position;
            Vector3 flatOffset = position - builtCenter;
            flatOffset.y = 0f;
            bool needsBuild = !hasBuiltOnce
                || flatOffset.magnitude > RecenterDistance
                || Mathf.Abs(position.y - builtCenter.y) > VolumeHeight * 0.35f
                || (PeriodicRefreshSeconds > 0f && now >= nextRefreshAt);
            if (needsBuild)
                StartBuild(position);
        }

        /// <summary>
        /// Por enquanto: o primeiro jogador conectado (no singleplayer, o anfitriao).
        /// Varios jogadores distantes entre si ficam para um passo posterior.
        /// </summary>
        private static Transform FindAnchor()
        {
            List<SteamPlayer> clients = Provider.clients;
            for (int i = 0; i < clients.Count; ++i)
            {
                SteamPlayer client = clients[i];
                if (client != null && client.player != null)
                    return client.player.transform;
            }
            return null;
        }

        // ---- Bake ----

        private void StartBuild(Vector3 center)
        {
            Stopwatch watch = Stopwatch.StartNew();
            Bounds bounds = new Bounds(center, new Vector3(VolumeSize, VolumeHeight, VolumeSize));

            int mask = PhysicalLayerMask;
            if (IncludeAuthoredNavLayer)
                mask |= RayMasks.NAVMESH;

            sources.Clear();
            markups.Clear();
            NavMeshBuilder.CollectSources(bounds, mask, NavMeshCollectGeometry.PhysicsColliders,
                0, markups, sources);
            int collected = sources.Count;
            FilterUnreadableMeshes();
            int physicsColliders = CountPhysicsColliders(bounds, mask);
            long collectMs = watch.ElapsedMilliseconds;

            if (navMeshData == null)
            {
                navMeshData = new NavMeshData(0);
                navMeshInstance = NavMesh.AddNavMeshData(navMeshData);
            }

            NavMeshBuildSettings settings = NavMesh.GetSettingsByID(0);
            settings.agentRadius = AgentRadius;
            settings.agentHeight = AgentHeight;
            settings.agentClimb = AgentClimb;
            settings.agentSlope = AgentSlope;
            settings.overrideVoxelSize = true;
            settings.voxelSize = VoxelSize;
            settings.minRegionArea = 2f;
            // Altura exata da superficie (escadas): cantos da rota ficam no degrau real.
            settings.buildHeightMesh = true;

            pendingBounds = bounds;
            buildStartedAt = Time.realtimeSinceStartup;
            nextHeartbeatAt = buildStartedAt + 5f;
            builtCenter = center;
            nextRefreshAt = Time.realtimeSinceStartup + Mathf.Max(5f, PeriodicRefreshSeconds);
            if (UseAsyncBake)
            {
                pendingBuild = NavMeshBuilder.UpdateNavMeshDataAsync(navMeshData, settings, sources, bounds);
            }
            else
            {
                Stopwatch bakeWatch = Stopwatch.StartNew();
                bool ok = NavMeshBuilder.UpdateNavMeshData(navMeshData, settings, sources, bounds);
                lastSyncBakeMs = bakeWatch.ElapsedMilliseconds;
                if (!ok)
                    Debug.LogError("[MobileNPCNavMesh] UpdateNavMeshData (sincrono) retornou false.");
            }

            Debug.Log("[MobileNPCNavMesh] Bake iniciado: centro=" + center
                + ", fontes coletadas=" + collected + ", usadas=" + sources.Count
                + ", coleta=" + collectMs + "ms, navLayer=" + IncludeAuthoredNavLayer
                + "\n  colisores fisicos ativos na caixa (Physics.OverlapBox): " + physicsColliders
                + " -> " + FormatLayers(physicsByLayer)
                + "\n  usadas por layer: " + FormatLayers(keptByLayer)
                + "\n  DESCARTADAS (malha sem Read/Write) por layer: " + FormatLayers(droppedByLayer)
                + (UseAsyncBake ? "" : "\n  bake sincrono: " + lastSyncBakeMs + "ms (o jogo para esse tempo)"));
            if (!UseAsyncBake)
                FinishBuild();
        }

        /// <summary>
        /// Num build (fora do Editor) a Unity nao consegue ler malhas sem Read/Write,
        /// e o predio sumiria do NavMesh (NPC "atravessaria" a parede no plano).
        /// No Editor ela consegue, o que esconderia o problema. Entao descartamos
        /// essas malhas SEMPRE, para o Editor e o build se comportarem igual, e
        /// contamos por layer para o log mostrar o tamanho do problema.
        /// </summary>
        private void FilterUnreadableMeshes()
        {
            keptByLayer.Clear();
            droppedByLayer.Clear();
            for (int i = sources.Count - 1; i >= 0; --i)
            {
                NavMeshBuildSource source = sources[i];
                int layer = source.component != null ? source.component.gameObject.layer : -1;
                Mesh mesh = source.sourceObject as Mesh;
                bool unreadable = source.shape == NavMeshBuildSourceShape.Mesh
                    && (mesh == null || !mesh.isReadable);
                Dictionary<int, int> bucket = unreadable ? droppedByLayer : keptByLayer;
                int count;
                bucket.TryGetValue(layer, out count);
                bucket[layer] = count + 1;
                if (unreadable)
                    sources.RemoveAt(i);
            }
        }

        /// <summary>
        /// Conta, pela fisica, quantos colisores ativos existem na caixa. Se este
        /// numero for bem maior que "fontes coletadas", o problema esta na coleta;
        /// se for parecido e pequeno, os objetos ainda nao estavam ativos.
        /// </summary>
        private int CountPhysicsColliders(Bounds bounds, int mask)
        {
            physicsByLayer.Clear();
            int count = Physics.OverlapBoxNonAlloc(bounds.center, bounds.extents, overlapBuffer,
                Quaternion.identity, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; ++i)
            {
                int layer = overlapBuffer[i].gameObject.layer;
                int n;
                physicsByLayer.TryGetValue(layer, out n);
                physicsByLayer[layer] = n + 1;
                overlapBuffer[i] = null;
            }
            return count;
        }

        private static string FormatLayers(Dictionary<int, int> byLayer)
        {
            if (byLayer.Count == 0)
                return "(nenhuma)";
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<int, int> pair in byLayer)
            {
                string name = pair.Key >= 0 ? LayerMask.LayerToName(pair.Key) : "?";
                sb.Append(name).Append('(').Append(pair.Key).Append(")=").Append(pair.Value).Append(' ');
            }
            return sb.ToString();
        }

        private void FinishBuild()
        {
            pendingBuild = null;
            hasBuiltOnce = true;
            CurrentBounds = pendingBounds;
            float seconds = Time.realtimeSinceStartup - buildStartedAt;

            NavMeshHit hit;
            bool anchorOnMesh = NavMesh.SamplePosition(builtCenter, out hit, 3f, NavMesh.AllAreas);

            // Tamanho do resultado: 0 triangulos = nada andavel foi gerado.
            NavMeshTriangulation triangulation = NavMesh.CalculateTriangulation();
            int triangles = triangulation.indices != null ? triangulation.indices.Length / 3 : 0;

            // Auto-teste de rota: do jogador ate 4 pontos a 12 m (N, L, S, O).
            int complete = 0;
            if (anchorOnMesh)
            {
                if (scratchPath == null)
                    scratchPath = new NavMeshPath();
                Vector3[] directions = { Vector3.forward, Vector3.right, Vector3.back, Vector3.left };
                for (int i = 0; i < directions.Length; ++i)
                {
                    NavMeshHit target;
                    if (NavMesh.SamplePosition(hit.position + directions[i] * 12f, out target, 4f, NavMesh.AllAreas)
                        && NavMesh.CalculatePath(hit.position, target.position, NavMesh.AllAreas, scratchPath)
                        && scratchPath.status == NavMeshPathStatus.PathComplete)
                        ++complete;
                }
            }

            try
            {
                MobileNPCWindowLinks.Rebuild(triangulation, CurrentBounds);
            }
            catch (System.Exception exception)
            {
                Debug.LogError("[MobileNPCWindow] ERRO ao procurar janelas: " + exception);
            }

            Debug.Log("[MobileNPCNavMesh] Bake concluido em " + seconds.ToString("0.00")
                + "s. Triangulos=" + triangles
                + ", jogador sobre o NavMesh? " + (anchorOnMesh ? "SIM" : "NAO")
                + (anchorOnMesh ? " (ponto=" + hit.position + ")" : "")
                + ", rotas de teste completas=" + complete + "/4.");
        }

        // ---- Consulta de rota (usada pelo MobileNPCIndependentRouteProvider) ----

        /// <summary>
        /// Calcula uma rota completa no NavMesh assado. Retorna false (e o motor cai
        /// no planejador antigo) se nao ha NavMesh, se inicio/fim estao fora dele,
        /// ou se a rota so e parcial. Nunca teleporta nem move o NPC.
        /// </summary>
        public static bool TryCalculateRoute(Vector3 start, Vector3 goal, List<Vector3> output)
        {
            LastRouteCornerCount = 0;
            LastFailureReason = "";
            if (output == null || !IsReady)
            {
                LastFailureReason = "navmesh-not-ready";
                return false;
            }

            NavMeshHit startHit;
            NavMeshHit goalHit;
            if (!NavMesh.SamplePosition(start, out startHit, 1.5f, NavMesh.AllAreas))
            {
                LastFailureReason = "start-off-navmesh";
                return false;
            }
            if (!NavMesh.SamplePosition(goal, out goalHit, 2.0f, NavMesh.AllAreas))
            {
                LastFailureReason = CurrentBounds.Contains(goal) ? "goal-off-navmesh" : "goal-outside-baked-box";
                return false;
            }

            if (scratchPath == null)
                scratchPath = new NavMeshPath();
            if (!NavMesh.CalculatePath(startHit.position, goalHit.position, NavMesh.AllAreas, scratchPath)
                || scratchPath.status != NavMeshPathStatus.PathComplete)
            {
                LastFailureReason = "path-" + scratchPath.status;
                return false;
            }

            int count = scratchPath.GetCornersNonAlloc(scratchCorners);
            if (count < 2)
                return false;

            output.Clear();
            for (int i = 0; i < count; ++i)
                output.Add(scratchCorners[i]);
            LastRouteCornerCount = count;
            return true;
        }

        // ---- Ponto de recuo (usado pelo MobileNPCBrainDriver) ----

        private static NavMeshPath retreatPath;

        /// <summary>
        /// Procura um lugar para recuar que o NPC consiga ALCANCAR andando e,
        /// de preferencia, onde a ameaca NAO o veja (parede no meio).
        ///
        /// Logica: testa 8 direcoes num leque de 240 graus virado para longe da
        /// ameaca, a 8, 12 e 16 m. Para cada ponto: (1) existe chao no NavMesh?
        /// (2) existe rota completa ate la, sem volta enorme? (3) a ameaca tem
        /// linha de visao ate o ponto? Ganha o ponto com melhor nota:
        /// longe da ameaca + escondido - caminho longo.
        /// Antes, o codigo testava UM ponto a 9 m em linha reta; dentro de casa
        /// esse ponto quase sempre caia atras de uma parede e o NPC ficava parado.
        /// </summary>
        public static bool TryFindRetreatPoint(Vector3 from, Vector3 threat, out Vector3 best)
        {
            best = from;
            if (!IsReady)
                return false;
            NavMeshHit startHit;
            if (!NavMesh.SamplePosition(from, out startHit, 1.5f, NavMesh.AllAreas))
                return false;
            if (retreatPath == null)
                retreatPath = new NavMeshPath();

            Vector3 away = from - threat;
            away.y = 0f;
            if (away.sqrMagnitude < 0.01f)
                away = Vector3.forward;
            away.Normalize();

            float[] distances = { 8f, 12f, 16f };
            float bestScore = float.NegativeInfinity;
            bool found = false;
            Vector3 threatEye = threat + Vector3.up * 1.5f;
            for (int d = 0; d < 8; ++d)
            {
                float angle = -120f + d * (240f / 7f);
                Vector3 direction = Quaternion.AngleAxis(angle, Vector3.up) * away;
                for (int r = 0; r < distances.Length; ++r)
                {
                    NavMeshHit pointHit;
                    if (!NavMesh.SamplePosition(startHit.position + direction * distances[r],
                        out pointHit, 2f, NavMesh.AllAreas))
                        continue;
                    if (!NavMesh.CalculatePath(startHit.position, pointHit.position,
                        NavMesh.AllAreas, retreatPath)
                        || retreatPath.status != NavMeshPathStatus.PathComplete)
                        continue;
                    float pathLength = 0f;
                    int corners = retreatPath.GetCornersNonAlloc(scratchCorners);
                    for (int c = 1; c < corners; ++c)
                        pathLength += Vector3.Distance(scratchCorners[c - 1], scratchCorners[c]);
                    // Rota que passa perto da ameaca ou da volta enorme: descarta.
                    if (pathLength > distances[r] * 2.5f)
                        continue;
                    bool hidden = Physics.Linecast(threatEye, pointHit.position + Vector3.up * 1.4f,
                        RayMasks.BLOCK_SENTRY, QueryTriggerInteraction.Ignore);
                    float score = Vector3.Distance(pointHit.position, threat)
                        + (hidden ? 12f : 0f) - pathLength * 0.4f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = pointHit.position;
                        found = true;
                    }
                }
            }
            return found;
        }
    }
}
