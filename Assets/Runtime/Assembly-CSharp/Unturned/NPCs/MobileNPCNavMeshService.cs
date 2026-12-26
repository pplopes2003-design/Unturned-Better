using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.AI;
using Debug = UnityEngine.Debug;

namespace SDG.Unturned
{
    /// <summary>
    /// NavMesh da Unity assado EM TEMPO DE EXECUCAO ao redor dos jogadores
    /// (docs/NPC_NAVMESH_PLAN.md). Ele so PLANEJA rotas; quem move o NPC
    /// continua sendo o CharacterController do motor, no servidor.
    ///
    /// Versao 2 (19/12, "o jogo esta travando"): antes, a cada 40 m andados,
    /// a caixa inteira de 160 m era refeita de uma vez (0,2 a 0,6 s com o jogo
    /// parado). Agora o NavMesh e dividido em LADRILHOS (tiles) de ~38 m,
    /// alinhados com os tiles internos da Unity. A cada poucos frames so UM
    /// ladrilho e assado (~20-40 ms). Ladrilhos ja prontos ficam; os muito
    /// longe de todos os jogadores sao apagados. Funciona com varios
    /// jogadores (multiplayer): cada um tem o seu anel de ladrilhos.
    /// </summary>
    public sealed class MobileNPCNavMeshService : MonoBehaviour
    {
        // ---- Configuracao ----

        /// <summary>Tamanho do voxel. Menor = mais preciso e mais lento.</summary>
        public static float VoxelSize = 0.15f;
        /// <summary>Voxels por lado de cada tile (Unity). 256 * 0,15 = 38,4 m.</summary>
        public static int TileVoxels = 256;
        /// <summary>Raio (em tiles) mantido ao redor de cada jogador: 2 = 5x5 tiles (~190 m).</summary>
        public static int TileRadius = 2;
        /// <summary>Tiles alem deste raio (em tiles) de todos os jogadores sao apagados.</summary>
        public static int ForgetRadius = 4;
        /// <summary>Altura coberta por cada tile, centrada no jogador (m).</summary>
        public static float VolumeHeight = 80f;
        /// <summary>Intervalo minimo entre dois tiles assados (s). Espalha o custo.</summary>
        public static float SecondsBetweenTiles = 0.1f;
        /// <summary>Espera depois que o jogador aparece, para as regioes ativarem.</summary>
        public static float FirstBakeDelaySeconds = 8f;
        /// <summary>Procura de janelas (passo 5). Desligada ate o motor saber pular.</summary>
        public static bool WindowScanEnabled = true;

        /// <summary>
        /// Mesma mascara com que o jogo move CharacterControllers: se o jogador
        /// colide, o NavMesh ve. O layer NAVMESH (objetos "Nav") fica de fora.
        /// </summary>
        public static int PhysicalLayerMask = RayMasks.CHARACTER_CONTROLLER_MOVE;
        public static bool IncludeAuthoredNavLayer = false;

        // Mesma capsula do template em MobileNPCPopulationBootstrap.
        public static float AgentRadius = 0.4f;
        public static float AgentHeight = 2f;
        public static float AgentClimb = 0.5f;
        public static float AgentSlope = 45f;

        // ---- Estado ----

        private static MobileNPCNavMeshService instance;

        private NavMeshData navMeshData;
        private NavMeshDataInstance navMeshInstance;
        private NavMeshBuildSettings buildSettings;
        private float tileWorldSize;
        private bool hasBuiltOnce;
        private float nextTileAt;
        private float anchorSeenAt = -1f;
        private float nextSummaryAt;
        private float nextWindowScanAt;
        // So vale procurar janelas de novo se algum tile mudou desde o ultimo scan.
        private bool tilesChangedSinceWindowScan;
        private int tilesBuiltSinceSummary;
        private long msSinceSummary;
        private long worstTileMs;
        private readonly Dictionary<long, float> builtTiles = new Dictionary<long, float>(); // tile -> altura usada
        private readonly List<Vector3> anchors = new List<Vector3>(8);
        private readonly List<long> forgetScratch = new List<long>(32);
        private readonly List<NavMeshBuildSource> sources = new List<NavMeshBuildSource>(1024);
        private readonly List<NavMeshBuildSource> emptySources = new List<NavMeshBuildSource>();
        private readonly List<NavMeshBuildMarkup> markups = new List<NavMeshBuildMarkup>();
        private static NavMeshPath scratchPath;
        private static readonly Vector3[] scratchCorners = new Vector3[256];

        /// <summary>True quando ja existe ao menos um tile assado.</summary>
        public static bool IsReady => instance != null && instance.hasBuiltOnce;
        /// <summary>Caixa que cobre os tiles prontos (aproximada).</summary>
        public static Bounds CurrentBounds { get; private set; }
        public static int LastRouteCornerCount { get; private set; }
        /// <summary>Motivo da ultima falha de rota, para o log.</summary>
        public static string LastFailureReason { get; private set; } = "";

        /// <summary>
        /// Existe algum jogador a menos de "radius" metros? Usado para nao gastar
        /// planejamento caro com NPCs que ninguem esta vendo.
        /// </summary>
        public static bool IsNearAnyPlayer(Vector3 position, float radius)
        {
            float sq = radius * radius;
            List<SteamPlayer> clients = Provider.clients;
            for (int i = 0; i < clients.Count; ++i)
            {
                SteamPlayer client = clients[i];
                if (client == null || client.player == null)
                    continue;
                Vector3 d = client.player.transform.position - position;
                d.y = 0f;
                if (d.sqrMagnitude <= sq)
                    return true;
            }
            return false;
        }

        // ---- Ciclo de vida ----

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
            MobileNPCWindowLinks.Clear();
            MobileNPCWindowLinks.ForgetFailures();
            if (instance != null)
            {
                Destroy(instance.gameObject);
                instance = null;
            }
        }

        private void Awake()
        {
            tileWorldSize = TileVoxels * VoxelSize;
            buildSettings = NavMesh.GetSettingsByID(0);
            buildSettings.agentRadius = AgentRadius;
            buildSettings.agentHeight = AgentHeight;
            buildSettings.agentClimb = AgentClimb;
            buildSettings.agentSlope = AgentSlope;
            buildSettings.overrideVoxelSize = true;
            buildSettings.voxelSize = VoxelSize;
            buildSettings.overrideTileSize = true;
            buildSettings.tileSize = TileVoxels;
            buildSettings.minRegionArea = 2f;
            // Height mesh nao e usado (sem NavMeshAgent) e e incompativel com
            // preserveTilesOutsideBounds, que o streaming por tiles precisa.
            buildSettings.buildHeightMesh = false;
            navMeshData = new NavMeshData(0);
            navMeshInstance = NavMesh.AddNavMeshData(navMeshData);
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
                Debug.LogError("[MobileNPCNavMesh] ERRO no servico: " + exception);
                nextTileAt = Time.realtimeSinceStartup + 5f;
            }
        }

        private void Tick()
        {
            float now = Time.realtimeSinceStartup;
            CollectAnchors();
            if (anchors.Count == 0)
            {
                anchorSeenAt = -1f;
                return;
            }
            // O Unturned so ativa os objetos das regioes perto do jogador
            // depois que ele aparece: esperar antes do primeiro tile.
            if (anchorSeenAt < 0f)
                anchorSeenAt = now;
            if (now - anchorSeenAt < FirstBakeDelaySeconds || now < nextTileAt)
                return;

            // 1) Proximo tile que falta: o mais perto de algum jogador.
            long bestKey = 0;
            float bestDistance = float.MaxValue;
            float bestHeight = 0f;
            for (int a = 0; a < anchors.Count; ++a)
            {
                Vector3 p = anchors[a];
                int cx = Mathf.FloorToInt(p.x / tileWorldSize);
                int cz = Mathf.FloorToInt(p.z / tileWorldSize);
                for (int dx = -TileRadius; dx <= TileRadius; ++dx)
                    for (int dz = -TileRadius; dz <= TileRadius; ++dz)
                    {
                        long key = Key(cx + dx, cz + dz);
                        float builtHeight;
                        // Ja assado nessa faixa de altura? (jogador subiu um morro grande = refaz)
                        if (builtTiles.TryGetValue(key, out builtHeight)
                            && Mathf.Abs(builtHeight - p.y) < VolumeHeight * 0.3f)
                            continue;
                        float distance = dx * dx + dz * dz;
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            bestKey = key;
                            bestHeight = p.y;
                        }
                    }
            }

            if (bestDistance < float.MaxValue)
            {
                BuildTile(bestKey, bestHeight);
                nextTileAt = now + SecondsBetweenTiles;
            }
            else
            {
                // Anel completo: apagar tiles longe de todos, um por vez.
                ForgetOneFarTile();
                nextTileAt = now + 0.5f;
                if (WindowScanEnabled && tilesChangedSinceWindowScan && now >= nextWindowScanAt)
                {
                    // Um scan (~0,1 s) por anel novo, no maximo 1 a cada 15 s.
                    nextWindowScanAt = now + 15f;
                    tilesChangedSinceWindowScan = false;
                    MobileNPCWindowLinks.Rebuild(NavMesh.CalculateTriangulation(), CurrentBounds);
                }
            }

            if (now >= nextSummaryAt && tilesBuiltSinceSummary > 0)
            {
                nextSummaryAt = now + 10f;
                Debug.Log("[MobileNPCNavMesh] " + tilesBuiltSinceSummary + " tiles assados nos ultimos 10 s, "
                    + msSinceSummary + " ms no total, pior tile=" + worstTileMs + " ms, tiles ativos="
                    + builtTiles.Count + ", jogadores=" + anchors.Count + ".");
                tilesBuiltSinceSummary = 0;
                msSinceSummary = 0;
                worstTileMs = 0;
            }
        }

        private void CollectAnchors()
        {
            anchors.Clear();
            List<SteamPlayer> clients = Provider.clients;
            for (int i = 0; i < clients.Count; ++i)
            {
                SteamPlayer client = clients[i];
                if (client != null && client.player != null)
                    anchors.Add(client.player.transform.position);
            }
        }

        private static long Key(int x, int z)
        {
            return ((long)x << 32) | (uint)z;
        }

        private Bounds TileBounds(long key, float centerHeight, float shrink)
        {
            int x = (int)(key >> 32);
            int z = (int)(key & 0xffffffff);
            float size = tileWorldSize - shrink * 2f;
            Vector3 center = new Vector3((x + 0.5f) * tileWorldSize, centerHeight, (z + 0.5f) * tileWorldSize);
            return new Bounds(center, new Vector3(size, VolumeHeight, size));
        }

        private Bounds TallTileBounds(long key, float centerHeight)
        {
            Bounds b = TileBounds(key, centerHeight, -0.05f);
            b.size = new Vector3(b.size.x, 1000f, b.size.z);
            return b;
        }

        private void BuildTile(long key, float height)
        {
            Stopwatch watch = Stopwatch.StartNew();
            // Coleta um pouco alem do tile (geometria na borda), mas o build
            // usa a caixa um pouco MENOR que o tile, para tocar so este tile.
            Bounds collect = TileBounds(key, height, -2f);
            // preserveTilesOutsideBounds so recalcula tiles que ficam INTEIROS dentro
            // da caixa: ela e um pouco MAIOR que o tile (vizinhos so encostam, e ficam
            // intactos). O primeiro build (sem dados ainda) grava as configuracoes no
            // NavMeshData; dai em diante cada build mexe so no proprio tile.
            Bounds build = TileBounds(key, height, -0.05f);
            // A caixa de build so precisa ser alta para conter o tile "inteiro"
            // tambem na vertical; a geometria ja vem limitada pela coleta (80 m).
            build.size = new Vector3(build.size.x, 1000f, build.size.z);
            buildSettings.preserveTilesOutsideBounds = hasBuiltOnce;
            int mask = PhysicalLayerMask | (IncludeAuthoredNavLayer ? RayMasks.NAVMESH : 0);
            sources.Clear();
            markups.Clear();
            NavMeshBuilder.CollectSources(collect, mask, NavMeshCollectGeometry.PhysicsColliders,
                0, markups, sources);
            // Malhas sem Read/Write nao funcionam no build: descartar sempre
            // (Editor e build iguais).
            int dropped = 0;
            for (int i = sources.Count - 1; i >= 0; --i)
            {
                NavMeshBuildSource source = sources[i];
                Mesh mesh = source.sourceObject as Mesh;
                if (source.shape == NavMeshBuildSourceShape.Mesh && (mesh == null || !mesh.isReadable))
                {
                    sources.RemoveAt(i);
                    ++dropped;
                }
            }
            NavMeshBuilder.UpdateNavMeshData(navMeshData, buildSettings, sources, build);
            builtTiles[key] = height;
            tilesChangedSinceWindowScan = true;
            long ms = watch.ElapsedMilliseconds;
            ++tilesBuiltSinceSummary;
            msSinceSummary += ms;
            if (ms > worstTileMs)
                worstTileMs = ms;
            if (dropped > 0)
                Debug.LogWarning("[MobileNPCNavMesh] Tile " + build.center + ": " + dropped
                    + " malhas sem Read/Write descartadas.");

            if (!hasBuiltOnce)
            {
                hasBuiltOnce = true;
                CurrentBounds = build;
                Debug.Log("[MobileNPCNavMesh] Primeiro tile pronto em " + ms + " ms (" + sources.Count
                    + " fontes). NavMesh em tiles de " + tileWorldSize.ToString("0.0") + " m.");
            }
            else
            {
                Bounds b = CurrentBounds;
                b.Encapsulate(build);
                CurrentBounds = b;
            }
        }

        private void ForgetOneFarTile()
        {
            forgetScratch.Clear();
            foreach (KeyValuePair<long, float> pair in builtTiles)
            {
                int x = (int)(pair.Key >> 32);
                int z = (int)(pair.Key & 0xffffffff);
                bool near = false;
                for (int a = 0; a < anchors.Count && !near; ++a)
                {
                    int cx = Mathf.FloorToInt(anchors[a].x / tileWorldSize);
                    int cz = Mathf.FloorToInt(anchors[a].z / tileWorldSize);
                    near = Mathf.Abs(x - cx) <= ForgetRadius && Mathf.Abs(z - cz) <= ForgetRadius;
                }
                if (!near)
                {
                    forgetScratch.Add(pair.Key);
                    break;
                }
            }
            for (int i = 0; i < forgetScratch.Count; ++i)
            {
                long key = forgetScratch[i];
                // Build sem fontes = tile vazio (apaga o NavMesh dali).
                buildSettings.preserveTilesOutsideBounds = true;
                NavMeshBuilder.UpdateNavMeshData(navMeshData, buildSettings, emptySources,
                    TallTileBounds(key, builtTiles[key]));
                builtTiles.Remove(key);
            }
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
