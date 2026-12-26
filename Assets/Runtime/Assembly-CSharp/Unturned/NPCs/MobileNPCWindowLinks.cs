using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.AI;
using Debug = UnityEngine.Debug;

namespace SDG.Unturned
{
    /// <summary>
    /// Passo 5 do plano (docs/NPC_NAVMESH_PLAN.md), parte 1: ACHAR janelas.
    ///
    /// Para o NavMesh, uma janela e so parede: os dois lados ficam desligados.
    /// Aqui procuramos, na borda do NavMesh recem-assado, lugares onde:
    ///   1. a 0,45 m de altura ha parede perto (o parapeito);
    ///   2. a 1,35 m de altura NAO ha nada por 1,6 m (o vao da janela),
    ///      inclusive 0,3 m para cada lado (largura minima ~0,6 m);
    ///   3. logo depois da parede existe chao no NavMesh quase na mesma altura;
    ///   4. andando, os dois lados estao longe (ou nem se ligam): senao e so
    ///      um balcao/mureta que da para contornar.
    /// Cada janela vira um NavMeshLink (area "Jump"), MAS so quando o motor
    /// souber atravessar (CreateLinks). Ate la so registramos no log, para o
    /// teste confirmar que as janelas certas foram achadas.
    /// </summary>
    public static class MobileNPCWindowLinks
    {
        /// <summary>
        /// false ate o motor saber atravessar agachado. Com true, rotas podem
        /// passar por janelas e um NPC sem suporte ficaria preso no parapeito.
        /// </summary>
        public static bool CreateLinks = true;
        public static int MaximumWindowsPerBake = 150;

        public struct Window
        {
            public Vector3 Inside;   // ponto no NavMesh de um lado
            public Vector3 Outside;  // ponto no NavMesh do outro lado
            public float SillHeight; // altura do parapeito acima do chao
        }

        private static readonly List<Window> windows = new List<Window>(256);
        private static readonly List<NavMeshLinkInstance> links = new List<NavMeshLinkInstance>(256);
        private static readonly Dictionary<long, int> edgeUse = new Dictionary<long, int>(8192);
        private static readonly Dictionary<long, int> weld = new Dictionary<long, int>(8192);
        private static NavMeshPath path;
        private static readonly Vector3[] corners = new Vector3[128];

        public static IReadOnlyList<Window> Windows => windows;

        /// <summary>Uma travessia orientada: de From (lado do NPC) para To.</summary>
        public struct Crossing
        {
            public Vector3 From;
            public Vector3 To;
            public int Index;
            public long Key;
        }

        // Janelas onde um NPC tentou e nao conseguiu pular (vao baixo demais,
        // grade, vidro...). Ficam fora dos proximos scans ate trocar de mapa.
        private static readonly HashSet<long> failedWindows = new HashSet<long>();

        private static long PositionKey(Vector3 p)
        {
            int x = Mathf.RoundToInt(p.x * 2f);
            int z = Mathf.RoundToInt(p.z * 2f);
            return ((long)x << 32) | (uint)z;
        }

        private static long WindowKey(Window w)
        {
            // Mesma chave nos dois sentidos: usa o ponto "menor" primeiro.
            long a = PositionKey(w.Inside);
            long b = PositionKey(w.Outside);
            return a < b ? a * 31 + b : b * 31 + a;
        }

        /// <summary>
        /// O NPC em <paramref name="position"/> vai para o ponto de rota
        /// <paramref name="target"/>: isso atravessa uma janela conhecida?
        /// (rotas do NavMesh por um link tem os dois pontos do link seguidos).
        /// </summary>
        public static bool TryFindCrossingTo(Vector3 position, Vector3 target, out Crossing crossing)
        {
            crossing = default(Crossing);
            for (int i = 0; i < windows.Count; ++i)
            {
                Window w = windows[i];
                bool forward = PlanarSq(target, w.Outside) < 0.36f && PlanarSq(position, w.Inside) < 2.6f * 2.6f;
                bool backward = PlanarSq(target, w.Inside) < 0.36f && PlanarSq(position, w.Outside) < 2.6f * 2.6f;
                if (!forward && !backward)
                    continue;
                crossing.From = forward ? w.Inside : w.Outside;
                crossing.To = forward ? w.Outside : w.Inside;
                crossing.Index = i;
                crossing.Key = WindowKey(w);
                return true;
            }
            return false;
        }

        /// <summary>Tira a janela das rotas (todos os NPCs) depois de um pulo que falhou.</summary>
        public static void MarkFailed(Crossing crossing)
        {
            failedWindows.Add(crossing.Key);
            // Procura pela chave (um novo scan pode ter mudado os indices).
            for (int i = 0; i < windows.Count && i < links.Count; ++i)
                if (WindowKey(windows[i]) == crossing.Key && links[i].valid)
                    links[i].Remove();
            Debug.Log("[MobileNPCWindow] Janela " + crossing.From + " -> " + crossing.To
                + " marcada como impossivel de pular; fica fora das rotas ate trocar de mapa.");
        }

        public static void ForgetFailures()
        {
            failedWindows.Clear();
        }

        private static float PlanarSq(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return dx * dx + dz * dz;
        }

        private const int SolidMask = RayMasks.LARGE | RayMasks.MEDIUM | RayMasks.BARRICADE
            | RayMasks.STRUCTURE | RayMasks.ENVIRONMENT;

        public static void Clear()
        {
            for (int i = 0; i < links.Count; ++i)
                if (links[i].valid)
                    links[i].Remove();
            links.Clear();
            windows.Clear();
        }

        /// <summary>Chamado logo depois de cada bake (servidor).</summary>
        public static void Rebuild(NavMeshTriangulation triangulation, Bounds bounds)
        {
            Stopwatch watch = Stopwatch.StartNew();
            Clear();
            if (triangulation.indices == null || triangulation.vertices == null)
                return;
            if (path == null)
                path = new NavMeshPath();

            // Arestas de borda = arestas usadas por UM triangulo so.
            // Soldamos vertices na mesma posicao (1 cm) para nao depender de a
            // Unity ja ter soldado: indices iguais = mesmo ponto.
            Vector3[] vertices = triangulation.vertices;
            int[] indices = (int[])triangulation.indices.Clone();
            weld.Clear();
            int[] remap = new int[vertices.Length];
            for (int v = 0; v < vertices.Length; ++v)
            {
                Vector3 q = vertices[v] * 100f;
                long key = ((long)Mathf.RoundToInt(q.x) * 73856093L)
                    ^ ((long)Mathf.RoundToInt(q.y) * 19349663L)
                    ^ ((long)Mathf.RoundToInt(q.z) * 83492791L);
                int first;
                if (weld.TryGetValue(key, out first)
                    && (vertices[first] - vertices[v]).sqrMagnitude < 0.0004f)
                    remap[v] = first;
                else
                {
                    weld[key] = v;
                    remap[v] = v;
                }
            }
            for (int i = 0; i < indices.Length; ++i)
                indices[i] = remap[indices[i]];
            edgeUse.Clear();
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                CountEdge(indices[t], indices[t + 1]);
                CountEdge(indices[t + 1], indices[t + 2]);
                CountEdge(indices[t + 2], indices[t]);
            }

            int samples = 0;
            for (int t = 0; t + 2 < indices.Length && windows.Count < MaximumWindowsPerBake; t += 3)
            {
                for (int e = 0; e < 3; ++e)
                {
                    int a = indices[t + e];
                    int b = indices[t + (e + 1) % 3];
                    int c = indices[t + (e + 2) % 3];
                    if (edgeUse[EdgeKey(a, b)] != 1)
                        continue;
                    Vector3 va = vertices[a];
                    Vector3 vb = vertices[b];
                    Vector3 edge = vb - va;
                    edge.y = 0f;
                    float length = edge.magnitude;
                    if (length < 0.4f)
                        continue;
                    // Normal para FORA do triangulo (lado oposto ao 3o vertice).
                    Vector3 normal = new Vector3(edge.z, 0f, -edge.x) / length;
                    Vector3 mid = (va + vb) * 0.5f;
                    Vector3 toThird = vertices[c] - mid;
                    toThird.y = 0f;
                    if (Vector3.Dot(normal, toThird) > 0f)
                        normal = -normal;

                    // Amostra a cada ~1 m ao longo da aresta.
                    int steps = Mathf.Max(1, Mathf.FloorToInt(length));
                    for (int s = 0; s < steps && windows.Count < MaximumWindowsPerBake; ++s)
                    {
                        Vector3 p = Vector3.Lerp(va, vb, (s + 0.5f) / steps);
                        ++samples;
                        TryAddWindow(p, normal, edge / length);
                    }
                }
            }

            if (CreateLinks)
            {
                for (int i = 0; i < windows.Count; ++i)
                {
                    NavMeshLinkData data = new NavMeshLinkData
                    {
                        startPosition = windows[i].Inside,
                        endPosition = windows[i].Outside,
                        width = 0.5f,
                        costModifier = 4f,
                        bidirectional = true,
                        area = 2, // "Jump" nas areas padrao da Unity
                        agentTypeID = 0,
                    };
                    links.Add(NavMesh.AddLink(data));
                }
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < windows.Count && i < 12; ++i)
                sb.Append("\n  janela ").Append(i).Append(": ").Append(windows[i].Inside)
                    .Append(" -> ").Append(windows[i].Outside)
                    .Append(" parapeito=").Append(windows[i].SillHeight.ToString("0.00")).Append("m");
            Debug.Log("[MobileNPCWindow] " + windows.Count + " janelas achadas (amostras de borda="
                + samples + ", " + watch.ElapsedMilliseconds + "ms, links criados="
                + (CreateLinks ? links.Count.ToString() : "nao, CreateLinks=false") + ")."
                + sb);
        }

        private static long EdgeKey(int a, int b)
        {
            int lo = a < b ? a : b;
            int hi = a < b ? b : a;
            return ((long)lo << 32) | (uint)hi;
        }

        private static void CountEdge(int a, int b)
        {
            long key = EdgeKey(a, b);
            int n;
            edgeUse.TryGetValue(key, out n);
            edgeUse[key] = n + 1;
        }

        private static void TryAddWindow(Vector3 floor, Vector3 outward, Vector3 along)
        {
            // Ja existe janela aqui perto? (evita duplicar a mesma janela)
            for (int i = 0; i < windows.Count; ++i)
                if ((windows[i].Inside - floor).sqrMagnitude < 1.2f * 1.2f)
                    return;

            // 1. Parapeito: parede proxima a 0,45 m de altura.
            RaycastHit sill;
            if (!Physics.Raycast(floor + Vector3.up * 0.45f, outward, out sill, 0.9f,
                SolidMask, QueryTriggerInteraction.Ignore))
                return;
            // A parede tem que estar de frente (nao um canto de lado).
            if (Vector3.Dot(sill.normal, -outward) < 0.7f)
                return;

            // Altura do topo do parapeito: raio para baixo logo depois da face.
            Vector3 overSill = sill.point + outward * 0.08f;
            RaycastHit top;
            if (!Physics.Raycast(overSill + Vector3.up * 1.2f, Vector3.down, out top, 1.2f,
                SolidMask, QueryTriggerInteraction.Ignore))
                return;
            float sillHeight = top.point.y - floor.y;
            // Mesmo limite do pulo real (MobileNPCVaultTraversal aceita 0,42-1,02 m).
            if (sillHeight < 0.5f || sillHeight > 1.0f)
                return;

            // 2. Vao livre acima do parapeito, no centro e 0,3 m para cada lado.
            float openHeight = sillHeight + 0.45f;
            for (int k = -1; k <= 1; ++k)
            {
                Vector3 origin = floor + Vector3.up * openHeight + along * (0.3f * k);
                if (Physics.Raycast(origin, outward, 1.6f, SolidMask, QueryTriggerInteraction.Ignore))
                    return;
            }
            // Altura livre minima do vao (~0,9 m) para um NPC agachado.
            if (Physics.Raycast(top.point + Vector3.up * 0.05f, Vector3.up, 0.9f,
                SolidMask, QueryTriggerInteraction.Ignore))
                return;

            // 3. Chao do outro lado, quase na mesma altura.
            Vector3 beyond = sill.point + outward * 0.9f;
            beyond.y = floor.y;
            NavMeshHit far;
            if (!NavMesh.SamplePosition(beyond, out far, 0.7f, NavMesh.AllAreas))
                return;
            // O pulo so pousa em chao quase na mesma altura (0,22 m).
            if (Mathf.Abs(far.position.y - floor.y) > 0.2f)
                return;
            Vector3 across = far.position - floor;
            across.y = 0f;
            if (Vector3.Dot(across, outward) < 0.5f)
                return;

            // 4. Os dois lados nao devem ser vizinhos a pe (senao e mureta).
            if (NavMesh.CalculatePath(floor, far.position, NavMesh.AllAreas, path)
                && path.status == NavMeshPathStatus.PathComplete)
            {
                int count = path.GetCornersNonAlloc(corners);
                float walk = 0f;
                for (int i = 1; i < count; ++i)
                    walk += Vector3.Distance(corners[i - 1], corners[i]);
                if (walk < 8f)
                    return;
            }

            Window found = new Window { Inside = floor, Outside = far.position, SillHeight = sillHeight };
            if (failedWindows.Contains(WindowKey(found)))
                return;
            windows.Add(found);
        }
    }
}
