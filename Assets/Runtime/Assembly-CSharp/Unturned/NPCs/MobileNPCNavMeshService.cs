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
        /// <summary>Refaz periodicamente para pegar construcoes novas (s). 0 = nunca.</summary>
        public static float PeriodicRefreshSeconds = 60f;
        /// <summary>Tamanho do voxel. Menor = mais preciso e mais lento.</summary>
        public static float VoxelSize = 0.15f;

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
            if (navMeshInstance.valid)
                navMeshInstance.Remove();
            if (instance == this)
                instance = null;
        }

        private void Update()
        {
            if (!Provider.isServer)
                return;

            if (pendingBuild != null)
            {
                if (!pendingBuild.isDone)
                    return;
                FinishBuild();
            }

            Transform anchor = FindAnchor();
            if (anchor == null)
                return;

            Vector3 position = anchor.position;
            Vector3 flatOffset = position - builtCenter;
            flatOffset.y = 0f;
            bool needsBuild = !hasBuiltOnce
                || flatOffset.magnitude > RecenterDistance
                || Mathf.Abs(position.y - builtCenter.y) > VolumeHeight * 0.35f
                || (PeriodicRefreshSeconds > 0f && Time.realtimeSinceStartup >= nextRefreshAt);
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

            pendingBounds = bounds;
            buildStartedAt = Time.realtimeSinceStartup;
            pendingBuild = NavMeshBuilder.UpdateNavMeshDataAsync(navMeshData, settings, sources, bounds);
            builtCenter = center;
            nextRefreshAt = Time.realtimeSinceStartup + Mathf.Max(5f, PeriodicRefreshSeconds);

            Debug.Log("[MobileNPCNavMesh] Bake iniciado: centro=" + center
                + ", fontes coletadas=" + collected + ", usadas=" + sources.Count
                + ", coleta=" + collectMs + "ms, navLayer=" + IncludeAuthoredNavLayer
                + "\n  usadas por layer: " + FormatLayers(keptByLayer)
                + "\n  DESCARTADAS (malha sem Read/Write) por layer: " + FormatLayers(droppedByLayer));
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
            Debug.Log("[MobileNPCNavMesh] Bake concluido em " + seconds.ToString("0.00")
                + "s. Jogador sobre o NavMesh? " + (anchorOnMesh ? "SIM" : "NAO")
                + " (ver Scene view com AI Navigation > Show NavMesh).");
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
            if (output == null || !IsReady)
                return false;

            NavMeshHit startHit;
            NavMeshHit goalHit;
            if (!NavMesh.SamplePosition(start, out startHit, 1.5f, NavMesh.AllAreas))
                return false;
            if (!NavMesh.SamplePosition(goal, out goalHit, 2.0f, NavMesh.AllAreas))
                return false;

            if (scratchPath == null)
                scratchPath = new NavMeshPath();
            if (!NavMesh.CalculatePath(startHit.position, goalHit.position, NavMesh.AllAreas, scratchPath)
                || scratchPath.status != NavMeshPathStatus.PathComplete)
                return false;

            int count = scratchPath.GetCornersNonAlloc(scratchCorners);
            if (count < 2)
                return false;

            output.Clear();
            for (int i = 0; i < count; ++i)
                output.Add(scratchCorners[i]);
            LastRouteCornerCount = count;
            return true;
        }
    }
}
