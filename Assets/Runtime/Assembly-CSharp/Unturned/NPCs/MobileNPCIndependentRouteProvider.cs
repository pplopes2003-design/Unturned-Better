using System.Collections.Generic;
using UnityEngine;

namespace SDG.Unturned
{
    /// <summary>
    /// NPC-only geometry-derived A* routing provider. No Pathfinding namespace,
    /// Seeker, baked navmesh, or Unturned zombie graph dependency.
    /// Runs on the server Unity thread with a shared planning throttle.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(CharacterController))]
    public sealed class MobileNPCIndependentRouteProvider : MonoBehaviour
    {
        [SerializeField] private LayerMask navigationMask = ~0;
        [SerializeField] private float searchRadius = 30f;
        [SerializeField] private int maximumExpansions = 1700;
        [SerializeField] private float replanningInterval = 1.0f;
        /// <summary>
        /// Passo 3 do plano de NavMesh: tenta primeiro uma rota completa no NavMesh
        /// da Unity assado em runtime (MobileNPCNavMeshService). Se nao houver,
        /// cai no planejador fisico antigo, sem mudar nada nele.
        /// Desligue para comparar o comportamento antigo.
        /// </summary>
        public static bool UseUnityNavMeshFirst = true;
        /// <summary>
        /// 2026-12-19 (travamentos): NPCs a mais que isso de TODOS os jogadores
        /// nao usam o planejador fisico caro (A* com centenas de testes de
        /// capsula). Ninguem ve: andam em linha reta ate o destino e o
        /// CharacterController resolve as colisoes. Ao chegar perto de um
        /// jogador, voltam ao NavMesh normal.
        /// </summary>
        public static float FarFromPlayersRadius = 150f;
        private float nextNavMeshRequestAt;
        private float nextNavMeshLogAt;

        private CharacterController controller;
        private MobileNPCSpatialMemory spatialMemory;
        private readonly List<Vector3> approachLeg = new List<Vector3>(48);
        private readonly List<Vector3> finalLeg = new List<Vector3>(48);
        private float nextRequestAt;
        private static float nextSharedRequestAt;
        private string diagnosticStatus = "ready";
        public bool IsAvailable => isActiveAndEnabled;
        public bool IsRequestPending => false; // synchronous, bounded request
        public bool LastPathFailed { get; private set; }
        public string DiagnosticStatus => diagnosticStatus;
        public string ObservedBackendName => "npc-owned-physics-astar";

        private void Awake()
        {
            controller = GetComponent<CharacterController>();
            // Do not treat authored pathfinding and door marker volumes
            // as blocking physical geometry during scans or route search.
            navigationMask = (int)navigationMask & ~(RayMasks.NAVMESH | RayMasks.LOGIC);
            spatialMemory = GetComponent<MobileNPCSpatialMemory>();
            if (spatialMemory == null)
                spatialMemory = gameObject.AddComponent<MobileNPCSpatialMemory>();
        }

        private void Update()
        {
            if (!Provider.isServer || controller == null || spatialMemory == null) return;
            // Ninguem por perto: a memoria espacial (raycasts) nao vale o custo.
            if (Time.frameCount % 15 != (GetInstanceID() & 15) % 15) return;
            if (!MobileNPCNavMeshService.IsNearAnyPlayer(transform.position, FarFromPlayersRadius)) return;
            // Excluding the entire NPC layer also hides building geometry when a
            // map happens to reuse that layer. The sensor already filters the
            // owner's transform hierarchy, so preserve world collision layers.
            spatialMemory.Scan(transform.position, navigationMask, transform);
        }

        /// <summary>
        /// Only a verified short gateway stage for a far-away objective,
        /// never a promise that the entire distant route was solved.
        /// </summary>
        public bool TryGetConfirmedGatewayStage(Vector3 start, Vector3 distantGoal,
            List<Vector3> output)
        {
            if (output == null) return false;
            output.Clear();
            if (!Provider.isServer || !isActiveAndEnabled || controller == null
                || Time.time < nextRequestAt || Time.time < nextSharedRequestAt)
                return false;
            nextRequestAt = Time.time + Mathf.Max(0.5f, replanningInterval);
            nextSharedRequestAt = Time.time + 0.15f;
            HybridNPCGridPlanner.Settings settings = BuildSettings();
            bool staged = HybridNPCObservedPortalRegistry.TryStageThroughConfirmedCrossing(
                start, distantGoal, settings, output);
            diagnosticStatus = staged ? "verified-gateway-stage" : "no-confirmed-gateway";
            return staged;
        }

        private HybridNPCGridPlanner.Settings BuildSettings()
        {
            HybridNPCGridPlanner.Settings settings = HybridNPCGridPlanner.Settings.Default;
            settings.cellSize = Mathf.Clamp(controller.radius * 1.1f, 0.35f, 0.65f);
            settings.agentRadius = Mathf.Max(0.15f, controller.radius - controller.skinWidth * 0.5f);
            settings.agentHeight = Mathf.Max(1.1f, controller.height);
            settings.maxStepUp = Mathf.Max(0.05f, controller.stepOffset);
            settings.maxSlopeDegrees = controller.slopeLimit;
            settings.maxSearchRadius = searchRadius;
            settings.maxExpandedNodes = Mathf.Clamp(maximumExpansions, 200, 3200);
            settings.collisionMask = navigationMask;
            settings.ignoredRoot = transform;
            return settings;
        }

        public bool TryGetRoute(Vector3 start, Vector3 goal, List<Vector3> output)
        {
            if (output == null) return false;
            output.Clear();
            if (!isActiveAndEnabled || controller == null) return false;

            if (!MobileNPCNavMeshService.IsNearAnyPlayer(start, FarFromPlayersRadius))
            {
                output.Add(start);
                output.Add(goal);
                LastPathFailed = false;
                diagnosticStatus = "far-from-players-straight";
                return true;
            }

            // NavMesh first. CalculatePath is cheap (no physics casts), so it has
            // its own short per-agent throttle and does NOT consume the shared
            // slot used by the expensive grid planner below.
            if (UseUnityNavMeshFirst && MobileNPCNavMeshService.IsReady
                && Time.time >= nextNavMeshRequestAt)
            {
                nextNavMeshRequestAt = Time.time + 0.25f;
                if (MobileNPCNavMeshService.TryCalculateRoute(start, goal, output))
                {
                    LastPathFailed = false;
                    diagnosticStatus = "unity-navmesh-route";
                    if (Time.time >= nextNavMeshLogAt)
                    {
                        nextNavMeshLogAt = Time.time + 5f;
                        Debug.Log("[MobileNPCNavMesh] Rota NavMesh para " + name
                            + ": " + output.Count + " cantos, distancia reta="
                            + Vector3.Distance(start, goal).ToString("0.0") + "m.", this);
                    }
                    return true;
                }
                diagnosticStatus = "unity-navmesh-" + MobileNPCNavMeshService.LastFailureReason;
                if (Time.time >= nextNavMeshLogAt)
                {
                    nextNavMeshLogAt = Time.time + 5f;
                    Debug.Log("[MobileNPCNavMesh] Sem rota NavMesh para " + name + " ("
                        + MobileNPCNavMeshService.LastFailureReason + "), usando planejador antigo. de="
                        + start + " para=" + goal + ".", this);
                }
            }

            // Out-of-horizon calls must not consume the global planning
            // throttle: a real staging request may follow this same frame.
            if (Vector3.Distance(start, goal) > searchRadius)
            {
                diagnosticStatus = "outside-local-horizon";
                LastPathFailed = true;
                return false;
            }
            if (Time.time < nextRequestAt || Time.time < nextSharedRequestAt)
            {
                diagnosticStatus = "throttled";
                return false;
            }
            nextRequestAt = Time.time + Mathf.Max(0.25f, replanningInterval);
            nextSharedRequestAt = Time.time + 0.15f;

            HybridNPCGridPlanner.Settings settings = BuildSettings();

            bool found = spatialMemory != null &&
                spatialMemory.TryRouteCrossedPassage(start, goal, settings, output);
            if (!found)
                found = HybridNPCObservedPortalRegistry.TryRoute(start, goal, settings, output);
            if (!found)
                found = HybridNPCGridPlanner.TryFindPath(start, goal, settings, output);
            if (!found && spatialMemory != null)
            {
                // A sensed position is only a proposal; physics-verified
                // A* must approve BOTH segments before it becomes a route.
                Vector3 waypoint;
                if (spatialMemory.TryGetObservedIntermediate(start, goal, out waypoint))
                {
                    approachLeg.Clear();
                    finalLeg.Clear();
                    if (HybridNPCGridPlanner.TryFindPath(start, waypoint, settings, approachLeg)
                        && HybridNPCGridPlanner.TryFindPath(waypoint, goal, settings, finalLeg))
                    {
                        output.Clear();
                        output.AddRange(approachLeg);
                        for (int i = 0; i < finalLeg.Count; ++i)
                            if (output.Count == 0 ||
                                (output[output.Count - 1] - finalLeg[i]).sqrMagnitude > 0.01f)
                                output.Add(finalLeg[i]);
                        found = output.Count >= 2;
                    }
                }
            }
            LastPathFailed = !found;
            diagnosticStatus = found ? "route-complete" : HybridNPCGridPlanner.LastFailureReason;
            if (!found || output.Count < 2)
            {
                output.Clear();
                return false;
            }
            return true;
        }
    }
}
